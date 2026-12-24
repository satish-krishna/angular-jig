using AppApi.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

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
            .UseSqlite(ResolveConnectionString(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>().ContentRootPath))
            .ReplaceService<IModelCacheKeyFactory, ModuleSetModelCacheKeyFactory>());

        services.AddSingleton<DeleteHandlerRegistry>();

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
        await EnsureEveryTableExistsAsync(db, dataSource, ct);

        if (env.IsDevelopment())
        {
            foreach (var module in scope.ServiceProvider.GetServices<IEntityModule>())
            {
                if (!await HasRowsAsync(db, module, ct))
                {
                    await module.SeedAsync(db, ct);
                }
            }
        }
    }

    /// <summary>
    /// EnsureCreated leaves a database that already has tables exactly as it is, so an entity added after the file
    /// was made has no table. Fail at startup, naming the file, instead of letting its endpoints answer 500.
    /// </summary>
    private static async Task EnsureEveryTableExistsAsync(AppDbContext db, string dataSource, CancellationToken ct)
    {
        var existing = await db.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table'")
            .ToListAsync(ct);
        var missing = db.Model.GetEntityTypes()
            .Select(t => t.GetTableName())
            .Where(name => name is not null && !existing.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"The database {dataSource} has no table for: {string.Join(", ", missing)}. It was created before those entities were added, and EnsureCreated never alters an existing database. "
                + "Delete the file and restart; Development reseeds it. A database holding data you keep needs migrations, which this template does not ship.");
        }
    }

    /// <summary>
    /// True when any entity the module itself adds already has rows. The module is replayed against a bare
    /// ModelBuilder to learn which entities are its own, so the host, not each module, owns "seed only into an empty table".
    /// </summary>
    private static async Task<bool> HasRowsAsync(AppDbContext db, IEntityModule module, CancellationToken ct)
    {
        var own = new ModelBuilder();
        module.ConfigureModel(own);
        foreach (var type in own.Model.GetEntityTypes())
        {
            var table = type.ClrType is { } clr ? db.Model.FindEntityType(clr)?.GetTableName() : null;
            if (table is null)
            {
                continue;
            }

            // The table name comes from the EF model, never from a request, and is quoted.
#pragma warning disable EF1002
            var exists = await db.Database
                .SqlQueryRaw<int>($"SELECT EXISTS(SELECT 1 FROM \"{table.Replace("\"", "\"\"")}\") AS \"Value\"")
                .SingleAsync(ct);
#pragma warning restore EF1002
            if (exists == 1)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Initializer(IServiceProvider services, IHostEnvironment env) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) => InitializeAsync(services, env, ct);

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
