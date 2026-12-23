using BffHost.Tests.TestInfrastructure;
using static BffHost.Tests.TestInfrastructure.BffRequests;
using static BffHost.Tests.TestInfrastructure.DevIdpFlows;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>
/// The tokens the BFF really sends downstream, obtained through the real login and guest flows and read off the
/// forwarded request. Tests that present them to AppApi cross the same seam production does.
/// </summary>
public sealed class BffIssuedTokens(DownstreamEchoServer downstream, DevIdpTestFactory idp)
{
    /// <summary>The token a signed-in user's call carries.</summary>
    public async Task<string> UserTokenAsync(string username)
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        return await ForwardedBearerAsync(client, await LoginThroughDevIdpAsync(idp, client, username, "dev-password"));
    }

    /// <summary>The token a guest's call carries: the BFF's client-credentials token.</summary>
    public async Task<string> AppTokenAsync()
    {
        using var bff = CreateBff();
        using var client = bff.CreateHttpsClient();
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        return await ForwardedBearerAsync(client, ExtractCookieValue(guestRes, "__Host-Http-bff_session"));
    }

    private BffTestAppFactory CreateBff() => new(
        downstream.BaseUrl,
        extraConfig: new Dictionary<string, string?> { ["Bff:Oidc:Authority"] = DevIdpTestFactory.Issuer },
        idpBackchannelHandler: idp.CreateBackchannelHandler);
}
