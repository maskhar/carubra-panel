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
    public async Task ProtectedDashboardSignalsLoginWithoutAttemptingPassword()
    {
        var result = await Read("""{"nineRouter":{"enabled":true,"fetchQuotas":true}}""",
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.Equal("login-required", result.Snapshot.Status);
        Assert.Single(result.Requests);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
