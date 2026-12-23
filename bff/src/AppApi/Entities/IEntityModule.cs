using Microsoft.EntityFrameworkCore;
using AppApi.Data;

namespace AppApi.Entities;

/// <summary>
/// One entity's server side: its EF model, its endpoints, its sample rows and the cleanup it owes other
/// entities when they are deleted. The generator emits one per entity; AppApi discovers them from DI.
/// </summary>
public interface IEntityModule
{
    void ConfigureModel(ModelBuilder modelBuilder);

    /// <param name="api">The "/api" route group.</param>
    void MapEndpoints(IEndpointRouteBuilder api);

    /// <summary>
    /// Called in Development only, never in Production. The module must leave a table that already has rows
    /// alone: a second start must not duplicate the sample data.
    /// </summary>
    Task SeedAsync(AppDbContext db, CancellationToken ct);

    void RegisterDeleteHandlers(DeleteHandlerRegistry registry) { }
}
