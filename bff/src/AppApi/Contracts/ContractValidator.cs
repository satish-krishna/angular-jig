using System.Text.Json;
using Json.Schema;

namespace AppApi.Contracts;

/// <summary>
/// Validates request bodies against the <c>write</c> JSON Schema of each contract. The generated records give
/// compile-time shape; this gives the rules (min, max, minLength, enum, required, no extra properties).
/// Contracts are the <c>Contracts/*.schema.json</c> files copied next to the assembly, loaded once on first use.
/// </summary>
public static class ContractValidator
{
    private static readonly Lazy<IReadOnlyDictionary<string, Contract>> Contracts = new(
        () => Load(Path.Combine(AppContext.BaseDirectory, "Contracts")));

    private static readonly EvaluationOptions Options = new()
    {
        OutputFormat = OutputFormat.List,
        RequireFormatValidation = true,
    };

    /// <returns>Messages per JSON pointer into the body ("" is the body itself). Empty when the body is valid.</returns>
    public static IReadOnlyDictionary<string, string[]> Validate(string entity, JsonElement body)
    {
        if (!Contracts.Value.TryGetValue(entity, out var contract))
        {
            throw new InvalidOperationException($"No contract for entity '{entity}'. Known: {string.Join(", ", Contracts.Value.Keys)}.");
        }

        var errors = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string pointer, string message)
        {
            if (!errors.TryGetValue(pointer, out var list))
            {
                errors[pointer] = list = [];
            }

            if (!list.Contains(message))
            {
                list.Add(message);
            }
        }

        // The validator reports a missing property on the object that lacks it. Clients show it on the field.
        if (body.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in contract.Required.Where(r => !body.TryGetProperty(r, out _)))
            {
                Add("/" + EscapePointer(name), "Required.");
            }
        }

        var results = contract.Write.Evaluate(body, Options);
        if (!results.IsValid)
        {
            foreach (var detail in (results.Details ?? []).Append(results).Where(d => !d.IsValid && d.Errors is not null))
            {
                foreach (var (keyword, message) in detail.Errors!)
                {
                    // Required is reported per field above; the others only summarize failures already listed at the child's own pointer.
                    if (keyword is "required" or "properties" or "additionalProperties" or "items")
                    {
                        continue;
                    }

                    Add(detail.InstanceLocation.ToString(), message);
                }
            }
        }

        return errors.ToDictionary(e => e.Key, e => e.Value.ToArray());
    }

    /// <summary>Loads every <c>*.schema.json</c> in the directory. Exposed so a host can point at another directory.</summary>
    internal static IReadOnlyDictionary<string, Contract> Load(string directory)
    {
        var contracts = new Dictionary<string, Contract>(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
        {
            return contracts;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.schema.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            var entity = root.GetProperty("entity").GetString()
                ?? throw new InvalidOperationException($"{file}: 'entity' is not a string.");
            var write = root.GetProperty("write");
            var required = write.TryGetProperty("required", out var r)
                ? r.EnumerateArray().Select(x => x.GetString()!).ToArray()
                : [];
            contracts[entity] = new Contract(JsonSchema.FromText(write.GetRawText()), required);
        }

        return contracts;
    }

    private static string EscapePointer(string segment) => segment.Replace("~", "~0").Replace("/", "~1");

    internal sealed record Contract(JsonSchema Write, string[] Required);
}
