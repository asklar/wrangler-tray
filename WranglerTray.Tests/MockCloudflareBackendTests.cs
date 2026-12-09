using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using WranglerTray.Tests.Mocks;
using Xunit;

namespace WranglerTray.Tests;

public sealed class MockCloudflareBackendTests
{
    [Fact]
    public async Task BackendPaginatesResultsAndEmitsCloudflarePaginationMetadata()
    {
        using var backend = new MockCloudflareBackend(new ManualTimeProvider());
        backend.AcceptToken("token");
        backend.SetResult("accounts", JsonNode.Parse("""
            [{"id":"a","name":"First"},{"id":"b","name":"Second"},{"id":"c","name":"Third"}]
            """)!, pageSize: 2);
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token");

        var first = JsonNode.Parse(await client.GetStringAsync("accounts"))!;
        var second = JsonNode.Parse(await client.GetStringAsync("accounts?page=2&per_page=2"))!;
        var empty = JsonNode.Parse(await client.GetStringAsync("accounts?page=3&per_page=2"))!;

        Assert.Equal(2, first["result"]!.AsArray().Count);
        Assert.Equal("c", Assert.Single(second["result"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal(2, second["result_info"]!["page"]!.GetValue<int>());
        Assert.Equal(2, second["result_info"]!["per_page"]!.GetValue<int>());
        Assert.Equal(1, second["result_info"]!["count"]!.GetValue<int>());
        Assert.Equal(3, second["result_info"]!["total_count"]!.GetValue<int>());
        Assert.Equal(2, second["result_info"]!["total_pages"]!.GetValue<int>());
        Assert.Empty(empty["result"]!.AsArray());
    }

    [Fact]
    public async Task TokensCanExpireAndBeRevokedIndependentlyOfWranglerState()
    {
        var clock = new ManualTimeProvider();
        using var backend = new MockCloudflareBackend(clock);
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token");
        backend.AcceptToken("token", clock.GetUtcNow().AddMinutes(1));
        using var valid = await client.GetAsync("accounts");
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        using var expired = await client.GetAsync("accounts");
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

        backend.AcceptToken("token");
        backend.RevokeToken("token");
        using var revoked = await client.GetAsync("accounts");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        var error = JsonNode.Parse(await revoked.Content.ReadAsStringAsync())!;
        Assert.False(error["success"]!.GetValue<bool>());
        Assert.Equal(10000, error["errors"]![0]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task RateLimitResponseCarriesRetryAfterAndOnlyAppliesOnce()
    {
        using var backend = new MockCloudflareBackend(new ManualTimeProvider());
        backend.AcceptToken("token");
        backend.FailNext("accounts", HttpStatusCode.TooManyRequests, code: 1015,
            retryAfter: TimeSpan.FromSeconds(30));
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token");

        using var limited = await client.GetAsync("accounts");
        using var recovered = await client.GetAsync("accounts");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Theory]
    [InlineData("missing-endpoint")]
    [InlineData("https://api.cloudflare.com/client/v4/accounts")]
    public async Task UnregisteredRoutesAndRealHostsFailClosed(string path)
    {
        using var backend = new MockCloudflareBackend(new ManualTimeProvider());
        backend.AcceptToken("token");
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token");

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync(path));
    }

    [Fact]
    public async Task PausedResponseUsesAnExplicitReleaseAndPreservesItsSnapshot()
    {
        using var backend = new MockCloudflareBackend(new ManualTimeProvider());
        backend.AcceptToken("token");
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token");
        using var pause = backend.PauseNextRequest("accounts/account-a/pages/projects/site-a/deployments");
        var pending = client.GetStringAsync("accounts/account-a/pages/projects/site-a/deployments");
        await pause.WaitForStartAsync();
        backend.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
        pause.Release();

        var before = JsonNode.Parse(await pending.WaitAsync(TimeSpan.FromSeconds(5)))!;
        var after = JsonNode.Parse(await client.GetStringAsync("accounts/account-a/pages/projects/site-a/deployments"))!;
        Assert.Equal("active", before["result"]![0]!["latest_stage"]!["status"]!.GetValue<string>());
        Assert.Equal("success", after["result"]![0]!["latest_stage"]!["status"]!.GetValue<string>());
    }
}
