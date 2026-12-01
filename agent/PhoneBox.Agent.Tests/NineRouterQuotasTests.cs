using System.Net;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public class NineRouterQuotasTests
{
    private static async Task<(NineRouterQuotaSnapshot Snapshot, List<string> Requests)> Read(string settings, Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, settings);
        try
        {
            var requests = new List<string>();
            var client = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = new FakeSecrets(),
                Handler = new FakeHandler(r =>
                {
                    requests.Add(r.RequestUri!.ToString());
                    Assert.Null(r.Headers.Authorization);
                    Assert.False(r.Headers.Contains("Cookie"));
                    return reply(r);
                }),
            };
            return (await client.ReadAsync(default), requests);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UsageReadsOnlyAggregateEndpointsAndNeverSendsRawRequestsOrKeyMaterialToPhone()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-usage-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"port":20128,"fetchQuotas":false}}""");
        try
        {
            var requests = new List<string>();
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = new FakeSecrets(),
                Handler = new FakeHandler(r =>
                {
                    requests.Add(r.RequestUri!.ToString());
                    Assert.Null(r.Headers.Authorization);
                    Assert.False(r.Headers.Contains("Cookie"));
                    return r.RequestUri.AbsolutePath switch
                    {
                        "/api/usage/stats" => Json("""
                        {"totalRequests":3,"totalPromptTokens":100,"totalCachedTokens":25,"totalCompletionTokens":40,"totalCost":0.12,
                         "byProvider":{"codex":{"requests":3,"promptTokens":100,"completionTokens":40,"cost":0.12}},
                         "byModel":{"gpt-6 (codex)":{"rawModel":"gpt-6","provider":"codex","requests":3,"promptTokens":100,"cost":0.12}},
                         "byAccount":{"private composite ID":{"connectionId":"raw-connection-private","accountName":"Work account","requests":3,"cost":0.12}},
                         "byApiKey":{"raw-private-api-key|gpt-6":{"keyName":"sk-super-private-secret-key-123456789","apiKeyKey":"raw-private-api-key","requests":3}},
                         "byEndpoint":{"/v1/responses|gpt-6":{"endpoint":"/v1/responses?secret=private-query","requests":3}},
                         "activeRequests":[{"prompt":"private active prompt"}],
                         "recentRequests":[{"timestamp":1796100000000,"provider":"codex","model":"gpt-6","promptTokens":50,"completionTokens":20,
                          "cachedTokens":10,"status":"success","request":"private user prompt","providerResponse":"private model response"}]}
                        """),
                        "/api/usage/chart" => Json("""[{"label":"Mon","requests":3,"tokens":140,"cost":0.12,"rawRequest":"private chart"}]"""),
                        _ => throw new Xunit.Sdk.XunitException("Unexpected router request: " + r.RequestUri),
                    };
                }),
            };

            var result = await q.ReadUsageAsync("7d", default);
            Assert.Equal("ready", result.Status);
            Assert.Equal(3, result.Totals?.Requests);
            Assert.Equal(25, result.Totals?.CachedTokens);
            Assert.Equal("Work account", Assert.Single(result.Groups["account"]).Name);
            Assert.Equal("/v1/responses", Assert.Single(result.Groups["endpoint"]).Name);
            Assert.StartsWith("API key ", Assert.Single(result.Groups["apiKey"]).Name);
            Assert.Equal(140, Assert.Single(result.Trend).Tokens);
            Assert.Equal("gpt-6", Assert.Single(result.Recent).Model);
            Assert.Equal(2, requests.Count);
            Assert.All(requests, url => Assert.StartsWith("http://127.0.0.1:20128/api/usage/", url));
            Assert.DoesNotContain(requests, url => url.Contains("/api/usage/raw-connection", StringComparison.Ordinal));
            Assert.Equal(2, requests.Count); // cached second read does not query the router
            Assert.Equal(result, await q.ReadUsageAsync("7d", default));
            var phone = JsonSerializer.Serialize(result);
            foreach (var secret in new[] { "raw-private-api-key", "raw-connection-private", "private user prompt",
                         "private model response", "private active prompt", "private chart", "private-query", "sk-super-private" })
                Assert.DoesNotContain(secret, phone, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UsageRequiresIntegrationAndOnlyAcceptsFixedPeriods()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-usage-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{}");
        try
        {
            var q = new NineRouterQuotas(new ConfigStore(path))
            { Handler = new FakeHandler(_ => throw new Exception("Disabled usage must not call the router")) };
            Assert.Equal("disabled", (await q.ReadUsageAsync("today", default)).Status);
            Assert.False(NineRouterQuotas.ValidUsagePeriod("7d&token=oops"));
            Assert.True(NineRouterQuotas.ValidUsagePeriod("60d"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => q.ReadUsageAsync("../api/settings", default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UsageTrendKeepsTheLatestSixtyPoints()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-usage-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"port":20128}}""");
        try
        {
            var chart = JsonSerializer.Serialize(Enumerable.Range(0, 65)
                .Select(i => new { label = $"point-{i}", requests = i, tokens = i * 10, cost = i * .001 }));
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = new FakeSecrets(),
                Handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
                {
                    "/api/usage/stats" => Json("""{"totalRequests":65}"""),
                    "/api/usage/chart" => Json(chart),
                    _ => throw new Xunit.Sdk.XunitException("Unexpected router request: " + r.RequestUri),
                }),
            };
            var trend = (await q.ReadUsageAsync("all", default)).Trend;
            Assert.Equal(60, trend.Count);
            Assert.Equal("point-5", trend[0].Label);
            Assert.Equal("point-64", trend[^1].Label);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DisabledIntegrationNeverRequestsRouter()
    {
        var result = await Read("{}", _ => throw new Exception("Must not call 9Router"));
        Assert.Empty(result.Requests);
        Assert.Equal("disabled", result.Snapshot.Status);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task QuotaFetchingRequiresSeparateConsentAndProjectsOnlySafeFields(bool fetch, int count)
    {
        var config = JsonSerializer.Serialize(new { nineRouter = new { enabled = true, port = 20128, fetchQuotas = fetch } });
        var result = await Read(config, r => r.RequestUri!.AbsolutePath == "/api/providers/client"
            ? Json("""{"connections":[{"id":"safe-id","name":"Example","provider":"codex","accessToken":"never-on-phone"}]}""")
            : Json("""{"plan":"Pro","accessToken":"never-on-phone","quotas":{"weekly":{"used":25,"total":100,"resetAt":"2030-01-01T00:00:00Z"}}}"""));
        Assert.Equal(count, result.Requests.Count);
        Assert.All(result.Requests, url => Assert.StartsWith("http://127.0.0.1:20128/", url));
        var phone = JsonSerializer.Serialize(result.Snapshot);
        Assert.DoesNotContain("safe-id", phone);
        Assert.DoesNotContain("accessToken", phone);
        Assert.DoesNotContain("never-on-phone", phone);
        Assert.Equal(fetch ? 75d : (double?)null, Assert.Single(result.Snapshot.Accounts).Quotas.FirstOrDefault()?.RemainingPercent);
    }

    [Fact]
    public async Task LiveQuotaRequestsTargetActiveAccountsOnlyAndProjectAccountLabelsWithoutRouterIdsOrSecrets()
    {
        const string privateId = "raw-connection-001";
        const string privateEmail = "private@example.test";
        var config = """{"nineRouter":{"enabled":true,"port":20128,"fetchQuotas":true}}""";
        var result = await Read(config, r => r.RequestUri!.AbsolutePath == "/api/providers/client"
            ? Json("""
            {"connections":[
                {"id":"raw-connection-001","provider":"codex","name":"private@example.test","email":"private@example.test","isActive":true,"accessToken":"secret"},
                {"id":"raw-connection-002","provider":"codex","name":"Personal","isActive":false},
                {"id":"raw-connection-003","provider":"claude","name":"","email":"fallback@example.test","isActive":true},
                {"id":"raw-connection-004","provider":"codex","name":"account@example.test","displayName":"Friendly label","isActive":false},
                {"id":"raw-connection-005","provider":"codex","name":"Account f29b57","email":"codex.personal@example.test","isActive":false}
            ]}
            """)
            : Json("""{"plan":"Pro","quotas":{"weekly":{"used":25,"total":100}}}"""));

        Assert.Equal(3, result.Requests.Count); // list + usage for two active; none for inactive
        Assert.DoesNotContain(result.Requests, url => url.EndsWith("raw-connection-002", StringComparison.Ordinal));
        Assert.Contains(result.Requests, url => url.EndsWith("raw-connection-001", StringComparison.Ordinal));
        Assert.Contains(result.Requests, url => url.EndsWith("raw-connection-003", StringComparison.Ordinal));
        var accounts = result.Snapshot.Accounts;
        Assert.Equal(2, accounts.Count(a => a.Active));
        Assert.Contains(accounts, a => !a.Active && a.Name == "Personal" && a.Quotas.Count == 0);
        Assert.Contains(accounts, a => a.Name == privateEmail);
        Assert.Contains(accounts, a => a.Name == "fallback@example.test");
        Assert.Contains(accounts, a => a.Name == "Friendly label");
        Assert.Contains(accounts, a => a.Name == "codex.personal@example.test"); // replace 9Router's generic Account f29b57 label
        Assert.All(accounts, a => Assert.Matches("^[a-f0-9]{24}$", a.Key));
        var quotaKeys = accounts.Where(a => a.Active).SelectMany(a => a.Quotas).Select(w => w.Key).ToList();
        Assert.Equal(2, quotaKeys.Distinct().Count()); // same raw window name on two accounts must yield different keys
        Assert.All(quotaKeys, key => Assert.Matches("^[a-f0-9]{24}$", key));
        var phone = JsonSerializer.Serialize(result.Snapshot);
        Assert.DoesNotContain(privateId, phone);
        Assert.Contains(privateEmail, phone);
        Assert.Contains("fallback@example.test", phone);
        Assert.DoesNotContain("accessToken", phone);
        Assert.DoesNotContain("secret", phone);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Found)]
    public async Task ProtectedDashboardSignalsLoginWithoutAttemptingPassword(HttpStatusCode status)
    {
        var result = await Read("""{"nineRouter":{"enabled":true,"fetchQuotas":true}}""",
            _ => new HttpResponseMessage(status));
        Assert.Equal("login-required", result.Snapshot.Status);
        Assert.Single(result.Requests);
    }

    [Fact]
    public async Task SavedPasswordAuthenticatesOnlyToLoopbackAndKeepsCookieAndPasswordOffPhone()
    {
        const string password = "private-dashboard-password";
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"fetchQuotas":false,"port":20128}}""");
        try
        {
            var secrets = new FakeSecrets();
            var requests = new List<(string Url, string? Cookie)>();
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = secrets,
                Handler = new FakeHandler(r =>
                {
                    var url = r.RequestUri!.ToString();
                    r.Headers.TryGetValues("Cookie", out var cookies);
                    var cookie = cookies?.SingleOrDefault();
                    requests.Add((url, cookie));
                    Assert.StartsWith("http://127.0.0.1:20128/", url);
                    Assert.Null(r.Headers.Authorization);
                    if (r.RequestUri.AbsolutePath == "/api/providers/client" && cookie is null)
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    if (r.RequestUri.AbsolutePath == "/api/auth/login")
                    {
                        Assert.Null(cookie);
                        Assert.Equal(password, JsonDocument.Parse(r.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.GetProperty("password").GetString());
                        var response = Json("""{"success":true}""");
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "auth_token=abc.DEF_123-~; Path=/; HttpOnly; SameSite=Lax");
                        return response;
                    }
                    if (r.RequestUri.AbsolutePath == "/api/auth/status")
                    {
                        Assert.Equal("auth_token=abc.DEF_123-~", cookie);
                        return Json("""{"authenticated":true}""");
                    }
                    if (r.RequestUri.AbsolutePath == "/api/providers/client")
                    {
                        Assert.Equal("auth_token=abc.DEF_123-~", cookie);
                        return Json("""{"connections":[{"id":"raw-private-id","name":"Account name","provider":"codex"}]}""");
                    }
                    throw new Xunit.Sdk.XunitException("Unexpected 9Router request: " + url);
                }),
            };

            var status = await q.SavePasswordAsync(20128, password, default);
            Assert.Equal("quota-fetch-off", status);
            Assert.True(secrets.Good);
            Assert.Equal(password, secrets.Password);
            Assert.Equal(4, requests.Count);
            Assert.Contains(requests, r => r.Url.EndsWith("/api/auth/login", StringComparison.Ordinal));
            Assert.DoesNotContain(requests.Select(r => r.Cookie).OfType<string>(), c => c.Contains(password, StringComparison.Ordinal));
            var snapshot = JsonSerializer.Serialize(await q.ReadAsync(default));
            Assert.DoesNotContain(password, snapshot);
            Assert.DoesNotContain("auth_token", snapshot);
            Assert.DoesNotContain("raw-private-id", snapshot);
            Assert.DoesNotContain("Cookie", snapshot);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task InvalidPasswordAndLockoutNeverTriggerAutomaticRepeatedLogin()
    {
        const string password = "wrong-password";
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"fetchQuotas":true,"port":20128}}""");
        try
        {
            var secrets = new FakeSecrets();
            var loginAttempts = 0;
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = secrets,
                Handler = new FakeHandler(r =>
                {
                    if (r.RequestUri!.AbsolutePath == "/api/providers/client") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    if (r.RequestUri.AbsolutePath == "/api/auth/login") { loginAttempts++; return new HttpResponseMessage(HttpStatusCode.Unauthorized); }
                    throw new Xunit.Sdk.XunitException("Unexpected request: " + r.RequestUri);
                }),
            };
            Assert.Equal("invalid-password", await q.SavePasswordAsync(20128, password, default));
            Assert.Equal("invalid-password", (await q.ReadAsync(default)).Status);
            Assert.Equal(1, loginAttempts);
            Assert.False(secrets.Good);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PreviouslyVerifiedPasswordCanRenewExpiredSessionOnceAfterAgentRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"fetchQuotas":false,"port":20128}}""");
        try
        {
            var secrets = new FakeSecrets { Password = "good-password", Good = true };
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = secrets,
                Handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
                {
                    "/api/providers/client" => r.Headers.Contains("Cookie")
                        ? Json("""{"connections":[]}""") : new HttpResponseMessage(HttpStatusCode.Unauthorized),
                    "/api/auth/login" => LoginResponse(),
                    "/api/auth/status" => Json("""{"authenticated":true}"""),
                    _ => throw new Xunit.Sdk.XunitException("Unexpected request: " + r.RequestUri),
                }),
            };
            Assert.Equal("quota-fetch-off", (await q.ReadAsync(default)).Status);
            Assert.True(secrets.Good);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RouterLockoutHonorsRetryAfterEvenWhenPasswordIsSavedAgain()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-9r-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"nineRouter":{"enabled":true,"port":20128}}""");
        try
        {
            var attempts = 0;
            var q = new NineRouterQuotas(new ConfigStore(path))
            {
                Secrets = new FakeSecrets(),
                Handler = new FakeHandler(r =>
                {
                    if (r.RequestUri!.AbsolutePath == "/api/providers/client") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    if (r.RequestUri.AbsolutePath == "/api/auth/login")
                    {
                        attempts++;
                        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(180));
                        return response;
                    }
                    throw new Xunit.Sdk.XunitException("Unexpected request: " + r.RequestUri);
                }),
            };
            Assert.Equal("rate-limited", await q.SavePasswordAsync(20128, "temporary", default));
            Assert.Equal("rate-limited", await q.SavePasswordAsync(20128, "new-password", default));
            Assert.Equal(1, attempts);
        }
        finally { File.Delete(path); }
    }

    private static HttpResponseMessage LoginResponse()
    {
        var response = Json("""{"success":true}""");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "auth_token=renewed-cookie; Path=/; HttpOnly");
        return response;
    }

    [Fact]
    public void CredentialManagerRoundTripUsesSeparatePrivateStore()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new NineRouterSecrets(Path.Combine(Path.GetTempPath(), "phonebox-9router-test-" + Guid.NewGuid().ToString("N")));
        try
        {
            Assert.Null(store.Read(20128));
            store.Save(20128, "temporary-test-password");
            Assert.Equal("temporary-test-password", store.Read(20128));
            Assert.False(store.KnownGood(20128));
            store.MarkGood(20128);
            Assert.True(store.KnownGood(20128));
            store.Save(20128, "changed-test-password");
            Assert.False(store.KnownGood(20128));
            Assert.Equal("changed-test-password", store.Read(20128));
        }
        finally { store.Delete(20128); }
        Assert.Null(store.Read(20128));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }

    private sealed class FakeSecrets : INineRouterSecrets
    {
        public bool Supported => true;
        public string? Password { get; set; }
        public bool Good { get; set; }
        public string? Read(int port) => Password;
        public void Save(int port, string password) { Password = password; Good = false; }
        public void Delete(int port) { Password = null; Good = false; }
        public bool KnownGood(int port) => Good;
        public void MarkGood(int port) => Good = true;
        public void ClearGood(int port) => Good = false;
    }
}
