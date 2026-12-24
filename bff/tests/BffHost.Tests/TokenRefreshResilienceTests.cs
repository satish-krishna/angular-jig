using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;

namespace BffHost.Tests;

/// <summary>
/// RFC 10017 section 6.1.2.2: a refresh that fails for a temporary reason must not log the user out.
/// Only invalid_grant ends the session.
/// </summary>
[Trait("Category", "SecurityInvariant")]
public sealed class TokenRefreshResilienceTests : IAsyncLifetime
{
    // Access tokens live 120 s and the BFF refreshes 60 s early (RefreshSkew), so:
    //   +80 s  -> refresh is due, but the current token is still valid;
    //   +130 s -> the current token has actually expired.
    private static readonly TimeSpan RefreshDueButTokenValid = TimeSpan.FromSeconds(80);
    private static readonly TimeSpan TokenExpired = TimeSpan.FromSeconds(130);

    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
    }

    public static TheoryData<string> TemporaryFailures => new()
    {
        "timeout",
        "network",
        "429",
        "500",
        "502",
        "503",
        "504",
        "invalid_client",
        "invalid_request",
    };

    [Theory]
    [MemberData(nameof(TemporaryFailures))]
    public async Task TemporaryRefreshFailure_WhileTokenStillValid_UsesCurrentTokenAndKeepsSession(string failure)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var cookie = await PerformLoginAsync(factory, client);

        factory.OidcHandler.RefreshFailure = CreateFailure(failure);
        factory.Clock.Advance(RefreshDueButTokenValid);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, factory.OidcHandler.RefreshCallCount);
        var bearer = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();
        Assert.StartsWith("Bearer ", bearer);
        Assert.False(res.Headers.Contains("Set-Cookie"), "A kept session must not have its cookie cleared.");

        await AssertSessionStillAuthenticatedAsync(client, cookie);
    }

    [Theory]
    [MemberData(nameof(TemporaryFailures))]
    public async Task TemporaryRefreshFailure_AfterTokenExpired_Returns503AndKeepsSession(string failure)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var cookie = await PerformLoginAsync(factory, client);

        factory.OidcHandler.RefreshFailure = CreateFailure(failure);
        factory.Clock.Advance(TokenExpired);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("token_refresh_unavailable", body.GetProperty("error").GetString());
        Assert.False(res.Headers.Contains("Set-Cookie"), "A kept session must not have its cookie cleared.");
        await AssertSessionStillAuthenticatedAsync(client, cookie);

        // Once the IdP recovers, the same session refreshes and proceeds.
        factory.OidcHandler.RefreshFailure = null;
        using var recovered = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Fact]
    public async Task InvalidGrant_EndsTheSession()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var cookie = await PerformLoginAsync(factory, client);

        factory.OidcHandler.RefreshFailure = () => InProcessOidcHandler.OAuthError(HttpStatusCode.BadRequest, "invalid_grant");
        factory.Clock.Advance(RefreshDueButTokenValid);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Contains("session_expired", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var sessionRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={cookie}"]));
        var session = await sessionRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("anonymous", session.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task InvalidClient_IsLoggedAsAnError()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var cookie = await PerformLoginAsync(factory, client);

        factory.OidcHandler.RefreshFailure = CreateFailure("invalid_client");
        factory.Clock.Advance(RefreshDueButTokenValid);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains(
            factory.Logs.Entries,
            e => e.Level == LogLevel.Error && e.Message.Contains("invalid_client", StringComparison.Ordinal));
    }

    private BffTestAppFactory CreateFactory()
    {
        var factory = new BffTestAppFactory(_downstream.BaseUrl);
        factory.OidcHandler.AccessTokenLifetimeSeconds = 120;
        return factory;
    }

    private static Func<HttpResponseMessage> CreateFailure(string failure) => failure switch
    {
        "timeout" => () => throw new TaskCanceledException("IdP timed out", new TimeoutException()),
        "network" => () => throw new HttpRequestException("Connection refused"),
        "invalid_client" => () => InProcessOidcHandler.OAuthError(HttpStatusCode.Unauthorized, "invalid_client"),
        "invalid_request" => () => InProcessOidcHandler.OAuthError(HttpStatusCode.BadRequest, "invalid_request"),
        _ => () => new HttpResponseMessage((HttpStatusCode)int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture)),
    };

    private static async Task AssertSessionStillAuthenticatedAsync(HttpClient client, string cookie)
    {
        using var sessionRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={cookie}"]));
        var session = await sessionRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("authenticated", session.GetProperty("kind").GetString());
    }
}
