using Microsoft.EntityFrameworkCore;
using AppApi.Data;

namespace AppApi.Entities;

/// <summary>
/// One entity's server side: its EF model, its endpoints, its sample rows and the cleanup it owes other
/// entities when they are deleted. The generator emits one per entity; AppApi discovers them from DI. Modules are
/// registered as singletons: keep no per-request state in one, and resolve scoped services from the parameters you are given.
/// </summary>
public interface IEntityModule
{
    void ConfigureModel(ModelBuilder modelBuilder);

    /// <param name="api">The "/api" route group.</param>
    void MapEndpoints(IEndpointRouteBuilder api);

    /// <summary>
    /// Called in Development only, never in Production, and only when none of the entities this module adds has
    /// rows yet: the host enforces that, so a module need not guard against a second start.
    /// </summary>
    Task SeedAsync(AppDbContext db, CancellationToken ct);

    void RegisterDeleteHandlers(DeleteHandlerRegistry registry) { }
}
