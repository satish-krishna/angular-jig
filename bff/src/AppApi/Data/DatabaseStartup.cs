using AppApi.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AppApi.Data;

/// <summary>Wires AppDbContext into DI and brings the database up at startup.</summary>
public static class DatabaseStartup
{
    // Not "data/": on a case-insensitive file system that is this source folder (Data/).
    public const string DefaultConnectionString = "Data Source=App_Data/app.db";

    public static IServiceCollection AddAppDatabase(this IServiceCollection services)
    {
        // Resolved when the context is first built, so configuration added after Program runs (a test host's) counts.
        services.AddDbContext<AppDbContext>((sp, options) => options
            .UseSqlite(ResolveConnectionString(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>().ContentRootPath)));

        // First in line, ahead of the web server, so no request can reach a database that is not ready. A
        // statement after Build() would race the host under WebApplicationFactory.
        services.Insert(0, ServiceDescriptor.Singleton<IHostedService, Initializer>());
        return services;
    }

    /// <summary>
    /// A relative data source is relative to the content root, not to wherever the process was started, so
    /// `dotnet run` and `dotnet AppApi.dll` from another directory use the same file.
    /// </summary>
    public static string ResolveConnectionString(IConfiguration config, string contentRoot)
    {
        var builder = new SqliteConnectionStringBuilder(config.GetConnectionString("App") ?? DefaultConnectionString);
        if (builder.DataSource.Length > 0
            && builder.DataSource != ":memory:"
            && !builder.DataSource.StartsWith("file:", StringComparison.Ordinal)
            && !Path.IsPathRooted(builder.DataSource))
        {
            builder.DataSource = Path.GetFullPath(builder.DataSource, contentRoot);
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// Creates the schema in every environment. Sample rows go in only in Development; Production starts
    /// empty. EnsureCreated does not alter an existing database: after adding an entity to a database that
    /// already exists, delete the file (or move to migrations).
    /// </summary>
    private static async Task InitializeAsync(IServiceProvider services, IHostEnvironment env, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var dataSource = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        if (Path.IsPathRooted(dataSource) && Path.GetDirectoryName(dataSource) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }

        await db.Database.EnsureCreatedAsync(ct);

        if (env.IsDevelopment())
        {
            foreach (var module in scope.ServiceProvider.GetServices<IEntityModule>())
            {
                await module.SeedAsync(db, ct);
            }
        }
    }

    private sealed class Initializer(IServiceProvider services, IHostEnvironment env) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) => InitializeAsync(services, env, ct);

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
