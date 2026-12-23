using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>Request builders, login flow and response assertions shared by the BFF test classes.</summary>
internal static class BffRequests
{
    internal static HttpRequestMessage CreateUiPut(string path, object body, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        req.Content = JsonContent.Create(body);
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    internal static HttpRequestMessage CreateUiDelete(string path, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    internal static async Task<string> PerformLoginAsync(
        BffTestAppFactory factory,
        HttpClient client,
        string subject = "user-42",
        string sid = "idp-sid-1",
        string? sessionCookie = null)
    {
        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard", sessionCookie));
        var authorizeUri = loginRes.Headers.Location!;
        var state = QueryHelpers.ParseQuery(authorizeUri.Query)["state"].ToString();
        var tx = ExtractTxCookie(loginRes);
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri, subject: subject, sid: sid);

        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null, InProcessOidcHandler.Issuer),
            cookies: sessionCookie is null
                ? [$"{tx.Name}={tx.Value}"]
                : [$"{tx.Name}={tx.Value}", $"__Host-Http-bff_session={sessionCookie}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        return ExtractCookieValue(completeRes, "__Host-Http-bff_session");
    }

    internal static HttpRequestMessage CreateUiGet(string path, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    internal static HttpRequestMessage CreateUiPost(string path, object? body = null, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    internal static HttpRequestMessage CreateLoginNavigation(string path, string? sessionCookie = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "navigate");
        req.Headers.Add("Sec-Fetch-Dest", "document");
        if (!string.IsNullOrEmpty(sessionCookie))
        {
            req.Headers.Add("Cookie", $"__Host-Http-bff_session={sessionCookie}");
        }

        return req;
    }

    internal static (string Name, string Value) ExtractTxCookie(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var match = setCookies.First(c => c.StartsWith("__Host-Http-bff_tx_", StringComparison.Ordinal));
        var pair = match.Split(';', 2)[0];
        var eq = pair.IndexOf('=');
        return (pair[..eq], pair[(eq + 1)..]);
    }

    internal static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var prefix = $"{cookieName}=";
        var match = setCookies.First(c => c.StartsWith(prefix, StringComparison.Ordinal));
        return match[prefix.Length..].Split(';', 2)[0];
    }

    internal static void AssertAllSetCookiesStrictlyHardened(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        foreach (var raw in setCookies)
        {
            Assert.StartsWith("__Host-Http-", raw, StringComparison.Ordinal);
            var lower = raw.ToLowerInvariant();
            Assert.Contains("httponly", lower);
            Assert.Contains("secure", lower);
            Assert.Contains("samesite=strict", lower);
            Assert.Contains("path=/", lower);
            Assert.DoesNotContain("domain=", lower);
            Assert.DoesNotContain("samesite=lax", lower);
            Assert.DoesNotContain("samesite=none", lower);
        }
    }

    internal static void AssertSecurityHeaders(HttpResponseMessage response, bool isCallback, bool isApiOrBff)
    {
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("max-age=31536000", response.Headers.GetValues("Strict-Transport-Security").Single(), StringComparison.Ordinal);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(default-src|script-src|script-src-elem|script-src-attr|style-src-elem)[^;]*unsafe-inline", csp);

        if (isCallback)
        {
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);
        }

        if (isApiOrBff)
        {
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static void AssertZeroTokenLeakage(string body, HttpResponseMessage response)
    {
        Assert.DoesNotContain("user_access_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("user_refresh_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("refreshed_access_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("accessToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("idToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("codeVerifier", body, StringComparison.OrdinalIgnoreCase);

        foreach (var header in response.Headers)
        {
            var joined = string.Join(',', header.Value);
            Assert.DoesNotContain("user_access_token_", joined, StringComparison.Ordinal);
            Assert.DoesNotContain("user_refresh_token_", joined, StringComparison.Ordinal);
        }
    }
}
