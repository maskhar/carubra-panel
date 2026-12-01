using System.Net;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record NineRouterUsageTotals(long Requests, long InputTokens, long CachedTokens, long OutputTokens, double EstimatedCost);
public sealed record NineRouterUsagePoint(string Label, long Requests, long Tokens, double EstimatedCost);
public sealed record NineRouterUsageGroup(string Name, long Requests, long InputTokens, long CachedTokens, long OutputTokens, double EstimatedCost);
public sealed record NineRouterUsageRequest(long? Timestamp, string Model, string Provider, long InputTokens, long CachedTokens,
    long OutputTokens, string Status);
public sealed record NineRouterUsageSnapshot(bool Configured, string Status, string Period, long? UpdatedAt,
    NineRouterUsageTotals? Totals, IReadOnlyList<NineRouterUsagePoint> Trend,
    IReadOnlyDictionary<string, IReadOnlyList<NineRouterUsageGroup>> Groups, IReadOnlyList<NineRouterUsageRequest> Recent);

public sealed partial class NineRouterQuotas
{
    private const long MaxUsageCount = 9_007_199_254_740_991; // JavaScript's exact integer limit
    private readonly Dictionary<string, (NineRouterUsageSnapshot Snapshot, DateTimeOffset CheckedAt)> _usageCache = [];
    private static readonly HashSet<string> UsagePeriods = ["today", "24h", "7d", "30d", "60d", "all"];

    public static bool ValidUsagePeriod(string? period) => period is not null && UsagePeriods.Contains(period);

    /// <summary>Fixed, bounded projection of 9Router's aggregate usage. Request bodies, router IDs and API keys stay on the PC.</summary>
    public async Task<NineRouterUsageSnapshot> ReadUsageAsync(string period, CancellationToken ct)
    {
        if (!ValidUsagePeriod(period)) throw new ArgumentOutOfRangeException(nameof(period));
        var settings = config.Get().NineRouter;
        if (!settings.Enabled) return EmptyUsage(false, "disabled", period);
        await _gate.WaitAsync(ct);
        try
        {
            if (_port != settings.Port)
            {
                _sessionCookie = null;
                _usageCache.Clear();
                _checkedAt = DateTimeOffset.MinValue;
            }
            _port = settings.Port;
            if (_usageCache.TryGetValue(period, out var cached)
                && DateTimeOffset.UtcNow - cached.CheckedAt < (cached.Snapshot.Status == "ready"
                    ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(30))) return cached.Snapshot;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            var snapshot = await FetchUsageAsync(settings.Port, period, deadline.Token);
            _usageCache[period] = (snapshot, DateTimeOffset.UtcNow);
            return snapshot;
        }
        finally { _gate.Release(); }
    }

