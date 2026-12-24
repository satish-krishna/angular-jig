using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Tests.TestInfrastructure;
using Microsoft.AspNetCore.WebUtilities;
using StrictBff.AspNetCore.Sessions;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;

namespace BffHost.Tests;

// A browser removes "." and ".." path segments before it resolves a URL, so a value that passes a
// leading-characters check can still resolve to a path that starts with "//", which the trampoline's
// location.replace reads as a scheme-relative URL to another host.
[Trait("Category", "SecurityInvariant")]
public sealed class ReturnUrlTests : IAsyncLifetime
{
    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync() => _downstream = await DownstreamEchoServer.StartAsync();

    public async Task DisposeAsync() => await _downstream.DisposeAsync();

    // Through the seam: the value the login stores is what callback/complete hands the trampoline.
    [Theory]
    [InlineData("/.//evil.example/session-expired", "/")]
    [InlineData("/a/%2E%2E//evil.example", "/")]
    [InlineData("/settings?filter=active", "/settings?filter=active")]
    public async Task Login_HandsTheTrampolineOnlyALocalReturnUrl(string returnUrl, string expectedRedirect)
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        using var loginRes = await client.SendAsync(CreateLoginNavigation($"/bff/login?returnUrl={Uri.EscapeDataString(returnUrl)}"));
        Assert.Equal(HttpStatusCode.Redirect, loginRes.StatusCode);
        var authorizeUri = loginRes.Headers.Location!;
        var state = QueryHelpers.ParseQuery(authorizeUri.Query)["state"].ToString();
        var tx = ExtractTxCookie(loginRes);
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri);

        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx.Name}={tx.Value}"]));

        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        var body = await completeRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedRedirect, body.GetProperty("redirectTo").GetString());
    }

    [Theory]
    [InlineData("/.//evil.example")]
    [InlineData("/./")]
    [InlineData("/%2e//evil.example")]
    [InlineData("/%2E//evil.example")]
    [InlineData("/..//evil.example")]
    [InlineData("/%2e%2e//evil.example")]
    [InlineData("/.%2e//evil.example")]
    [InlineData("/a/..//evil.example")]
    [InlineData("/a/%2E%2E//evil.example")]
    [InlineData("/a/.")]
    public void NormalizeLocalReturnUrl_RejectsDotSegments(string returnUrl)
    {
        Assert.Equal("/", SessionLifecycleService.NormalizeLocalReturnUrl(returnUrl));
    }

    [Theory]
    [InlineData("/settings?filter=active")]
    [InlineData("/files/report.v2")]
    [InlineData("/.well-known/thing")]
    [InlineData("/a/...")]
    [InlineData("/search?q=../x")]
    [InlineData("/page#./section")]
    public void NormalizeLocalReturnUrl_KeepsPathsWithoutDotSegments(string returnUrl)
    {
        Assert.Equal(returnUrl, SessionLifecycleService.NormalizeLocalReturnUrl(returnUrl));
    }
}
