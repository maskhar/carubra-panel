using System.Net;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record NineRouterWindow(string Name, double? RemainingPercent, long? ResetsAt);
public sealed record NineRouterAccount(string Provider, string Name, string? Plan, bool Active,
    IReadOnlyList<NineRouterWindow> Quotas);
public sealed record NineRouterQuotaSnapshot(bool Configured, string Status, IReadOnlyList<NineRouterAccount> Accounts,
    long? UpdatedAt);

/// <summary>Read-only projection for the phone. All requests target literal IPv4 loopback; never proxy raw 9Router JSON.</summary>
public sealed class NineRouterQuotas(ConfigStore config)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NineRouterQuotaSnapshot _last = new(false, "disabled", [], null);
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private int _port;
    private bool _fetchQuotas;
    internal HttpMessageHandler? Handler { get; set; }

    public async Task<NineRouterQuotaSnapshot> ReadAsync(CancellationToken ct)
    {
        var settings = config.Get().NineRouter;
        if (!settings.Enabled) return new(false, "disabled", [], null);
        await _gate.WaitAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var retryAfter = _last.Status is "ready" or "quota-fetch-off" ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);
            if (DateTimeOffset.UtcNow - _checkedAt < retryAfter
                && _port == settings.Port && _fetchQuotas == settings.FetchQuotas) return _last;
            _port = settings.Port;
            _fetchQuotas = settings.FetchQuotas;
            _checkedAt = DateTimeOffset.UtcNow;
            _last = await RefreshAsync(settings.Port, settings.FetchQuotas, deadline.Token);
            return _last;
        }
        finally { _gate.Release(); }
    }

    private async Task<NineRouterQuotaSnapshot> RefreshAsync(int port, bool fetchQuotas, CancellationToken ct)
    {
        // A caller cannot supply a URL, host, headers, cookie or connection ID.
        using var httpHandler = Handler is null ? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false } : null;
        using var http = new HttpClient(Handler ?? httpHandler!, disposeHandler: false)
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 * 1024 };
        var origin = $"http://127.0.0.1:{port}";
        try
        {
            using var list = await GetJson(http, origin + "/api/providers/client?page=1&pageSize=30", ct);
            if (!list.RootElement.TryGetProperty("connections", out var connections) || connections.ValueKind != JsonValueKind.Array)
                return new(true, "invalid-response", [], null);
            var accounts = new List<NineRouterAccount>();
            foreach (var connection in connections.EnumerateArray().Take(30))
            {
                if (connection.ValueKind != JsonValueKind.Object) continue;
                var id = Text(connection, "id");
                if (string.IsNullOrEmpty(id) || id.Length > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) continue;
                var provider = Text(connection, "provider") ?? "Unknown";
                var name = Text(connection, "name") ?? Text(connection, "displayName") ?? Text(connection, "email") ?? provider;
                var active = !connection.TryGetProperty("isActive", out var enabled) || enabled.ValueKind != JsonValueKind.False;
                var windows = new List<NineRouterWindow>();
                string? plan = null;
                if (fetchQuotas)
                {
                    // 9Router GET can refresh OAuth credentials and write to its DB. Explicit opt-in only.
                    using var usage = await GetJson(http, origin + "/api/usage/" + Uri.EscapeDataString(id), ct);
                    if (usage?.RootElement is { ValueKind: JsonValueKind.Object } data)
                    {
                        plan = Text(data, "plan");
                        if (data.TryGetProperty("quotas", out var quotas) && quotas.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var row in quotas.EnumerateObject().Take(24))
                            {
                                if (row.Value.ValueKind != JsonValueKind.Object) continue;
                                var remaining = Number(row.Value, "remainingPercentage");
                                if (remaining is null)
                                {
                                    var used = Number(row.Value, "used");
                                    var total = Number(row.Value, "total");
                                    if (used is not null && total is > 0) remaining = 100 * (1 - used.Value / total.Value);
                                }
                                if (remaining is null || !double.IsFinite(remaining.Value)) continue;
                                var reset = Text(row.Value, "resetAt");
                                windows.Add(new(Short(Text(row.Value, "name") ?? row.Name, 80)!, Math.Clamp(remaining.Value, 0, 100),
                                    DateTimeOffset.TryParse(reset, out var when) ? when.ToUnixTimeMilliseconds() : null));
                            }
                        }
                    }
                }
                accounts.Add(new(Short(provider, 64)!, Short(name, 100)!, Short(plan, 64), active, windows));
            }
            return new(true, fetchQuotas ? "ready" : "quota-fetch-off", accounts,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (UnauthorizedAccessException) { return new(true, "login-required", [], null); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        { return new(true, "unavailable", [], null); }
    }

    private static string? Text(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string? Short(string? value, int length) => value is null ? null : value.Length > length ? value[..length] : value;
    private static double? Number(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    private static async Task<JsonDocument> GetJson(HttpClient http, string url, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 524288) throw new InvalidOperationException("Oversized response");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var limited = new BoundedStream(stream, 524288);
        return await JsonDocument.ParseAsync(limited, cancellationToken: deadline.Token);
    }

    private sealed class BoundedStream(Stream inner, int limit) : Stream
    {
        private int _remaining = limit;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining + 1)], ct);
            _remaining -= read;
            if (_remaining < 0) throw new InvalidOperationException("Oversized response");
            return read;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
