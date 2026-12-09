using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace WranglerTray.Tests.Mocks;

internal sealed class MockCloudflareBackend : HttpMessageHandler
{
    private const string ApiPrefix = "/client/v4/";
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Endpoint> _endpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset?> _acceptedTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>>>> _overrides = new();
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

    public MockCloudflareBackend(TimeProvider clock)
    {
        _clock = clock;
        using var stream = typeof(MockCloudflareBackend).Assembly.GetManifestResourceStream(
            "WranglerTray.Tests.Fixtures.cloudflare-responses.json")
            ?? throw new InvalidOperationException("Cloudflare response fixtures are missing.");
        var fixtures = JsonNode.Parse(stream)?.AsObject()
            ?? throw new InvalidDataException("Cloudflare response fixtures must be an object.");
        foreach (var (path, body) in fixtures)
            _endpoints.Add(path, new Endpoint(body?.DeepClone().AsObject()
                ?? throw new InvalidDataException($"Missing response fixture for {path}."), 20));
    }

    public HttpClient CreateClient() => new(this, disposeHandler: false)
    {
        BaseAddress = new Uri("https://cloudflare.test/client/v4/")
    };

    public void AcceptToken(string token, DateTimeOffset? expiresAt = null)
    {
        lock (_sync) _acceptedTokens[token] = expiresAt;
    }

    public void RevokeToken(string token)
    {
        lock (_sync) _acceptedTokens.Remove(token);
    }

    public void SetResult(string path, JsonNode result, int pageSize = 20)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var body = new JsonObject
        {
            ["success"] = true,
            ["errors"] = new JsonArray(),
            ["messages"] = new JsonArray(),
            ["result"] = result.DeepClone()
        };
        lock (_sync) _endpoints[NormalizePath(path)] = new Endpoint(body, pageSize);
    }

    public JsonNode GetResult(string path)
    {
        lock (_sync)
        {
            return _endpoints[NormalizePath(path)].Body["result"]?.DeepClone()
                ?? throw new InvalidDataException($"Missing result for {path}.");
        }
    }

    public void SetPagesDeploymentStatus(string accountId, string project, string deploymentId, string status)
    {
        lock (_sync)
        {
            var result = _endpoints[$"accounts/{accountId}/pages/projects/{project}/deployments"].Body["result"]!.AsArray();
            var deployment = result.Single(item => item?["id"]?.GetValue<string>() == deploymentId)
                ?? throw new InvalidDataException($"Missing deployment {deploymentId}.");
            deployment["latest_stage"] = new JsonObject { ["name"] = "deploy", ["status"] = status };
            deployment["modified_on"] = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        }
    }

    public void FailNext(string path, HttpStatusCode status, int code = 1000,
        string message = "Simulated Cloudflare failure.", TimeSpan? retryAfter = null)
    {
        if ((int)status < 400)
            throw new ArgumentOutOfRangeException(nameof(status), "A failure must have an HTTP error status.");
        Enqueue(path, (_, _) =>
        {
            var response = Error(status, code, message);
            if (retryAfter.HasValue)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
            return Task.FromResult(response);
        });
    }

    public void RespondNext(string path, string json, HttpStatusCode status = HttpStatusCode.OK)
        => Enqueue(path, (_, _) => Task.FromResult(JsonResponse(status, json)));

    public void ThrowNext(string path, Exception error)
        => Enqueue(path, (_, _) => Task.FromException<HttpResponseMessage>(error));

    public PausedOperation PauseNextRequest(string path)
    {
        var pause = new PausedOperation();
        Enqueue(path, async (request, cancellationToken) =>
        {
            var response = Respond(request);
            try
            {
                await pause.WaitAsync(cancellationToken);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        });
        return pause;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri ?? throw new InvalidOperationException("A mock request requires a URI.");
        if (uri.Scheme != "https" || uri.Host != "cloudflare.test" ||
            !uri.AbsolutePath.StartsWith(ApiPrefix, StringComparison.Ordinal) || request.Method != HttpMethod.Get)
            throw new InvalidOperationException($"Unexpected mock Cloudflare request: {request.Method} {uri}");

        var recorded = new RecordedRequest(uri.AbsolutePath[ApiPrefix.Length..], uri.PathAndQuery,
            request.Headers.Authorization?.Scheme == "Bearer" ? request.Headers.Authorization.Parameter : null,
            uri.Query);
        _requests.Enqueue(recorded);

        Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>>? next = null;
        lock (_sync)
        {
            if (recorded.Token == null || !_acceptedTokens.TryGetValue(recorded.Token, out var expiry) ||
                expiry <= _clock.GetUtcNow())
                return Task.FromResult(Error(HttpStatusCode.Unauthorized, 10000, "Authentication error"));
            if (_overrides.TryGetValue(recorded.Path, out var queue) && queue.Count > 0)
                next = queue.Dequeue();
        }

        // There is deliberately no network fallback, including for unexpected routes.
        return next != null ? next(recorded, cancellationToken) : Task.FromResult(Respond(recorded));
    }

    private HttpResponseMessage Respond(RecordedRequest request)
    {
        JsonObject body;
        int pageSize;
        lock (_sync)
        {
            if (!_endpoints.TryGetValue(request.Path, out var endpoint))
                throw new InvalidOperationException($"No mock Cloudflare endpoint registered for {request.Path}.");
            body = endpoint.Body.DeepClone().AsObject();
            pageSize = endpoint.PageSize;
        }

        if (body["result"] is JsonArray items)
        {
            var query = request.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(pair => Uri.UnescapeDataString(pair[0]),
                    pair => pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "");
            if (!TryPositiveInt(query, "page", 1, out int page) ||
                !TryPositiveInt(query, "per_page", pageSize, out int perPage))
                return Error(HttpStatusCode.BadRequest, 1000, "Invalid pagination parameters.");

            var pageItems = items.Skip((int)Math.Min((long)(page - 1) * perPage, items.Count)).Take(perPage).ToArray();
            body["result"] = new JsonArray(pageItems.Select(item => item?.DeepClone()).ToArray());
            body["result_info"] = new JsonObject
            {
                ["page"] = page,
                ["per_page"] = perPage,
                ["count"] = pageItems.Length,
                ["total_count"] = items.Count,
                ["total_pages"] = (int)Math.Ceiling((double)items.Count / perPage)
            };
        }
        return JsonResponse(HttpStatusCode.OK, body.ToJsonString());
    }

    private void Enqueue(string path, Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> response)
    {
        lock (_sync)
        {
            string key = NormalizePath(path);
            if (!_overrides.TryGetValue(key, out var queue))
                _overrides[key] = queue = new();
            queue.Enqueue(response);
        }
    }

    private static bool TryPositiveInt(Dictionary<string, string> query, string name, int fallback, out int value)
    {
        value = fallback;
        return !query.TryGetValue(name, out string? text) ||
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('?') || Uri.IsWellFormedUriString(path, UriKind.Absolute))
            throw new ArgumentException("Register a relative API path without a query string.", nameof(path));
        return path.Trim('/');
    }

    private static HttpResponseMessage Error(HttpStatusCode status, int code, string message)
        => JsonResponse(status, new JsonObject
        {
            ["success"] = false,
            ["errors"] = new JsonArray(new JsonObject { ["code"] = code, ["message"] = message }),
            ["messages"] = new JsonArray(),
            ["result"] = null
        }.ToJsonString());

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    internal sealed record RecordedRequest(string Path, string PathAndQuery, string? Token, string Query);
    private sealed record Endpoint(JsonObject Body, int PageSize);
}
