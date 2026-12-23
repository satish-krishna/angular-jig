extern alias SampleApi;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>
/// Hosts the real SampleDownstreamApi in process, validating tokens against an in-process DevIdp.
/// </summary>
public sealed class SampleApiTestFactory(DevIdpTestFactory idp) : WebApplicationFactory<SampleApi::SampleDownstreamApiProgram>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
            // Configure, not PostConfigure: JwtBearer builds its metadata manager in its own post-configure step.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = DevIdpTestFactory.Issuer;
                options.RequireHttpsMetadata = true;
                options.BackchannelHttpHandler = idp.CreateBackchannelHandler();
            }));
    }
}
