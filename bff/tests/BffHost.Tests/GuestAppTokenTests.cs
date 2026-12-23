using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using StrictBff.AspNetCore.Sessions;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;

namespace BffHost.Tests;

/// <summary>
/// Guests belong to the BFF (ADR-0004). Downstream APIs see one application, calling with the BFF's
/// own client-credentials token, and never learn which guest is behind a call. Data that belongs to
/// one guest therefore lives in that guest's BFF session, never downstream.
/// </summary>
[Trait("Category", "SecurityInvariant")]
public sealed class GuestAppTokenTests : IAsyncLifetime
{
    private const string NotesKey = "guest-drafts";

    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
    }

    private BffTestAppFactory CreateFactory(IReadOnlyDictionary<string, string?>? extraConfig = null) =>
        new(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>(extraConfig ?? new Dictionary<string, string?>())
        {
            ["Bff:SessionData:ClientAllowedKeys:" + NotesKey] = "Mutable",
        });

    private static async Task<string> CreateGuestAsync(HttpClient client)
    {
        using var res = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return ExtractCookieValue(res, "__Host-Http-bff_session");
    }

    [Fact]
    public async Task GuestCall_CarriesTheBffsClientCredentialsToken()
    {
        using var factory = CreateFactory(new Dictionary<string, string?> { ["Bff:Guest:DownstreamScopes:0"] = "guest-api" });
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var echo = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("Bearer app_token_", echo.GetProperty("authorization").GetString());
        Assert.Equal("guest", echo.GetProperty("sessionKind").GetString());

        var form = factory.OidcHandler.LastClientCredentialsForm;
        Assert.NotNull(form);
        Assert.Equal(InProcessOidcHandler.ClientId, form["client_id"]);
        Assert.Equal(InProcessOidcHandler.ClientSecret, form["client_secret"]);
        Assert.Equal("guest-api", form["scope"]);
    }

    [Fact]
    public async Task AppToken_IsSharedByEveryGuest_AndFetchedAgainOnlyAfterItExpires()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var guestA = await CreateGuestAsync(client);
        var guestB = await CreateGuestAsync(client);

        using var a1 = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guestA}"]));
        using var b1 = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guestB}"]));
        Assert.Equal(HttpStatusCode.OK, a1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b1.StatusCode);
        var tokenA = (await a1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();
        var tokenB = (await b1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();
        Assert.Equal(tokenA, tokenB);
        Assert.Equal(1, factory.OidcHandler.ClientCredentialsCallCount);

        // The token lives 600 s; after that the BFF must fetch a new one.
        factory.Clock.Advance(TimeSpan.FromSeconds(601));
        using var a2 = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guestA}"]));
        Assert.Equal(HttpStatusCode.OK, a2.StatusCode);
        var tokenA2 = (await a2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();
        Assert.NotEqual(tokenA, tokenA2);
        Assert.Equal(2, factory.OidcHandler.ClientCredentialsCallCount);
    }

    [Fact]
    public async Task ConcurrentGuestCalls_FetchTheAppTokenOnce()
    {
        using var factory = CreateFactory();
        factory.OidcHandler.ClientCredentialsDelay = TimeSpan.FromMilliseconds(300);
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, factory.OidcHandler.ClientCredentialsCallCount);
        foreach (var r in responses)
        {
            r.Dispose();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_client")]
    public async Task IdpRefusingTheAppToken_Returns503_AndKeepsTheGuestSession(HttpStatusCode status, string error)
    {
        using var factory = CreateFactory();
        factory.OidcHandler.ClientCredentialsFailure = () => InProcessOidcHandler.OAuthError(status, error);
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("app_token_unavailable", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.True(res.Headers.Contains("Retry-After"));

        using var session = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={guest}"]));
        Assert.Equal("guest", (await session.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);
    }

    [Fact]
    public async Task SlowFailingIdp_IsCalledOnce_AndEveryQueuedGuestGets503()
    {
        using var factory = CreateFactory();
        factory.OidcHandler.ClientCredentialsDelay = TimeSpan.FromMilliseconds(500);
        factory.OidcHandler.ClientCredentialsFailure = () => InProcessOidcHandler.OAuthError(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable");
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode));
        Assert.Equal(1, factory.OidcHandler.ClientCredentialsCallCount);
        foreach (var r in responses)
        {
            r.Dispose();
        }

        // After the Retry-After window the BFF tries the IdP again.
        factory.OidcHandler.ClientCredentialsFailure = null;
        factory.OidcHandler.ClientCredentialsDelay = TimeSpan.Zero;
        factory.Clock.Advance(TimeSpan.FromSeconds(6));
        using var recovered = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]));
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(2, factory.OidcHandler.ClientCredentialsCallCount);
    }

    [Fact]
    public async Task HungIdp_TimesOut_AtTheBackchannelTimeout()
    {
        using var factory = CreateFactory(new Dictionary<string, string?> { ["Bff:Oidc:BackchannelTimeout"] = "00:00:01" });
        factory.OidcHandler.ClientCredentialsDelay = TimeSpan.FromSeconds(30);
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={guest}"]));
        watch.Stop();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task AuthenticatedCall_StillCarriesTheUsersOwnToken()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var cookie = await PerformLoginAsync(factory, client);

        using var res = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var echo = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("app_token_", echo.GetProperty("authorization").GetString());
        Assert.Equal(0, factory.OidcHandler.ClientCredentialsCallCount);
    }

    [Fact]
    public async Task TwoGuestSessions_CannotReadEachOthersNotes()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var guestA = await CreateGuestAsync(client);
        var guestB = await CreateGuestAsync(client);

        using var writeA = await client.SendAsync(CreateUiPut($"/bff/session/items/{NotesKey}", new { value = """["a's note"]""" }, cookies: [$"__Host-Http-bff_session={guestA}"]));
        Assert.Equal(HttpStatusCode.Created, writeA.StatusCode);

        using var readB = await client.SendAsync(CreateUiGet($"/bff/session/items/{NotesKey}", cookies: [$"__Host-Http-bff_session={guestB}"]));
        Assert.Equal(HttpStatusCode.NotFound, readB.StatusCode);

        using var writeB = await client.SendAsync(CreateUiPut($"/bff/session/items/{NotesKey}", new { value = """["b's note"]""" }, cookies: [$"__Host-Http-bff_session={guestB}"]));
        Assert.Equal(HttpStatusCode.Created, writeB.StatusCode);

        using var readA = await client.SendAsync(CreateUiGet($"/bff/session/items/{NotesKey}", cookies: [$"__Host-Http-bff_session={guestA}"]));
        Assert.Equal(HttpStatusCode.OK, readA.StatusCode);
        Assert.Equal("""["a's note"]""", (await readA.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetString());
    }

    [Fact]
    public async Task GuestNotes_SurviveSignIn()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateHttpsClient();
        var guest = await CreateGuestAsync(client);
        using var write = await client.SendAsync(CreateUiPut($"/bff/session/items/{NotesKey}", new { value = """["keep me"]""" }, cookies: [$"__Host-Http-bff_session={guest}"]));
        Assert.Equal(HttpStatusCode.Created, write.StatusCode);

        var user = await PerformLoginAsync(factory, client, sessionCookie: guest);

        Assert.NotEqual(guest, user);
        using var session = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={user}"]));
        var dto = await session.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("authenticated", dto?.Kind);
        Assert.Equal("succeeded", dto?.GuestUpgradeStatus);

        using var read = await client.SendAsync(CreateUiGet($"/bff/session/items/{NotesKey}", cookies: [$"__Host-Http-bff_session={user}"]));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("""["keep me"]""", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetString());

        // The guest session is gone, so its cookie reads nothing.
        using var oldRead = await client.SendAsync(CreateUiGet($"/bff/session/items/{NotesKey}", cookies: [$"__Host-Http-bff_session={guest}"]));
        Assert.NotEqual(HttpStatusCode.OK, oldRead.StatusCode);
    }
}
