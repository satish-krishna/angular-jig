extern alias AppApi;

using AppApi::AppApi.Auth;
using AppApi::AppApi.Data;
using AppApi::AppApi.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BffHost.Tests.TestInfrastructure;

public sealed class Widget
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>
/// A hand-written stand-in for what the generator emits per entity: model, endpoint, guarded seed. It lives in
/// the tests so the extension point is proven without AppApi naming any entity.
/// </summary>
public sealed class FakeWidgetModule : IEntityModule
{
    public void ConfigureModel(ModelBuilder modelBuilder) => modelBuilder.Entity<Widget>(e =>
        {
            e.ToTable("Widgets");
            e.HasKey(w => w.Id);
        });

    public void MapEndpoints(IEndpointRouteBuilder api) =>
        api.MapGet("/widgets", async (AppDbContext db, CancellationToken ct) =>
                Results.Ok(await db.Set<Widget>().OrderBy(w => w.Id).ToListAsync(ct)))
            .RequireAuthorization(AppPolicies.ReadData);

    public async Task SeedAsync(AppDbContext db, CancellationToken ct)
    {
        db.Set<Widget>().AddRange(new Widget { Id = "w1", Name = "Sprocket" }, new Widget { Id = "w2", Name = "Cog" });
        await db.SaveChangesAsync(ct);
    }

    public void RegisterDeleteHandlers(DeleteHandlerRegistry registry) =>
        registry.Register("widget-owner", (_, id, _) =>
        {
            DeletedOwners.Add(id);
            return Task.CompletedTask;
        });

    /// <summary>Ids the registered delete handler has been run for.</summary>
    public List<string> DeletedOwners { get; } = [];
}
