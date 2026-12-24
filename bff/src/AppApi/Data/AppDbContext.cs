using AppApi.Entities;
using Microsoft.EntityFrameworkCore;

namespace AppApi.Data;

/// <summary>The application's database. It names no entity: every registered module shapes the model.</summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options, IEnumerable<IEntityModule> modules)
    : DbContext(options)
{
    private readonly IReadOnlyList<IEntityModule> _modules = modules.ToList();

    /// <summary>Which modules shape this context's model; the model cache is keyed on it.</summary>
    internal string ModuleSetKey => string.Join("|", _modules.Select(m => m.GetType().FullName).Order(StringComparer.Ordinal));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        foreach (var module in _modules)
        {
            module.ConfigureModel(modelBuilder);
        }
    }
}
