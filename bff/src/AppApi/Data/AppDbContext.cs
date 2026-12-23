using AppApi.Entities;
using Microsoft.EntityFrameworkCore;

namespace AppApi.Data;

/// <summary>The application's database. It names no entity: every registered module shapes the model.</summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options, IEnumerable<IEntityModule> modules)
    : DbContext(options)
{
    private readonly IReadOnlyList<IEntityModule> _modules = modules.ToList();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        foreach (var module in _modules)
        {
            module.ConfigureModel(modelBuilder);
        }
    }
}
