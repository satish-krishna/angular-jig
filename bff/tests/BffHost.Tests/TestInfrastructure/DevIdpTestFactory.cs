using DevIdp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>
/// Hosts the real DevIdp (OpenIddict) in process. The BFF reaches it through
/// <see cref="CreateBackchannelHandler"/>; the browser leg is driven with <see cref="CreateBrowserClient"/>.
/// </summary>
public sealed class DevIdpTestFactory : WebApplicationFactory<DevIdpMarker>
{
    public const string Issuer = "https://devidp.test/";

    private readonly string _environment;
    private readonly IReadOnlyDictionary<string, string?> _extraConfig;

    public DevIdpTestFactory(string environment = "Development", IReadOnlyDictionary<string, string?>? extraConfig = null)
    {
        _environment = environment;
        _extraConfig = extraConfig ?? new Dictionary<string, string?>();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_environment);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DevIdp:Issuer"] = Issuer,
            ["DevIdp:Clients:0:ClientId"] = InProcessOidcHandler.ClientId,
            ["DevIdp:Clients:0:ClientSecret"] = InProcessOidcHandler.ClientSecret,
            ["DevIdp:Clients:0:RedirectUris:0"] = "https://app.test/bff/callback",
            ["DevIdp:Clients:0:PostLogoutRedirectUris:0"] = "https://app.test/signed-out",
        }.Concat(_extraConfig)));
    }

    public HttpMessageHandler CreateBackchannelHandler() => Server.CreateHandler();

    public HttpClient CreateBrowserClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Issuer),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });
}
