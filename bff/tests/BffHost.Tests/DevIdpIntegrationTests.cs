using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using Microsoft.AspNetCore.WebUtilities;
using StrictBff.AspNetCore.Sessions;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;

namespace BffHost.Tests;

/// <summary>
/// The BFF against a real OpenID Connect server (DevIdp, built on OpenIddict) rather than the
/// hand-written fake: discovery, PKCE, code exchange, refresh and client credentials all go
/// through a maintained protocol implementation.
/// </summary>
[Trait("Category", "DevIdp")]
public sealed class DevIdpIntegrationTests : IAsyncLifetime
{
    private DownstreamEchoServer _downstream = null!;
    private DevIdpTestFactory _idp = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
        _idp = new DevIdpTestFactory();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
        await _idp.DisposeAsync();
    }

    [Fact]
    public async Task Discovery_AdvertisesWhatTheBffNeeds()
    {
        using var browser = _idp.CreateBrowserClient();

        var discovery = await browser.GetFromJsonAsync<JsonElement>(".well-known/openid-configuration");

        Assert.Equal(DevIdpTestFactory.Issuer, discovery.GetProperty("issuer").GetString());
        Assert.Contains("S256", Strings(discovery, "code_challenge_methods_supported"));
        Assert.Contains("client_credentials", Strings(discovery, "grant_types_supported"));
        Assert.Contains("refresh_token", Strings(discovery, "grant_types_supported"));
        Assert.True(discovery.TryGetProperty("end_session_endpoint", out _));
        Assert.True(discovery.TryGetProperty("revocation_endpoint", out _));
    }

    [Fact]
    public async Task ClientCredentials_IssuesAMachineTokenForTheDownstreamApi()
    {
        using var browser = _idp.CreateBrowserClient();

        using var res = await browser.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = InProcessOidcHandler.ClientId,
            ["client_secret"] = InProcessOidcHandler.ClientSecret,
        }));

        Assert.True(res.StatusCode == HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var token = ReadJwt((await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!);
        // RFC 9068: with no user involved, the subject is the client itself. SampleDownstreamApi relies on it.
        Assert.Equal(InProcessOidcHandler.ClientId, token.Subject);
        Assert.Equal(InProcessOidcHandler.ClientId, token.Claims.Single(c => c.Type == "azp").Value);
        Assert.Contains("angular-jig-downstream-api", token.Audiences);
    }

    [Fact]
    public async Task ClientCredentials_WithWrongSecret_IsRejected()
    {
        using var browser = _idp.CreateBrowserClient();

        using var res = await browser.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = InProcessOidcHandler.ClientId,
            ["client_secret"] = "wrong",
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task BffLogin_ThroughDevIdp_CreatesAnAuthenticatedSession_AndForwardsAUserToken()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();

        var cookie = await LoginThroughDevIdpAsync(client, "commander", "hero123");

        using var sessionRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={cookie}"]));
        var session = await sessionRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("authenticated", session?.Kind);
        Assert.Equal("dev-user-commander", session?.User?.Subject);
        Assert.Contains("commander", session?.User?.Roles ?? []);

        using var apiRes = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));
        Assert.Equal(HttpStatusCode.OK, apiRes.StatusCode);
        var bearer = (await apiRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString()!;
        var accessToken = ReadJwt(bearer["Bearer ".Length..]);
        Assert.Equal(DevIdpTestFactory.Issuer, accessToken.Issuer);
        Assert.Equal("dev-user-commander", accessToken.Subject);
        Assert.Contains("angular-jig-downstream-api", accessToken.Audiences);
        Assert.Contains(accessToken.Claims, c => c.Type == "roles" && c.Value == "commander");
        Assert.Contains(accessToken.Claims, c => c.Type == "sid");
    }

    [Fact]
    public async Task BffRefresh_ThroughDevIdp_IssuesANewAccessToken()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        var cookie = await LoginThroughDevIdpAsync(client, "operator", "hero123");

        using var first = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));
        var firstToken = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();

        // DevIdp access tokens last 5 minutes; move the BFF's clock past that (still inside the
        // 30-minute sliding session) so the next call must refresh through DevIdp.
        bff.Clock.Advance(TimeSpan.FromMinutes(6));

        using var second = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondToken = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString();
        Assert.NotEqual(firstToken, secondToken);
    }

    [Fact]
    public async Task WrongPassword_DoesNotIssueACode()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        using var browser = _idp.CreateBrowserClient();

        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
        using var authorizeRes = await browser.GetAsync(loginRes.Headers.Location);
        using var formRes = await browser.PostAsync(
            "account/login",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "commander",
                ["password"] = "wrong",
                ["returnUrl"] = ReturnUrlFrom(authorizeRes.Headers.Location!),
            }));

        Assert.Equal(HttpStatusCode.Unauthorized, formRes.StatusCode);
    }

    [Fact]
    public void DevIdp_RefusesToStartOutsideDevelopment()
    {
        using var production = new DevIdpTestFactory("Production");

        var error = Assert.Throws<InvalidOperationException>(() => production.CreateClient());
        Assert.Contains("Development", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SampleApi_ServesUserAndAppTokens_AndRefusesTheAppTokenOnUserEndpoints()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();

        // The tokens the BFF actually forwards: a guest call carries the app token, a signed-in call the user's.
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        var guest = ExtractCookieValue(guestRes, "__Host-Http-bff_session");
        var appToken = await ForwardedBearerAsync(client, guest);
        var userToken = await ForwardedBearerAsync(client, await LoginThroughDevIdpAsync(client, "commander", "hero123"));

        using var api = new SampleApiTestFactory(_idp);
        using var apiClient = api.CreateClient();

        using (var appSecrets = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/admin/secrets", appToken)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, appSecrets.StatusCode);
        }

        using (var userSecrets = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/admin/secrets", userToken)))
        {
            Assert.Equal(HttpStatusCode.OK, userSecrets.StatusCode);
        }

        using (var appAssets = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/ops/assets", appToken)))
        {
            Assert.Equal(HttpStatusCode.OK, appAssets.StatusCode);
            var body = await appAssets.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("application", body.GetProperty("actorType").GetString());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("ownerSub").ValueKind);
            Assert.All(body.GetProperty("assets").EnumerateArray(), a => Assert.Equal("public", a.GetProperty("scope").GetString()));
        }

        using (var appProfile = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/ops/profile", appToken)))
        {
            var body = await appProfile.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, body.GetProperty("subject").ValueKind);
        }

        using (var userAssets = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/ops/assets", userToken)))
        {
            var body = await userAssets.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("dev-user-commander", body.GetProperty("ownerSub").GetString());
            Assert.All(body.GetProperty("assets").EnumerateArray(), a => Assert.Equal("private", a.GetProperty("scope").GetString()));
        }
    }

    [Fact]
    public async Task SampleApi_RefusesTheAppToken_EvenWhenTheIdpGrantsItTheCommanderRole()
    {
        // IdPs can assign roles to a service account; the user-only check must not lean on the role.
        using var idp = new DevIdpTestFactory(extraConfig: new Dictionary<string, string?>
        {
            ["DevIdp:Clients:0:ServiceAccountRoles:0"] = "commander",
        });
        using var browser = idp.CreateBrowserClient();
        using var tokenRes = await browser.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = InProcessOidcHandler.ClientId,
            ["client_secret"] = InProcessOidcHandler.ClientSecret,
        }));
        Assert.True(tokenRes.StatusCode == HttpStatusCode.OK, await tokenRes.Content.ReadAsStringAsync());
        var appToken = (await tokenRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        Assert.Contains(ReadJwt(appToken).Claims, c => c.Type == "roles" && c.Value == "commander");

        using var api = new SampleApiTestFactory(idp);
        using var apiClient = api.CreateClient();
        using var secrets = await apiClient.SendAsync(Bearer(HttpMethod.Get, "/api/admin/secrets", appToken));

        Assert.Equal(HttpStatusCode.Forbidden, secrets.StatusCode);
    }

    private static async Task<string> ForwardedBearerAsync(HttpClient bffClient, string sessionCookie)
    {
        using var res = await bffClient.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={sessionCookie}"]));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var bearer = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString()!;
        return bearer["Bearer ".Length..];
    }

    private static HttpRequestMessage Bearer(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private BffTestAppFactory CreateBff() => new(
        _downstream.BaseUrl,
        extraConfig: new Dictionary<string, string?> { ["Bff:Oidc:Authority"] = DevIdpTestFactory.Issuer },
        idpBackchannelHandler: _idp.CreateBackchannelHandler);

    /// <summary>Drives the browser leg: BFF login, DevIdp authorize, sign-in form, back to the BFF callback.</summary>
    private async Task<string> LoginThroughDevIdpAsync(HttpClient bffClient, string username, string password)
    {
        using var browser = _idp.CreateBrowserClient();

        using var loginRes = await bffClient.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
        Assert.Equal(HttpStatusCode.Redirect, loginRes.StatusCode);
        var authorizeUri = loginRes.Headers.Location!;
        Assert.StartsWith(DevIdpTestFactory.Issuer, authorizeUri.ToString(), StringComparison.Ordinal);
        var tx = ExtractTxCookie(loginRes);

        using var authorizeRes = await browser.GetAsync(authorizeUri);
        Assert.True(authorizeRes.StatusCode == HttpStatusCode.Redirect, $"{authorizeUri}\n{await authorizeRes.Content.ReadAsStringAsync()}");

        using var formRes = await browser.PostAsync(
            "account/login",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = username,
                ["password"] = password,
                ["returnUrl"] = ReturnUrlFrom(authorizeRes.Headers.Location!),
            }));
        Assert.Equal(HttpStatusCode.Redirect, formRes.StatusCode);

        using var codeRes = await browser.GetAsync(formRes.Headers.Location);
        Assert.Equal(HttpStatusCode.Redirect, codeRes.StatusCode);
        var callback = codeRes.Headers.Location!;
        Assert.StartsWith("https://app.test/bff/callback", callback.ToString(), StringComparison.Ordinal);

        var query = QueryHelpers.ParseQuery(callback.Query);
        using var completeRes = await bffClient.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(query["code"], query["state"], null, null, query["iss"]),
            cookies: [$"{tx.Name}={tx.Value}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        return ExtractCookieValue(completeRes, "__Host-Http-bff_session");
    }

    private static string ReturnUrlFrom(Uri loginRedirect)
    {
        var query = QueryHelpers.ParseQuery(new Uri(new Uri(DevIdpTestFactory.Issuer), loginRedirect).Query);
        return query["ReturnUrl"].ToString();
    }

    private static JwtSecurityToken ReadJwt(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token);

    private static IEnumerable<string?> Strings(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(e => e.GetString());
}
