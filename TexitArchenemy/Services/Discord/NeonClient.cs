using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using TexitArchenemy.Services.Logger;

namespace TexitArchenemy.Services.Discord;

// One message of an !ask conversation, independent of which API ends up answering it.
public sealed record ChatTurn(bool FromBot, string Text, IReadOnlyCollection<IAttachment> Attachments);

public sealed record SourceLink(string Label, string Url);

// Live state of one streamed Neon answer, filled in event by event.
public sealed class NeonStream
{
    public StringBuilder Text { get; } = new();
    public List<SourceLink> Citations { get; } = [];
    public int Searches { get; set; }
    public int PagesRead { get; set; }
    public NeonUsage? Usage { get; set; }
    public string? Error { get; set; }
}

public sealed record NeonUsage(
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    long ThoughtTokens,
    long ToolUseTokens,
    int Searches);

public sealed record CreditGrant(DateOnly IssuedOn, DateOnly ExpiresOn, double RemainingUsd);

public sealed record CreditLedger(
    int NextGrantIndex,
    List<CreditGrant> Grants,
    string SearchMonth,
    int MonthSearches);

// Gemini Neon through Google's Interactions API, with Google Search and page reading enabled.
// Promotional credits are tracked locally as a rolling FIFO ledger against Google's monthly grants.
public static class NeonClient
{
    public const string MODEL = "gemini-4-neon";
    private const string API_URL = "https://generativelanguage.googleapis.com/v1beta/interactions";
    private const string API_REVISION = "2026-05-20";

    // Google AI Pro grants $10 of Cloud credit on the monthly anniversary of the first claim;
    // each grant lasts 12 months and is consumed FIFO. Stop $0.50 short of $0 so requests never
    // drain the prepaid balance (at $0 prepaid, Google stops applying credits with HTTP 402).
    private static readonly DateOnly FirstGrantDate = new(2026, 12, 30);
    private const double MONTHLY_GRANT_USD = 10.00;
    public const double PREPAY_RESERVE_USD = 0.50;

    // USD per million tokens; thinking tokens bill as output, implicit cache hits bill at 5%.
    private const double INPUT_PRICE_PER_MILLION = 3.00;
    private const double CACHED_INPUT_PRICE_PER_MILLION = 0.15;
    private const double OUTPUT_PRICE_PER_MILLION = 15.00;
    private const int FREE_SEARCHES_PER_MONTH = 5000;
    private const double PRICE_PER_PAID_SEARCH = 0.014;

    // Google Cloud Billing cycles and AI Studio monthly quotas follow US Pacific time.
    private static readonly TimeZoneInfo BillingTimeZone = FindBillingTimeZone();

    // Inline attachments share Google's 20 MB request cap with the text.
    private const long MAX_INLINE_BYTES = 15 * 1024 * 1024;
    private const int SOURCE_RESOLVE_TIMEOUT_SECONDS = 3;

    private static readonly string UsageFile = Path.Combine(AppContext.BaseDirectory, "neon-usage.json");
    private static readonly SemaphoreSlim UsageGate = new(1, 1);

    private static readonly HttpClient Client = CreateClient();
    private static readonly HttpClient DownloadClient = new();

    // Citation links are Google redirect URLs. Reading the Location header without following it
    // gives the real page, which is shorter and shows the site's own host name.
    private static readonly HttpClient RedirectClient = new(new HttpClientHandler { AllowAutoRedirect = false });

    private static HttpClient CreateClient()
    {
        // Streams run for minutes; the caller's cancellation token is the only timeout.
        HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Add("x-goog-api-key", Environment.GetEnvironmentVariable("GEMINI_API_KEY"));
        client.DefaultRequestHeaders.Add("Api-Revision", API_REVISION);
        return client;
    }

    // Starts a streamed answer. Returns null when the request can't be built or Google refuses it
    // (e.g. 402 when the prepaid balance is empty), so the caller can fall back to other models.
    public static async Task<HttpResponseMessage?> StartStream(string systemPrompt, IReadOnlyList<ChatTurn> turns, CancellationToken token)
    {
        List<object> steps = await BuildSteps(turns, token);
        if (steps.Count == 0)
            return null;

        string json = JsonSerializer.Serialize(new
        {
            model = MODEL,
            stream = true,
            system_instruction = systemPrompt,
            input = steps,
            tools = new object[] { new { type = "url_context" }, new { type = "google_search" } }
        });

        using HttpRequestMessage request = new(HttpMethod.Post, API_URL);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode)
            return response;

