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
        var token = DevIdpFlows.ReadJwt((await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!);
        // RFC 9068: with no user involved, the subject is the client itself. AppApi relies on it.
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

        var cookie = await DevIdpFlows.LoginThroughDevIdpAsync(_idp, client, "commander", "dev-password");

        using var sessionRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-Http-bff_session={cookie}"]));
        var session = await sessionRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("authenticated", session?.Kind);
        Assert.Equal("dev-user-commander", session?.User?.Subject);
        Assert.Contains("commander", session?.User?.Roles ?? []);

        using var apiRes = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={cookie}"]));
        Assert.Equal(HttpStatusCode.OK, apiRes.StatusCode);
        var bearer = (await apiRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString()!;
        var accessToken = DevIdpFlows.ReadJwt(bearer["Bearer ".Length..]);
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
        var cookie = await DevIdpFlows.LoginThroughDevIdpAsync(_idp, client, "operator", "dev-password");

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

        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/overview"));
        using var authorizeRes = await browser.GetAsync(loginRes.Headers.Location);
        using var formRes = await browser.PostAsync(
            "account/login",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "commander",
                ["password"] = "wrong",
                ["returnUrl"] = DevIdpFlows.ReturnUrlFrom(authorizeRes.Headers.Location!),
            }));

        Assert.Equal(HttpStatusCode.Unauthorized, formRes.StatusCode);
    }

    // A browser strips tab and newline characters from a URL before resolving it, so '/\t/evil.example'
    // becomes the scheme-relative '//evil.example'. The sign-in form must only ever return to DevIdp.
    [Theory]
    [InlineData("/\t/evil.example")]
    [InlineData("/\n/evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("https://evil.example/")]
    public async Task SignInForm_ReturnsOnlyToDevIdp(string returnUrl)
    {
        using var browser = _idp.CreateBrowserClient();

        using var formRes = await browser.PostAsync(
            "account/login",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "commander",
                ["password"] = "dev-password",
                ["returnUrl"] = returnUrl,
            }));

        Assert.Equal(HttpStatusCode.Redirect, formRes.StatusCode);
        Assert.Equal("/", formRes.Headers.Location!.OriginalString);
    }

    [Fact]
    public void DevIdp_RefusesToStartOutsideDevelopment()
    {
        using var production = new DevIdpTestFactory("Production");

        var error = Assert.Throws<InvalidOperationException>(() => production.CreateClient());
        Assert.Contains("Development", error.Message, StringComparison.Ordinal);
    }

    private BffTestAppFactory CreateBff() => new(
        _downstream.BaseUrl,
        extraConfig: new Dictionary<string, string?> { ["Bff:Oidc:Authority"] = DevIdpTestFactory.Issuer },
        idpBackchannelHandler: _idp.CreateBackchannelHandler);

    private static IEnumerable<string?> Strings(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(e => e.GetString());
}
