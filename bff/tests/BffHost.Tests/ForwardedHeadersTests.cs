using System.Net;
using BffHost.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BffHost.Tests;

// The per-client login cap and the rate limiters key on Connection.RemoteIpAddress. X-Forwarded-For
// may rewrite that address only when the request comes from a proxy the deployment names; otherwise
// any client could pick a fresh address per request and never meet a per-client limit.
[Trait("Category", "SecurityInvariant")]
public sealed class ForwardedHeadersTests : IAsyncLifetime
{
    private const string ClientIp = "203.0.113.9";
    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync() => _downstream = await DownstreamEchoServer.StartAsync();

    public async Task DisposeAsync() => await _downstream.DisposeAsync();

    [Fact]
    public async Task WithNoKnownProxy_XForwardedForIsIgnored_SoThePerClientLoginCapStillApplies()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>
        {
            ["Bff:MaxPendingAuthTransactionsPerIp"] = "2",
        });

        var statuses = new List<int>();
        for (var i = 1; i <= 3; i++)
        {
            statuses.Add(await StartLoginAsync(factory, forwardedFor: $"198.51.100.{i}"));
        }

        Assert.Equal([StatusCodes.Status302Found, StatusCodes.Status302Found, StatusCodes.Status429TooManyRequests], statuses);
    }

    [Fact]
    public async Task WithAKnownProxy_XForwardedForFromThatProxyIsApplied()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>
        {
            ["Bff:MaxPendingAuthTransactionsPerIp"] = "2",
            ["Bff:KnownProxies:0"] = ClientIp,
        });

        var statuses = new List<int>();
        for (var i = 1; i <= 3; i++)
        {
            statuses.Add(await StartLoginAsync(factory, forwardedFor: $"198.51.100.{i}"));
        }

        Assert.All(statuses, status => Assert.Equal(StatusCodes.Status302Found, status));
    }

    [Fact]
    public async Task WithAKnownNetwork_XForwardedForFromAnAddressInsideItIsApplied()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>
        {
            ["Bff:MaxPendingAuthTransactionsPerIp"] = "2",
            ["Bff:KnownNetworks:0"] = "203.0.113.0/24",
        });

        var statuses = new List<int>();
        for (var i = 1; i <= 3; i++)
        {
            statuses.Add(await StartLoginAsync(factory, forwardedFor: $"198.51.100.{i}"));
        }

        Assert.All(statuses, status => Assert.Equal(StatusCodes.Status302Found, status));
    }

    [Theory]
    [InlineData("Bff:KnownNetworks:0", "203.0.113.0")]
    [InlineData("Bff:KnownNetworks:0", "not-a-network/24")]
    [InlineData("Bff:ForwardLimit", "0")]
    public void AnInvalidForwardingSetting_FailsStartup(string key, string value)
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>
        {
            [key] = value,
        });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateHttpsClient());
        Assert.Contains(key.Split(':')[0] + ":" + key.Split(':')[1], Flatten(error), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnparseableKnownProxy_FailsStartup()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, extraConfig: new Dictionary<string, string?>
        {
            ["Bff:KnownProxies:0"] = "not-an-ip",
        });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateHttpsClient());
        Assert.Contains("Bff:KnownProxies", Flatten(error), StringComparison.Ordinal);
    }

    private static async Task<int> StartLoginAsync(BffTestAppFactory factory, string forwardedFor)
    {
        var ctx = await factory.Server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Scheme = "https";
            c.Request.Host = new HostString("app.test");
            c.Request.Path = "/bff/login";
            c.Request.Headers["Sec-Fetch-Site"] = "same-origin";
            c.Request.Headers["Sec-Fetch-Mode"] = "navigate";
            c.Request.Headers["Sec-Fetch-Dest"] = "document";
            c.Request.Headers["X-Forwarded-For"] = forwardedFor;
            c.Connection.RemoteIpAddress = IPAddress.Parse(ClientIp);
        });
        return ctx.Response.StatusCode;
    }

    private static string Flatten(Exception error)
    {
        var messages = new List<string>();
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        return string.Join(" | ", messages);
    }
}