    private async Task<NineRouterUsageSnapshot> FetchUsageAsync(int port, string period, CancellationToken ct)
    {
        using var httpHandler = Handler is null ? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false } : null;
        using var http = new HttpClient(Handler ?? httpHandler!, disposeHandler: false)
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 * 1024 };
        var origin = $"http://127.0.0.1:{port}";
        try
        {
            using var stats = await GetAuthorizedJson(http, origin, "/api/usage/stats?period=" + period, ct);
            var root = stats.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Number(root, "totalRequests") is null)
                return EmptyUsage(true, "invalid-response", period);
            using var chart = await GetAuthorizedJson(http, origin, "/api/usage/chart?period=" + period, ct);
            if (chart.RootElement.ValueKind != JsonValueKind.Array)
                return EmptyUsage(true, "invalid-response", period);
            var totals = new NineRouterUsageTotals(Count(root, "totalRequests"), Count(root, "totalPromptTokens"),
                Count(root, "totalCachedTokens"), Count(root, "totalCompletionTokens"), Cost(root, "totalCost"));
            var trend = chart.RootElement.EnumerateArray().TakeLast(60)
                .Where(row => row.ValueKind == JsonValueKind.Object)
                .Select(row => new NineRouterUsagePoint(SafeText(Text(row, "label"), 32) ?? "–", Count(row, "requests"),
                    Count(row, "tokens"), Cost(row, "cost"))).ToArray();
            var groups = new Dictionary<string, IReadOnlyList<NineRouterUsageGroup>>
            {
                ["provider"] = Groups(root, "byProvider", "provider"),
                ["model"] = Groups(root, "byModel", "model"),
                ["account"] = Groups(root, "byAccount", "account"),
                ["apiKey"] = Groups(root, "byApiKey", "apiKey"),
                ["endpoint"] = Groups(root, "byEndpoint", "endpoint"),
            };
            var recent = new List<NineRouterUsageRequest>();
            if (root.TryGetProperty("recentRequests", out var rows) && rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray().Take(10))
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    recent.Add(new NineRouterUsageRequest(Timestamp(row), SafeText(Text(row, "model"), 80) ?? "Unknown model",
                        SafeText(Text(row, "provider"), 40) ?? "Unknown", Count(row, "promptTokens"),
                        Count(row, "cachedTokens"), Count(row, "completionTokens"), SafeText(Text(row, "status"), 24) ?? "unknown"));
                }
            return new(true, "ready", period, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), totals, trend, groups, recent);
        }
        catch (RouterLoginException e) { return EmptyUsage(true, e.Status, period); }
        catch (UnauthorizedAccessException) { return EmptyUsage(true, "login-required", period); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception) { return EmptyUsage(true, "unavailable", period); }
    }

    private static NineRouterUsageSnapshot EmptyUsage(bool configured, string status, string period) =>
        new(configured, status, period, null, null, [], new Dictionary<string, IReadOnlyList<NineRouterUsageGroup>>(), []);

    private static IReadOnlyList<NineRouterUsageGroup> Groups(JsonElement root, string field, string dimension)
    {
        if (!root.TryGetProperty(field, out var items) || items.ValueKind != JsonValueKind.Object) return [];
        var grouped = new Dictionary<string, UsageAggregate>(StringComparer.Ordinal);
        var keyNumber = 0;
        foreach (var item in items.EnumerateObject().Take(1000))
        {
            if (item.Value.ValueKind != JsonValueKind.Object) continue;
            var value = item.Value;
            var provider = SafeText(Text(value, "provider"), 32);
            var name = dimension switch
            {
                "provider" => SafeText(item.Name, 64),
                "model" => SafeText(Text(value, "rawModel"), 64) is { } model
                    ? model + (provider is null ? "" : " · " + provider) : null,
                "account" => SafeText(Text(value, "accountName"), 80),
                "apiKey" => SafeKeyLabel(value, ++keyNumber),
                "endpoint" => SafeEndpoint(Text(value, "endpoint")),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!grouped.TryGetValue(name, out var sum)) grouped[name] = sum = new UsageAggregate();
            sum.Requests = Math.Min(MaxUsageCount, sum.Requests + Count(value, "requests"));
            sum.InputTokens = Math.Min(MaxUsageCount, sum.InputTokens + Count(value, "promptTokens"));
            sum.CachedTokens = Math.Min(MaxUsageCount, sum.CachedTokens + Count(value, "cachedTokens"));
            sum.OutputTokens = Math.Min(MaxUsageCount, sum.OutputTokens + Count(value, "completionTokens"));
            sum.EstimatedCost = Math.Min(1e9, sum.EstimatedCost + Cost(value, "cost"));
        }
        return grouped.OrderByDescending(g => g.Value.Requests).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(8).Select(g => new NineRouterUsageGroup(g.Key, g.Value.Requests, g.Value.InputTokens,
                g.Value.CachedTokens, g.Value.OutputTokens, g.Value.EstimatedCost)).ToArray();
    }

    private static string? SafeKeyLabel(JsonElement row, int number)
    {
        // A 9Router API-key name may itself be a credential. Keep only ordinary labels; never hash or forward key material.
        var name = SafeText(Text(row, "keyName"), 80);
        if (name is { Length: > 0 }
            && !System.Text.RegularExpressions.Regex.IsMatch(name, @"(?i)(?:(?:sk|rk|pk|key|token|secret)[-_][A-Za-z0-9_-]{12,}|\bBearer\s+\S{12,})")
            && !System.Text.RegularExpressions.Regex.IsMatch(name, @"^(?:[A-Fa-f0-9]{32,}|[A-Za-z0-9_-]{40,})$")) return name;
        return "API key " + number;
    }

    private static string? SafeEndpoint(string? endpoint)
    {
        if (endpoint is null) return null;
        var path = endpoint.Split('?', '#')[0];
        return path.Length is > 1 and <= 80 && path[0] == '/' && path.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')
            ? path : null;
    }

    private static string? SafeText(string? text, int max)
    {
        var value = text is null ? null : new string(text.Where(c => !char.IsControl(c)).Take(max).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long Count(JsonElement row, string key) =>
        (long)Math.Floor(Math.Clamp(Number(row, key) ?? 0, 0, MaxUsageCount));
    private static double Cost(JsonElement row, string key) => Math.Clamp(Number(row, key) ?? 0, 0, 1e9);

    private static long? Timestamp(JsonElement row)
    {
        if (!row.TryGetProperty("timestamp", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms is > 0 and < 4_102_444_800_000)
            return ms;
        return value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), out var date)
            ? date.ToUnixTimeMilliseconds() : null;
    }

    private sealed class UsageAggregate
    {
        public long Requests, InputTokens, CachedTokens, OutputTokens;
        public double EstimatedCost;
    }
}
