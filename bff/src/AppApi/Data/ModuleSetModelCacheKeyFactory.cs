using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AppApi.Data;

/// <summary>
/// EF caches one model per context type, process-wide, and the model here depends on which entity modules a host registered.
/// Without this, a second host in the same process (a test host, never the real one) gets the first host's tables.
/// </summary>
internal sealed class ModuleSetModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), designTime, (context as AppDbContext)?.ModuleSetKey ?? "");
}