        string body = await response.Content.ReadAsStringAsync(token);
        await ArchenemyLogger.Log($"{MODEL} refused the request: {(int)response.StatusCode} {Truncate(body, 300)}", "Discord");
        response.Dispose();
        return null;
    }

    private static async Task<List<object>> BuildSteps(IReadOnlyList<ChatTurn> turns, CancellationToken token)
    {
        List<object> steps = [];
        long inlineBytes = 0;

        foreach (ChatTurn turn in turns)
        {
            List<object> content = [];
            if (!string.IsNullOrWhiteSpace(turn.Text))
                content.Add(new { type = "text", text = turn.Text });

            if (!turn.FromBot)
            {
                foreach (IAttachment attachment in turn.Attachments)
                {
                    string? kind = MediaKind(attachment.ContentType);
                    if (kind == null)
                        continue;

                    if (inlineBytes + attachment.Size > MAX_INLINE_BYTES)
                    {
                        await ArchenemyLogger.Log($"Skipping {attachment.Filename} for {MODEL}: over the inline size cap", "Discord");
                        continue;
                    }

                    byte[]? data = await Download(attachment.Url, token);
                    if (data == null)
                        continue;

                    inlineBytes += data.Length;
                    content.Add(new { type = kind, data = Convert.ToBase64String(data), mime_type = attachment.ContentType });
                }
            }

            // Google rejects turns with no content, e.g. a bare "!ask" with nothing attached.
            if (content.Count == 0)
                continue;

            steps.Add(new { type = turn.FromBot ? "model_output" : "user_input", content });
        }

        return steps;
    }

    private static string? MediaKind(string? contentType)
    {
        if (contentType == null)
            return null;
        if (contentType.StartsWith("image/", StringComparison.Ordinal))
            return "image";
        if (contentType.StartsWith("video/", StringComparison.Ordinal))
            return "video";
        return null;
    }

    // Sent inline because Google fetching Discord's CDN itself adds a failure point we can't see.
    private static async Task<byte[]?> Download(string url, CancellationToken token)
    {
        try
        {
            return await DownloadClient.GetByteArrayAsync(url, token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await ArchenemyLogger.Log($"Downloading attachment for {MODEL} failed: {e.Message}", "Discord");
            return null;
        }
    }

    // Applies one server-sent event to the stream state.
    public static void ApplyEvent(string payload, NeonStream stream)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("event_type", out JsonElement eventType))
                return;

            switch (eventType.GetString())
            {
                case "step.start":
                    ApplyStepStart(root.GetProperty("step"), stream);
                    break;
                case "step.delta":
                    ApplyDelta(root.GetProperty("delta"), stream);
                    break;
                case "interaction.completed":
                    if (root.GetProperty("interaction").TryGetProperty("usage", out JsonElement usage))
                        stream.Usage = ParseUsage(usage);
                    break;
                case "error":
                    stream.Error = root.GetProperty("error").GetProperty("message").GetString();
                    break;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Partial or unexpected events carry nothing we display; skip them.
        }
    }

    private static void ApplyStepStart(JsonElement step, NeonStream stream)
    {
        string? type = step.GetProperty("type").GetString();
        switch (type)
        {
            case "google_search_call":
                stream.Searches++;
                DiscardPreamble(stream);
                break;
            case "url_context_call":
                stream.PagesRead++;
                DiscardPreamble(stream);
                break;
            case "model_output" when step.TryGetProperty("content", out JsonElement content):
                foreach (JsonElement part in content.EnumerateArray())
                    if (part.TryGetProperty("text", out JsonElement text))
                        stream.Text.Append(text.GetString());
                break;
        }
    }

    // Text written before a tool call ("let me look that up") isn't the answer; only the text
    // after the last tool call is.
    private static void DiscardPreamble(NeonStream stream)
    {
        stream.Text.Clear();
        stream.Citations.Clear();
    }

    private static void ApplyDelta(JsonElement delta, NeonStream stream)
    {
        switch (delta.GetProperty("type").GetString())
        {
            case "text":
                stream.Text.Append(delta.GetProperty("text").GetString());
                break;
            case "text_annotation_delta":
                foreach (JsonElement annotation in delta.GetProperty("annotations").EnumerateArray())
                {
                    if (annotation.GetProperty("type").GetString() != "url_citation")
                        continue;

                    string url = annotation.GetProperty("url").GetString() ?? "";
                    string title = annotation.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? "" : "";
                    if (url.Length > 0 && stream.Citations.All(c => c.Url != url))
                        stream.Citations.Add(new SourceLink(title, url));
                }
                break;
        }
    }

    private static NeonUsage ParseUsage(JsonElement usage)
    {
        int searches = 0;
        if (usage.TryGetProperty("grounding_tool_count", out JsonElement tools) && tools.ValueKind == JsonValueKind.Array)
        {
            searches = tools.EnumerateArray()
                .Where(tool => tool.TryGetProperty("type", out JsonElement type) && type.GetString() == "google_search")
                .Sum(tool => tool.TryGetProperty("count", out JsonElement count) ? count.GetInt32() : 0);
        }

        return new NeonUsage(
            ReadLong(usage, "total_input_tokens"),
            ReadLong(usage, "total_cached_tokens"),
            ReadLong(usage, "total_output_tokens"),
            ReadLong(usage, "total_thought_tokens"),
            ReadLong(usage, "total_tool_use_tokens"),
            searches);
    }

    private static long ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    // Turns Google's redirect links into the real page URLs, labelled with the site's host name.
    // A link that can't be resolved keeps the redirect URL and Google's title for it.
    public static async Task<IReadOnlyList<SourceLink>> ResolveSources(IEnumerable<SourceLink> citations, int max)
    {
        SourceLink[] resolved = await Task.WhenAll(citations.Take(max * 2).Select(ResolveSource));
        return resolved.DistinctBy(source => source.Url).Take(max).ToList();
    }

    private static async Task<SourceLink> ResolveSource(SourceLink citation)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(SOURCE_RESOLVE_TIMEOUT_SECONDS));
        try
        {
            using HttpResponseMessage response =
                await RedirectClient.GetAsync(citation.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.Headers.Location is { IsAbsoluteUri: true } target)
                return new SourceLink(target.Host.Replace("www.", ""), target.ToString());
        }
        catch (Exception)
        {
            // Fall through to the unresolved link; a source footer must never block the answer.
        }

        string label = citation.Label.Length > 0 ? citation.Label : "source";
        return new SourceLink(label, citation.Url);
    }

    public static async Task<double> CreditsLeft()
    {
        await UsageGate.WaitAsync();
        try
        {
            CreditLedger synced = SyncLedger(await LoadLedger(), BillingToday());
            return CreditsTotal(synced);
        }
        finally
        {
            UsageGate.Release();
        }
    }

    // Deducts one answer's cost from the oldest active grants and returns total credits left.
    public static async Task<double> RecordUsage(NeonUsage usage)
    {
        await UsageGate.WaitAsync();
        try
        {
            CreditLedger ledger = await LoadLedger();
            (CreditLedger updated, double cost, double left) = ApplyUsage(ledger, usage, BillingToday());
            await SaveLedger(updated);

            await ArchenemyLogger.Log(
                $"{MODEL} usage: {usage.InputTokens} in ({usage.CachedTokens} cached), " +
                $"{usage.OutputTokens}+{usage.ThoughtTokens} out (answer+thinking), " +
                $"{usage.Searches} searches, ${cost.ToString("0.0000", CultureInfo.InvariantCulture)}; " +
                $"~${left.ToString("0.00", CultureInfo.InvariantCulture)} in Neon credits left", "Discord");
            return left;
        }
        finally
        {
            UsageGate.Release();
        }
    }

    // Drops expired grants, adds any monthly grants due up through today, and resets the
    // calendar-month free search counter on a new billing month.
    public static CreditLedger SyncLedger(CreditLedger ledger, DateOnly today)
    {
        List<CreditGrant> active = ledger.Grants
            .Where(grant => grant.ExpiresOn > today && grant.RemainingUsd > 1e-9)
            .ToList();

        int nextGrantIndex = ledger.NextGrantIndex;
        while (true)
        {
            DateOnly issuedOn = FirstGrantDate.AddMonths(nextGrantIndex);
            if (issuedOn > today)
                break;

            DateOnly expiresOn = issuedOn.AddYears(1);
            if (expiresOn > today)
                active.Add(new CreditGrant(issuedOn, expiresOn, MONTHLY_GRANT_USD));
            nextGrantIndex++;
        }

        string currentSearchMonth = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        int monthSearches = ledger.SearchMonth == currentSearchMonth ? ledger.MonthSearches : 0;

        return new CreditLedger(nextGrantIndex, active, currentSearchMonth, monthSearches);
    }

    public static double CalculateCost(NeonUsage usage, int searchesBefore)
    {
        long cachedInputTokens = Math.Min(usage.CachedTokens, usage.InputTokens);
        long freshInputTokens = usage.InputTokens - cachedInputTokens;
        double tokenCost = (freshInputTokens + usage.ToolUseTokens) * INPUT_PRICE_PER_MILLION / 1_000_000
                           + cachedInputTokens * CACHED_INPUT_PRICE_PER_MILLION / 1_000_000
                           + (usage.OutputTokens + usage.ThoughtTokens) * OUTPUT_PRICE_PER_MILLION / 1_000_000;

        int searchesAfter = searchesBefore + usage.Searches;
        int newlyPaidSearches = Math.Max(0, searchesAfter - FREE_SEARCHES_PER_MONTH)
                                - Math.Max(0, searchesBefore - FREE_SEARCHES_PER_MONTH);
        return tokenCost + newlyPaidSearches * PRICE_PER_PAID_SEARCH;
    }

    public static (CreditLedger Updated, double CostUsd, double CreditsLeftUsd) ApplyUsage(
        CreditLedger ledger, NeonUsage usage, DateOnly today)
    {
        CreditLedger synced = SyncLedger(ledger, today);
        double cost = CalculateCost(usage, synced.MonthSearches);

        double remainingCost = cost;
        List<CreditGrant> remainingGrants = [];
        foreach (CreditGrant grant in synced.Grants.OrderBy(g => g.ExpiresOn))
        {
            if (remainingCost <= 0)
            {
                remainingGrants.Add(grant);
                continue;
            }

            double deducted = Math.Min(grant.RemainingUsd, remainingCost);
            remainingCost -= deducted;
            double left = grant.RemainingUsd - deducted;
            if (left > 1e-9)
                remainingGrants.Add(grant with { RemainingUsd = left });
        }

        CreditLedger updated = synced with
        {
            Grants = remainingGrants,
            MonthSearches = synced.MonthSearches + usage.Searches
        };
        return (updated, cost, CreditsTotal(updated));
    }

    private static double CreditsTotal(CreditLedger ledger) => ledger.Grants.Sum(g => g.RemainingUsd);

    private static TimeZoneInfo FindBillingTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private static DateOnly BillingToday() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, BillingTimeZone));

    private static async Task<CreditLedger> LoadLedger()
    {
        CreditLedger fresh = new(0, [], "", 0);
        if (!File.Exists(UsageFile))
            return fresh;

        try
        {
            CreditLedger? saved = JsonSerializer.Deserialize<CreditLedger>(await File.ReadAllTextAsync(UsageFile));
            if (saved?.Grants != null)
                return saved;

            await ArchenemyLogger.Log($"Unrecognized ledger format in {UsageFile}, rebuilding from grant schedule", "Discord");
            return fresh;
        }
        catch (Exception e)
        {
            await ArchenemyLogger.Log($"Reading {UsageFile} failed, rebuilding from grant schedule: {e.Message}", "Discord");
            return fresh;
        }
    }

    private static async Task SaveLedger(CreditLedger ledger)
    {
        // Written to a temp file first so a crash mid-write can't leave a half-written ledger behind.
        string temp = UsageFile + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(ledger));
        File.Move(temp, UsageFile, overwrite: true);
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";
}
