extern alias AppApi;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AppApi::AppApi.Entities;
using BffHost.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BffHost.Tests.TestInfrastructure.BffRequests;
using static BffHost.Tests.TestInfrastructure.DevIdpFlows;

namespace BffHost.Tests;

/// <summary>AppApi's SQLite storage and the entity-module extension point, driven by a test-only module.</summary>
[Trait("Category", "DevIdp")]
public sealed class AppApiStorageTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "appapi-storage-" + Guid.NewGuid().ToString("N"));
    private DownstreamEchoServer _downstream = null!;
    private DevIdpTestFactory _idp = null!;
    private BffIssuedTokens _tokens = null!;

    private string DbPath => Path.Combine(_dir, "app.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _downstream = await DownstreamEchoServer.StartAsync();
        _idp = new DevIdpTestFactory();
        _tokens = new BffIssuedTokens(_downstream, _idp);
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
        await _idp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private AppApiTestFactory Api(string environment) => new(
        _idp,
        new Dictionary<string, string?> { ["ConnectionStrings:App"] = $"Data Source={DbPath}" },
        [new FakeWidgetModule()],
        environment);

    private long Count(string table)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void Startup_CreatesTheSchema_InProduction()
    {
        using var api = Api("Production");
        using var client = api.CreateClient();

        Assert.Equal(0, Count("Widgets"));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Startup_FailsNamingTheFileAndTheTables_WhenAnEntityWasAddedToAnExistingDatabase(string environment)
    {
        // A database from before the Gadget entity existed: it has tables, so EnsureCreated leaves it alone.
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE \"Widgets\" (\"Id\" TEXT NOT NULL PRIMARY KEY, \"Name\" TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }

        using var grown = new AppApiTestFactory(
            _idp,
            new Dictionary<string, string?> { ["ConnectionStrings:App"] = $"Data Source={DbPath}" },
            [new FakeWidgetModule(), new FakeGadgetModule()],
            environment);

        var error = Assert.ThrowsAny<Exception>(() => grown.CreateClient());

        var text = error.ToString();
        Assert.Contains("Gadgets", text);
        Assert.DoesNotContain("\"Widgets\"", text);
        Assert.Contains(DbPath, text);
        Assert.Contains("delete", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Seed_RunsInDevelopmentOnly_AndOnlyIntoAnEmptyTable()
    {
        using (var dev = Api("Development"))
        {
            using var client = dev.CreateClient();
            Assert.Equal(2, Count("Widgets"));
        }

        using (var devAgain = Api("Development"))
        {
            using var client = devAgain.CreateClient();
            Assert.Equal(2, Count("Widgets"));
        }

        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        File.Delete(DbPath + "-wal");
        File.Delete(DbPath + "-shm");
        using var prod = Api("Production");
        using var prodClient = prod.CreateClient();
        Assert.Equal(0, Count("Widgets"));
    }

    [Fact]
    public void TheModelFollowsTheRegisteredModules_EvenAfterAHostWithoutThemBuiltItsOwn()
    {
        // EF caches a model per context type; a host with no modules must not decide the schema of the next one.
        using (var bare = new AppApiTestFactory(_idp, new Dictionary<string, string?> { ["ConnectionStrings:App"] = $"Data Source={Path.Combine(_dir, "bare.db")}" }, [], "Production"))
        {
            using var bareClient = bare.CreateClient();
        }

        using var api = Api("Production");
        using var client = api.CreateClient();

        Assert.Equal(0, Count("Widgets"));
    }

    [Fact]
    public async Task ModuleEndpoints_AreMappedUnderApi()
    {
        var token = await _tokens.UserTokenAsync("commander");
        using var api = Api("Development");
        using var client = api.CreateClient();

        using var res = await client.SendAsync(Bearer(HttpMethod.Get, "/api/widgets", token));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["Sprocket", "Cog"], body.EnumerateArray().Select(w => w.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task DeleteHandlers_RegisteredByAModule_AreReachableFromTheContainer()
    {
        var module = new FakeWidgetModule();
        using var api = new AppApiTestFactory(
            _idp,
            new Dictionary<string, string?> { ["ConnectionStrings:App"] = $"Data Source={DbPath}" },
            [module],
            "Production");
        using var client = api.CreateClient();

        var registry = api.Services.GetRequiredService<DeleteHandlerRegistry>();
        await registry.RunAsync(null!, "widget-owner", "o1", CancellationToken.None);

        Assert.Equal(["o1"], module.DeletedOwners);
    }

    [Fact]
    public async Task DeleteHandlerRegistry_RunsTheHandlerRegisteredForATarget()
    {
        var registry = new DeleteHandlerRegistry();
        var ran = new List<string>();
        registry.Register("widget", (_, id, _) =>
        {
            ran.Add(id);
            return Task.CompletedTask;
        });

        await registry.RunAsync(null!, "widget", "w1", CancellationToken.None);
        await registry.RunAsync(null!, "gadget", "g1", CancellationToken.None);

        Assert.Equal(["w1"], ran);
    }
}
