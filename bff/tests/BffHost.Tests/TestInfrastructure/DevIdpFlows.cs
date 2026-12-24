using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using StrictBff.AspNetCore.Sessions;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>Shared drivers for tests that put real DevIdp tokens in front of the BFF or a downstream API.</summary>
internal static class DevIdpFlows
{
    /// <summary>Drives the browser leg: BFF login, DevIdp authorize, sign-in form, back to the BFF callback.</summary>
    public static async Task<string> LoginThroughDevIdpAsync(DevIdpTestFactory idp, HttpClient bffClient, string username, string password)
    {
        using var browser = idp.CreateBrowserClient();

        using var loginRes = await bffClient.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/overview"));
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

    public static string ReturnUrlFrom(Uri loginRedirect)
    {
        var query = QueryHelpers.ParseQuery(new Uri(new Uri(DevIdpTestFactory.Issuer), loginRedirect).Query);
        return query["ReturnUrl"].ToString();
    }

    /// <summary>
    /// The access token the BFF forwards for this session, read from the downstream echo server. It relies on
    /// the echo route /api/ops/profile (listed in BffTestAppFactory.SampleRoutes), which answers with the
    /// request's Authorization header. AppApi has no such endpoint, so this only works against DownstreamEchoServer.
    /// </summary>
    public static async Task<string> ForwardedBearerAsync(HttpClient bffClient, string sessionCookie)
    {
        using var res = await bffClient.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-Http-bff_session={sessionCookie}"]));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var bearer = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorization").GetString()!;
        return bearer["Bearer ".Length..];
    }

    /// <summary>A client-credentials token for the BFF's client, straight from the IdP.</summary>
    public static async Task<string> ClientCredentialsTokenAsync(DevIdpTestFactory idp)
    {
        using var browser = idp.CreateBrowserClient();
        using var tokenRes = await browser.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = InProcessOidcHandler.ClientId,
            ["client_secret"] = InProcessOidcHandler.ClientSecret,
        }));
        Assert.True(tokenRes.StatusCode == HttpStatusCode.OK, await tokenRes.Content.ReadAsStringAsync());
        return (await tokenRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    public static HttpRequestMessage Bearer(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public static JwtSecurityToken ReadJwt(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token);
}
