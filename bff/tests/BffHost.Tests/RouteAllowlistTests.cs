using System.Net;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BffHost.Tests;

/// <summary>
/// RFC 10017 section 6.1.3.6: the BFF forwards only explicitly listed API endpoints, and an
/// endpoint nobody listed fails loudly instead of being proxied by a catch-all.
/// </summary>
[Trait("Category", "SecurityInvariant")]
public sealed class RouteAllowlistTests : IAsyncLifetime
{
    private DownstreamEchoServer _downstream = null!;
    private DownstreamEchoServer _spaDevServer = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
        _spaDevServer = await DownstreamEchoServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
        await _spaDevServer.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnlistedApiPath_Returns404RouteNotListed_AndLogsWhereToAddIt(bool devProxy)
    {
        using var factory = CreateFactory(devProxy);
        using var client = factory.CreateHttpsClient();

        using var res = await client.SendAsync(CreateUiRequest(HttpMethod.Get, "/api/ops/unlisted-thing"));

        await AssertRouteNotListedAsync(res);
        AssertWarningLogged(factory, "GET", "/api/ops/unlisted-thing");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListedPathWithUnlistedMethod_Returns404RouteNotListed(bool devProxy)
    {
        using var factory = CreateFactory(devProxy);
        using var client = factory.CreateHttpsClient();

        using var res = await client.SendAsync(CreateUiRequest(HttpMethod.Delete, "/api/public/ping"));

        await AssertRouteNotListedAsync(res);
        AssertWarningLogged(factory, "DELETE", "/api/public/ping");
    }

    [Fact]
    public async Task ListedPathAndMethod_IsStillForwarded()
    {
        using var factory = CreateFactory(devProxy: false);
        using var client = factory.CreateHttpsClient();

        using var res = await client.SendAsync(CreateUiRequest(HttpMethod.Get, "/api/public/ping"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("/api/public/ping", body.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public async Task ListedRouteWithParameter_MatchesConcreteValues()
    {
        using var factory = CreateFactory(
            devProxy: false,
            routes: [new TestApiRoute("api-items", "/api/items/{id}", ["GET"], "AllowAnonymous")]);
        using var client = factory.CreateHttpsClient();

        using var res = await client.SendAsync(CreateUiRequest(HttpMethod.Get, "/api/items/42"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task UnlistedRequest_StillRequiresTheUiGuard()
    {
        using var factory = CreateFactory(devProxy: false);
        using var client = factory.CreateHttpsClient();

        // No X-CSRF and no Fetch Metadata: the UI guard must reject before any route decision.
        using var res = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/ops/unlisted-thing"));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task LoggedValues_AreSanitized()
    {
        using var factory = CreateFactory(devProxy: false);
        using var client = factory.CreateHttpsClient();

        var longSegment = new string('a', 600);
        using var res = await client.SendAsync(CreateUiRequest(HttpMethod.Get, $"/api/{longSegment}%0d%0aFAKE-LOG-LINE"));

        await AssertRouteNotListedAsync(res);
        var warning = Assert.Single(RouteNotListedWarnings(factory));
        Assert.DoesNotContain('\r', warning);
        Assert.DoesNotContain('\n', warning);
        Assert.True(warning.Length < 600, $"Logged message was not truncated ({warning.Length} chars).");
    }

    [Theory]
    [InlineData("/api/{**catch-all}")]
    [InlineData("/api/ops/{*rest}")]
    public void CatchAllRoutePath_IsAStartupError(string path)
    {
        var error = AssertStartupFails([new TestApiRoute("api-wide", path, ["GET"], "AuthenticatedOnly")]);

        Assert.Contains("catch-all", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("api-wide", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RouteWithoutMethods_IsAStartupError()
    {
        var error = AssertStartupFails([new TestApiRoute("api-no-methods", "/api/ops/profile", [], "AuthenticatedOnly")]);

        Assert.Contains("Methods", error.Message, StringComparison.Ordinal);
        Assert.Contains("api-no-methods", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RouteWithUnknownMethod_IsAStartupError()
    {
        var error = AssertStartupFails([new TestApiRoute("api-bad-method", "/api/ops/profile", ["FETCH"], "AuthenticatedOnly")]);

        Assert.Contains("FETCH", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyRouteList_IsAStartupError()
    {
        var error = AssertStartupFails([]);

        Assert.Contains("Bff:ApiRoutes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateRouteId_IsAStartupError()
    {
        var error = AssertStartupFails(
        [
            new TestApiRoute("api-dup", "/api/a", ["GET"], "AuthenticatedOnly"),
            new TestApiRoute("api-dup", "/api/b", ["GET"], "AuthenticatedOnly"),
        ]);

        Assert.Contains("api-dup", error.Message, StringComparison.Ordinal);
    }

    private BffTestAppFactory CreateFactory(bool devProxy, IReadOnlyList<TestApiRoute>? routes = null) =>
        new(
            _downstream.BaseUrl,
            spaDevServerUrl: devProxy ? _spaDevServer.BaseUrl : null,
            apiRoutes: routes);

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MaxValue - 1)]
    public void RouteOrderAtOrAfterTheRefusal_IsAStartupError(int order)
    {
        // Such a route would lose to the route_not_listed refusal and never be reached.
        var error = AssertStartupFails(
            [new TestApiRoute("api-late", "/api/ops/profile", ["GET"], "AuthenticatedOnly")],
            new Dictionary<string, string?> { ["Bff:ApiRoutes:0:Order"] = order.ToString(System.Globalization.CultureInfo.InvariantCulture) });

        Assert.Contains("api-late", error.Message, StringComparison.Ordinal);
        Assert.Contains("Order", error.Message, StringComparison.Ordinal);
    }

    private InvalidOperationException AssertStartupFails(
        IReadOnlyList<TestApiRoute> routes,
        IReadOnlyDictionary<string, string?>? extraConfig = null)
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, apiRoutes: routes, extraConfig: extraConfig);
        return Assert.Throws<InvalidOperationException>(() => factory.CreateHttpsClient());
    }

    private static async Task AssertRouteNotListedAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        var raw = await res.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(raw);
        Assert.Equal("route_not_listed", body.RootElement.GetProperty("error").GetString());

        // The configuration hint is for operators, not callers.
        Assert.DoesNotContain("ApiRoutes", raw, StringComparison.OrdinalIgnoreCase);
        Assert.False(body.RootElement.TryGetProperty("path", out _), "Refusal must not echo a downstream response.");
    }

    private static IEnumerable<string> RouteNotListedWarnings(BffTestAppFactory factory) =>
        factory.Logs.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("Bff:ApiRoutes", StringComparison.Ordinal))
            .Select(e => e.Message);

    private static void AssertWarningLogged(BffTestAppFactory factory, string method, string path)
    {
        var warning = Assert.Single(RouteNotListedWarnings(factory));
        Assert.Contains(method, warning, StringComparison.Ordinal);
        Assert.Contains(path, warning, StringComparison.Ordinal);
    }

    private static HttpRequestMessage CreateUiRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        return req;
    }
}
