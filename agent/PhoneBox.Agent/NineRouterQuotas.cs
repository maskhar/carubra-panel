using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record NineRouterWindow(string Key, string Name, double? RemainingPercent, long? ResetsAt);
public sealed record NineRouterAccount(string Key, string Provider, string Name, string? Plan, bool Active,
    IReadOnlyList<NineRouterWindow> Quotas);
public sealed record NineRouterQuotaSnapshot(bool Configured, string Status, IReadOnlyList<NineRouterAccount> Accounts,
    long? UpdatedAt);

/// <summary>Read-only projection for the phone. All requests target literal IPv4 loopback; never proxy raw 9Router JSON.</summary>
public sealed partial class NineRouterQuotas(ConfigStore config)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal INineRouterSecrets Secrets { get; set; } = new NineRouterSecrets(config.Path);
    private NineRouterQuotaSnapshot _last = new(false, "disabled", [], null);
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private int _port;
    private bool _fetchQuotas;
    private string? _sessionCookie;
    private int? _loginRequestedPort;
    private DateTimeOffset _rateLimitedUntil;
    private DateTimeOffset _nextAutomaticLoginAt;
    internal HttpMessageHandler? Handler { get; set; }

    /// <summary>Only the desktop settings page can use these methods; never expose the password or cookie.</summary>
    public object CredentialStatus(int port) => new { supported = Secrets.Supported, passwordSet = Secrets.Read(port) is not null };

    public async Task<string> SavePasswordAsync(int port, string password, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Secrets.Save(port, password);
            _sessionCookie = null;
            _checkedAt = DateTimeOffset.MinValue;
            _usageCache.Clear();
            _loginRequestedPort = port;
        }
        finally { _gate.Release(); }
        // If enabled, verify once now; invalid passwords are not retried on background polls.
        return config.Get().NineRouter is { Enabled: true, Port: var configuredPort } && configuredPort == port
            ? (await ReadAsync(ct)).Status : "saved";
    }

    public async Task RemovePasswordAsync(int port, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Secrets.Delete(port);
            _sessionCookie = null;
            _usageCache.Clear();
            if (_loginRequestedPort == port) _loginRequestedPort = null;
            _checkedAt = DateTimeOffset.MinValue;
        }
        finally { _gate.Release(); }
    }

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
            if (_port != settings.Port) _sessionCookie = null;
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
            using var list = await GetAuthorizedJson(http, origin, "/api/providers/client?page=1&pageSize=30", ct);
            if (!list.RootElement.TryGetProperty("connections", out var connections) || connections.ValueKind != JsonValueKind.Array)
                return new(true, "invalid-response", [], null);
            var accounts = new List<NineRouterAccount>();
            foreach (var connection in connections.EnumerateArray().Take(30))
            {
                if (connection.ValueKind != JsonValueKind.Object) continue;
                var id = Text(connection, "id");
                if (string.IsNullOrEmpty(id) || id.Length > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) continue;
                // Stable selector for saved rings; the router's connection ID never leaves this computer.
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("phonebox-9router-v1:" + id)))[..24].ToLowerInvariant();
                var provider = Text(connection, "provider") ?? "Unknown";
                // The phone gets only the account label the user recognizes. 9Router often puts the email in `name`;
                // prefer a friendly displayName when present, then fall back to name/email. Never forward the raw ID.
                var displayName = Text(connection, "displayName");
                var accountName = Text(connection, "name");
                var email = Text(connection, "email");
                // 9Router may synthesize `Account <short-id>` into `name` when the identity is not resolved.
                // Prefer a real email in that case so PhoneBox does not repeat the opaque placeholder label.
                var name = !string.IsNullOrWhiteSpace(displayName) && !GeneratedLabel(displayName) ? displayName
                    : !string.IsNullOrWhiteSpace(accountName) && !GeneratedLabel(accountName) ? accountName
                    : !string.IsNullOrWhiteSpace(email) ? email
                    : !string.IsNullOrWhiteSpace(displayName) ? displayName
                    : !string.IsNullOrWhiteSpace(accountName) ? accountName : $"Account {key[..6]}";
                var active = !connection.TryGetProperty("isActive", out var enabled) || enabled.ValueKind != JsonValueKind.False;
                var windows = new List<NineRouterWindow>();
                string? plan = null;
                if (fetchQuotas && active)
                {
                    // 9Router GET can refresh OAuth credentials and write to its DB. Explicit opt-in only.
                    using var usage = await GetAuthorizedJson(http, origin, "/api/usage/" + Uri.EscapeDataString(id), ct);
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
                                var windowKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("phonebox-9router-window-v1:" + id + ":" + row.Name)))[..24].ToLowerInvariant();
                                windows.Add(new(windowKey, Short(Text(row.Value, "name") ?? row.Name, 80)!, Math.Clamp(remaining.Value, 0, 100),
                                    DateTimeOffset.TryParse(reset, out var when) ? when.ToUnixTimeMilliseconds() : null));
                            }
                        }
                    }
                }
                accounts.Add(new(key, Short(provider, 64)!, Short(name, 100)!, Short(plan, 64), active, windows));
            }
            return new(true, fetchQuotas ? "ready" : "quota-fetch-off", accounts,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (RouterLoginException e) { return new(true, e.Status, [], null); }
        catch (UnauthorizedAccessException) { return new(true, "login-required", [], null); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new(true, "unavailable", [], null); }
    }

    private async Task<JsonDocument> GetAuthorizedJson(HttpClient http, string origin, string path, CancellationToken ct)
    {
        try { return await GetJson(http, origin + path, _sessionCookie, ct); }
        catch (UnauthorizedAccessException)
        {
            _sessionCookie = null;
            var status = await LoginAsync(http, origin, ct);
            if (status != "ready") throw new RouterLoginException(status);
            try { return await GetJson(http, origin + path, _sessionCookie, ct); }
            catch (UnauthorizedAccessException)
            {
                _sessionCookie = null;
                Secrets.ClearGood(_port);
                throw new RouterLoginException("login-required");
            }
        }
    }

    private async Task<string> LoginAsync(HttpClient http, string origin, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _rateLimitedUntil) return "rate-limited";
        var password = Secrets.Read(_port);
        var explicitlyRequested = _loginRequestedPort == _port;
        if (password is null || (!explicitlyRequested && !Secrets.KnownGood(_port))) return "login-required";
        if (!explicitlyRequested && DateTimeOffset.UtcNow < _nextAutomaticLoginAt) return "login-required";
        if (explicitlyRequested) _loginRequestedPort = null; // one attempt per explicit save, even if authentication fails
        _nextAutomaticLoginAt = DateTimeOffset.UtcNow.AddMinutes(5);
        using var req = new HttpRequestMessage(HttpMethod.Post, origin + "/api/auth/login")
        { Content = new StringContent(JsonSerializer.Serialize(new { password }), Encoding.UTF8, "application/json") };
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var seconds = response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 900;
            _rateLimitedUntil = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds, 60, 86400));
            Secrets.ClearGood(_port);
            return "rate-limited";
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Secrets.ClearGood(_port);
            return response.StatusCode == HttpStatusCode.Unauthorized ? "invalid-password" : "login-required";
        }
        if (response.StatusCode != HttpStatusCode.OK) return "unavailable";
        // Never hand the whole Set-Cookie header to HttpClient: only the single dashboard session cookie is allowed.
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';')[0].Trim()).FirstOrDefault(v => v.StartsWith("auth_token=", StringComparison.Ordinal)) : null;
        var value = cookie?["auth_token=".Length..];
        if (value is null || value.Length is < 1 or > 4096 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'))
        {
            Secrets.ClearGood(_port);
            return "login-required";
        }
        try
        {
            using var status = await GetJson(http, origin + "/api/auth/status", "auth_token=" + value, ct);
            if (!status.RootElement.TryGetProperty("authenticated", out var authenticated) || authenticated.ValueKind != JsonValueKind.True)
            {
                Secrets.ClearGood(_port);
                return "login-required";
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or JsonException)
        { Secrets.ClearGood(_port); return "login-required"; }
        _sessionCookie = "auth_token=" + value;
        Secrets.MarkGood(_port);
        return "ready";
    }

    private sealed class RouterLoginException(string status) : Exception { public string Status => status; }

    private static bool GeneratedLabel(string value) => System.Text.RegularExpressions.Regex.IsMatch(
        value, @"^Account\s+[a-f0-9]{6,}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? Text(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string? Short(string? value, int length) => value is null ? null : value.Length > length ? value[..length] : value;
    private static double? Number(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    private static async Task<JsonDocument> GetJson(HttpClient http, string url, string? cookie, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie is not null) req.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)response.StatusCode is >= 300 and < 400)
            throw new UnauthorizedAccessException();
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
