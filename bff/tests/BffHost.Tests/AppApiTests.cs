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
    private BffIssuedTokens _tokens = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
        _idp = new DevIdpTestFactory();
        _tokens = new BffIssuedTokens(_downstream, _idp);
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
        await _idp.DisposeAsync();
    }

    [Fact]
    public async Task Me_ForAUser_ReturnsUserActorWithSubjectAndRoles()
    {
        var userToken = await _tokens.UserTokenAsync("commander");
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
        var appToken = await _tokens.AppTokenAsync();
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
        var appToken = await _tokens.AppTokenAsync();
        var commander = await _tokens.UserTokenAsync("commander");
        var operatorToken = await _tokens.UserTokenAsync("operator");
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
        var userToken = await _tokens.UserTokenAsync("commander");
        using var api = new AppApiTestFactory(_idp);
        using var client = api.CreateClient();

        using var res = await client.SendAsync(Bearer(HttpMethod.Get, path, userToken));

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
