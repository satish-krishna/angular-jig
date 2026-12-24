using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BffHost.Tests.TestInfrastructure;

public sealed class DownstreamEchoServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public string BaseUrl { get; }

    private DownstreamEchoServer(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public static async Task<DownstreamEchoServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));

        var app = builder.Build();
        app.Map("{**catch-all}", (HttpContext ctx) =>
        {
            // Deliberately attempt to plant a Set-Cookie header so tests verify YARP strips it!
            ctx.Response.Headers.Append("Set-Cookie", "__Host-Http-bff_session=planted_by_downstream; Path=/; Secure; HttpOnly; SameSite=Strict");

            var headers = ctx.Request.Headers.ToDictionary(
                h => h.Key,
                h => h.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);

            return Results.Ok(new
            {
                method = ctx.Request.Method,
                path = ctx.Request.Path.ToString(),
                authorization = ctx.Request.Headers.Authorization.ToString(),
                hasCookie = ctx.Request.Headers.ContainsKey("Cookie"),
                sessionKind = ctx.Request.Headers["X-Bff-Session-Kind"].ToString(),
                hasGuestIdHeader = ctx.Request.Headers.ContainsKey("X-Bff-Guest-Id"),
                hasForwardedHeader = ctx.Request.Headers.ContainsKey("Forwarded") || ctx.Request.Headers.ContainsKey("X-Forwarded-For"),
                spoofedHeaderPresent = ctx.Request.Headers.ContainsKey("X-Guest-Spoofed"),
                headers,
            });
        });

        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        return new DownstreamEchoServer(app, addresses.Addresses.First());
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
