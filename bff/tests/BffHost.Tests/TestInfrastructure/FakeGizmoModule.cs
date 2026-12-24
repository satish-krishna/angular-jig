extern alias AppApi;

using AppApi::AppApi.Data;
using AppApi::AppApi.Entities;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BffHost.Tests.TestInfrastructure;

public sealed class Gizmo
{
    public string Id { get; set; } = "";
}

/// <summary>A second table, for the entity that is added to a database that already exists.</summary>
public sealed class FakeGizmoModule : IEntityModule
{
    public void ConfigureModel(ModelBuilder modelBuilder) => modelBuilder.Entity<Gizmo>(e =>
        {
            e.ToTable("Gizmos");
            e.HasKey(g => g.Id);
        });

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
    }

    public Task SeedAsync(AppDbContext db, CancellationToken ct) => Task.CompletedTask;

    public void RegisterDeleteHandlers(DeleteHandlerRegistry registry)
    {
    }
}
