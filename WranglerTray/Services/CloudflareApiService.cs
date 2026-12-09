using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Text.Json;
using WranglerTray.Models;

namespace WranglerTray.Services;

public class CloudflareApiService
{
    private readonly CloudflareAuthService _authService;
    private readonly HttpClient _httpClient;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public CloudflareApiService(CloudflareAuthService authService)
        : this(authService, new HttpClient
        {
            BaseAddress = new Uri("https://api.cloudflare.com/client/v4/")
        })
    {
    }

    internal CloudflareApiService(CloudflareAuthService authService, HttpClient httpClient)
    {
        _authService = authService;
        _httpClient = httpClient;
    }

    public Task<List<CfAccount>> GetAccountsAsync()
        => ReadAccountsAsync(path => GetAsync<CloudflareResponse<List<CfAccount>>>(path));

    public Task<List<CfAccount>> GetAccountsForTokenAsync(string token, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Paste only the API token, without spaces or line breaks.");
        return ReadAccountsAsync(async path =>
        {
            using var response = await SendOnceAsync(path, token, cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<CloudflareResponse<List<CfAccount>>>(json, JsonOptions);
        });
    }

    private static async Task<List<CfAccount>> ReadAccountsAsync(
        Func<string, Task<CloudflareResponse<List<CfAccount>>?>> fetch)
    {
        var accounts = new List<CfAccount>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; ; page++)
        {
            string path = "accounts?per_page=50" + (page == 1 ? "" : $"&page={page}");
            var response = await fetch(path);
            if (response is not { Success: true, Result: { } batch })
                throw new InvalidDataException("Cloudflare did not return a valid account list.");
            int previousCount = accounts.Count;
            foreach (var account in batch)
            {
                if (string.IsNullOrWhiteSpace(account.Id))
                    throw new InvalidDataException("Cloudflare returned an account without an ID.");
                if (seen.Add(account.Id)) accounts.Add(account);
            }
            var info = response.ResultInfo;
            bool more = info?.TotalPages > 0 ? page < info.TotalPages :
                info?.TotalCount > 0 ? accounts.Count < info.TotalCount : batch.Count == 50;
            if (!more) return accounts;
            if (previousCount == accounts.Count)
                throw new InvalidDataException("Cloudflare account pagination did not advance.");
        }
    }

    /// <summary>
    /// Get the signed-in user's email (identity). Returns null if unavailable
    /// (e.g. an API token without user:read permission).
    /// </summary>
    public async Task<string?> GetUserEmailAsync()
    {
        try
        {
            return (await GetAsync<CloudflareResponse<CfUser>>("user"))?.Result?.Email;
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<CfWorkerScript>> GetWorkersAsync(string accountId)
        => (await GetAsync<CloudflareResponse<List<CfWorkerScript>>>(
            $"accounts/{accountId}/workers/scripts"))?.Result ?? [];

    public async Task<List<CfWorkerDeployment>> GetWorkerDeploymentsAsync(string accountId, string scriptName)
        => (await GetAsync<CloudflareResponse<CfWorkerDeploymentsResult>>(
            $"accounts/{accountId}/workers/scripts/{scriptName}/deployments"))?.Result?.Items ?? [];

    public async Task<List<CfPagesProject>> GetPagesProjectsAsync(string accountId)
        => (await GetAsync<CloudflareResponse<List<CfPagesProject>>>(
            $"accounts/{accountId}/pages/projects"))?.Result ?? [];

    public async Task<List<CfPagesDeployment>> GetPagesDeploymentsAsync(string accountId, string projectName)
        => (await GetAsync<CloudflareResponse<List<CfPagesDeployment>>>(
            $"accounts/{accountId}/pages/projects/{projectName}/deployments"))?.Result ?? [];

    /// <summary>
    /// Verify the token works by fetching accounts.
    /// </summary>
    public async Task<bool> VerifyTokenAsync()
    {
        try
        {
            var accounts = await GetAccountsAsync();
            return accounts.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task<T?> GetAsync<T>(string path)
    {
        using var response = await SendWithRetryAsync(path);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    /// <summary>
    /// Send a GET request. If it returns 401 while using OAuth, force a
    /// token refresh and retry once; if it still fails, mark auth as lost so the
    /// UI prompts for re-login.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(string path)
    {
        var token = await _authService.GetAccessTokenAsync();
        if (token == null)
            throw new InvalidOperationException("Cloudflare login is required. Sign in again in Settings.");

        var response = await SendOnceAsync(path, token);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        if (_authService.AuthMode == AuthMode.CloudflareOAuth)
        {
            string? fresh;
            try
            {
                fresh = await _authService.GetAccessTokenAsync(rejectedToken: token);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            if (fresh != null)
            {
                response.Dispose();
                token = fresh;
                response = await SendOnceAsync(path, token);
                if (response.StatusCode != HttpStatusCode.Unauthorized)
                    return response;
            }
        }

        _authService.MarkAuthLost(token);
        return response;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(string path, string token, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _httpClient.SendAsync(request, cancellationToken);
    }
}
