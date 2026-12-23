extern alias AppApi;

using AppApi::AppApi.Auth;
using AppApi::AppApi.Entities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BffHost.Tests.TestInfrastructure;

/// <summary>
/// Hosts the real AppApi in process, validating tokens against an in-process DevIdp. It also maps two
/// endpoints that exist only in tests: <c>/api/test/admin</c> (a role check) and <c>/api/test/write</c>
/// (the user-only <see cref="AppPolicies.WriteData"/> policy), so those rules stay tested without shipping.
/// <paramref name="modules"/> are extra entity modules, so the extension point is exercised without AppApi naming an entity.
/// Unless <paramref name="extraConfig"/> names a connection string, the host gets its own throwaway SQLite file: a test never
/// opens the developer's <c>App_Data/app.db</c>, which may predate the entities the build now has (EnsureCreated does not alter it).
/// </summary>
public sealed class AppApiTestFactory(
    DevIdpTestFactory idp,
    IReadOnlyDictionary<string, string?>? extraConfig = null,
    IReadOnlyList<IEntityModule>? modules = null,
    string environment = "Development")
    : WebApplicationFactory<AppApi::AppApiProgram>
{
    private readonly string _ownDatabase = Path.Combine(Path.GetTempPath(), "appapi-test-" + Guid.NewGuid().ToString("N") + ".db");

    public const string TestAdminPath = "/api/test/admin";
    public const string TestWritePath = "/api/test/write";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        if (extraConfig?.ContainsKey("ConnectionStrings:App") != true)
        {
            builder.UseSetting("ConnectionStrings:App", $"Data Source={_ownDatabase}");
        }

        if (extraConfig is not null)
        {
            // UseSetting, not ConfigureAppConfiguration: AppApi is a minimal-hosting app, whose configuration the latter misses.
            foreach (var (key, value) in extraConfig)
            {
                builder.UseSetting(key, value);
            }
        }

        builder.ConfigureTestServices(services =>
        {
            foreach (var module in modules ?? [])
            {
                services.AddSingleton(module);
            }

            // Configure, not PostConfigure: JwtBearer builds its metadata manager in its own post-configure step.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = DevIdpTestFactory.Issuer;
                options.RequireHttpsMetadata = true;
                options.BackchannelHttpHandler = idp.CreateBackchannelHandler();
            });
            services.AddAuthorizationBuilder()
                .AddPolicy("TestCommanderOnly", policy => policy
                    .RequireAuthenticatedUser()
                    // The app check is not redundant with the role: an IdP can grant roles to a service account.
                    .RequireAssertion(ctx => !Caller.IsApp(ctx.User))
                    .RequireRole("commander"));
            services.AddTransient<IStartupFilter, TestEndpointsStartupFilter>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                TryDelete(_ownDatabase + suffix);
            }
        }
    }

    /// <summary>Best effort: Defender or the indexer can hold a fresh temp file for a moment on Windows, and cleanup must never fail a passing test.</summary>
    private static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private sealed class TestEndpointsStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // Registered ahead of the app's own pipeline, so it brings its own auth middleware.
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet(TestAdminPath, () => Results.Ok(new { clearance = "omega" })).RequireAuthorization("TestCommanderOnly");
                endpoints.MapPost(TestWritePath, () => Results.Ok(new { written = true })).RequireAuthorization(AppPolicies.WriteData);
            });
            next(app);
        };
    }
}
