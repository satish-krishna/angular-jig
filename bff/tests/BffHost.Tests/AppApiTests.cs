using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;
using static BffHost.Tests.TestInfrastructure.DevIdpFlows;

namespace BffHost.Tests;

/// <summary>The real AppApi, presented real DevIdp tokens: a signed-in user's and the BFF's own application token.</summary>
[Trait("Category", "DevIdp")]
public sealed class AppApiTests : IAsyncLifetime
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
    public async Task Me_ForAUser_ReturnsUserActorWithSubjectAndRoles()
    {
        var userToken = await UserTokenAsync("commander");
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.SendAsync(Bearer(HttpMethod.Get, "/api/me", userToken));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("user", body.GetProperty("actorType").GetString());
        Assert.Equal("dev-user-commander", body.GetProperty("subject").GetString());
        Assert.Contains("commander", body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task Me_ForTheAppToken_ReturnsApplicationActorWithoutSubject()
    {
        var appToken = await AppTokenAsync();
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.SendAsync(Bearer(HttpMethod.Get, "/api/me", appToken));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("application", body.GetProperty("actorType").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("subject").ValueKind);
    }

    [Fact]
    public async Task Me_WithoutAToken_Is401()
    {
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task TestOnlyEndpoints_ApplyTheirPolicies_ToUserAndAppTokens()
    {
        var appToken = await AppTokenAsync();
        var commander = await UserTokenAsync("commander");
        var operatorToken = await UserTokenAsync("operator");
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using (var res = await client.SendAsync(Bearer(HttpMethod.Get, AppApiTestFactory.TestAdminPath, appToken)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        using (var res = await client.SendAsync(Bearer(HttpMethod.Get, AppApiTestFactory.TestAdminPath, operatorToken)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        using (var res = await client.SendAsync(Bearer(HttpMethod.Get, AppApiTestFactory.TestAdminPath, commander)))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using (var res = await client.SendAsync(Bearer(HttpMethod.Post, AppApiTestFactory.TestWritePath, appToken)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        using (var res = await client.SendAsync(Bearer(HttpMethod.Post, AppApiTestFactory.TestWritePath, operatorToken)))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
    }

    [Fact]
    public async Task WriteData_RefusesTheAppToken_EvenWithTheCommanderRole()
    {
        // IdPs can assign roles to a service account; the user-only check must not lean on the role.
        using var idp = new DevIdpTestFactory(extraConfig: new Dictionary<string, string?>
        {
            ["DevIdp:Clients:0:ServiceAccountRoles:0"] = "commander",
        });
        var appToken = await ClientCredentialsTokenAsync(idp);
        Assert.Contains(ReadJwt(appToken).Claims, c => c.Type == "roles" && c.Value == "commander");

        using var api = new AppApiTestFactory(idp);
        using var client = api.CreateClient();

        using var write = await client.SendAsync(Bearer(HttpMethod.Post, AppApiTestFactory.TestWritePath, appToken));
        using var admin = await client.SendAsync(Bearer(HttpMethod.Get, AppApiTestFactory.TestAdminPath, appToken));

        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    [Fact]
    public async Task PublicPing_NeedsNoToken()
    {
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.GetAsync("/api/public/ping");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Theory]
    [InlineData("/api/ops/assets")]
    [InlineData("/api/ops/profile")]
    [InlineData("/api/admin/secrets")]
    public async Task RemovedSampleEndpoints_AreGone(string path)
    {
        var userToken = await UserTokenAsync("commander");
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.SendAsync(Bearer(HttpMethod.Get, path, userToken));

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    /// <summary>The token a signed-in user's call carries: obtained through the real BFF login, read off the forwarded request.</summary>
    private async Task<string> UserTokenAsync(string username)
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        return await ForwardedBearerAsync(client, await LoginThroughDevIdpAsync(_idp, client, username, "hero123"));
    }

    /// <summary>The token a guest's call carries: the BFF's client-credentials token.</summary>
    private async Task<string> AppTokenAsync()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        return await ForwardedBearerAsync(client, ExtractCookieValue(guestRes, "__Host-Http-bff_session"));
    }

    private BffTestAppFactory CreateBff() => new(
        _downstream.BaseUrl,
        extraConfig: new Dictionary<string, string?> { ["Bff:Oidc:Authority"] = DevIdpTestFactory.Issuer },
        idpBackchannelHandler: _idp.CreateBackchannelHandler);
}
