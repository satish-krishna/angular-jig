using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using AppApi.Contracts;

namespace AppApi.Tests;

public sealed class ContractStartupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("contracts").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private WebApplication Host(string? directory, Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddContractValidation(directory);
        var app = builder.Build();
        map?.Invoke(app);
        return app;
    }

    [Fact]
    public async Task Malformed_contract_file_stops_the_host_naming_the_file()
    {
        File.WriteAllText(Path.Combine(_dir, "broken.schema.json"), "{ not json");
        await using var app = Host(_dir);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => app.StartAsync());

        Assert.Contains("broken.schema.json", e.Message);
    }

    [Theory]
    [InlineData("""{ "entity": "Odd", "write": { "type": 42 } }""")]
    [InlineData("""{ "entity": "Odd" }""")]
    [InlineData("""{ "plural": "odds", "write": {} }""")]
    [InlineData("""[]""")]
    public async Task Well_formed_json_that_is_not_a_contract_stops_the_host_naming_the_file(string json)
    {
        File.WriteAllText(Path.Combine(_dir, "odd.schema.json"), json);
        await using var app = Host(_dir);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => app.StartAsync());

        Assert.Contains("odd.schema.json", e.Message);
    }

    [Fact]
    public async Task Route_validating_an_entity_with_no_contract_stops_the_host_naming_entity_and_route()
    {
        await using var app = Host(_dir, a => a.MapPost("/ghosts", () => Results.Ok()).ValidateBody("Ghost"));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => app.StartAsync());

        Assert.Contains("Ghost", e.Message);
        Assert.Contains("/ghosts", e.Message);
    }

    [Fact]
    public async Task No_contracts_and_no_validated_routes_starts()
    {
        await using var app = Host(_dir, a => a.MapGet("/ping", () => Results.Ok()));

        await app.StartAsync();
    }

    [Fact]
    public async Task Missing_contracts_directory_is_the_same_as_no_contracts()
    {
        await using var app = Host(Path.Combine(_dir, "absent"));

        await app.StartAsync();
    }
}
