using AppApi.Data;

namespace AppApi.Entities;

/// <summary>
/// Lets an entity that references another clean up when the target is deleted. Handlers are keyed by the
/// target entity, so the module that owns the target never names the entities that point at it.
/// </summary>
public sealed class DeleteHandlerRegistry
{
    private readonly Dictionary<string, List<Func<AppDbContext, string, CancellationToken, Task>>> _handlers =
        new(StringComparer.Ordinal);

    public void Register(string targetEntity, Func<AppDbContext, string, CancellationToken, Task> handler)
    {
        if (!_handlers.TryGetValue(targetEntity, out var list))
        {
            _handlers[targetEntity] = list = [];
        }

        list.Add(handler);
    }

    public async Task RunAsync(AppDbContext db, string targetEntity, string id, CancellationToken ct)
    {
        if (!_handlers.TryGetValue(targetEntity, out var list))
        {
            return;
        }

        foreach (var handler in list)
        {
            await handler(db, id, ct);
        }
    }
}
