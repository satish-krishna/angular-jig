using System.Text.Json;
using Json.Schema;

namespace AppApi.Contracts;

/// <summary>
/// Validates request bodies against the <c>write</c> JSON Schema of each contract. The generated records give
/// compile-time shape; this gives the rules (min, max, minLength, enum, required, no extra properties).
/// Contracts are the <c>Contracts/*.schema.json</c> files copied next to the assembly. Construction loads and parses every one,
/// so a malformed file fails there (at host startup, see <see cref="ContractServiceCollectionExtensions.AddContractValidation"/>) and not on a request.
/// </summary>
public sealed class ContractValidator
{
    private readonly IReadOnlyDictionary<string, Contract> _contracts;

    /// <param name="directory">Where the <c>*.schema.json</c> files are. A missing directory means no contracts, which is legal.</param>
    public ContractValidator(string directory)
    {
        Directory = directory;
        _contracts = Load(directory);
    }

    public string Directory { get; }

    public IReadOnlyCollection<string> Entities => _contracts.Keys.ToArray();

    /// <summary>The most JSON pointers a validation problem reports, so a body built to fail everywhere gets a small answer.</summary>
    public const int MaxErrors = 50;

    // A valid body is decided by the cheap pass/fail evaluation. Only a failing one pays for the
    // List evaluation, which keeps a result per subschema evaluated, to say where it failed.
    private static readonly EvaluationOptions FlagOptions = new()
    {
        OutputFormat = OutputFormat.Flag,
        RequireFormatValidation = true,
    };

    private static readonly EvaluationOptions Options = new()
    {
        OutputFormat = OutputFormat.List,
        RequireFormatValidation = true,
    };

    /// <returns>Messages per JSON pointer into the body ("" is the body itself). Empty when the body is valid.</returns>
    public IReadOnlyDictionary<string, string[]> Validate(string entity, JsonElement body)
    {
        if (!_contracts.TryGetValue(entity, out var contract))
        {
            throw new InvalidOperationException($"No contract for entity '{entity}'. Known: {string.Join(", ", _contracts.Keys)}.");
        }

        var errors = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string pointer, string message)
        {
            if (!errors.TryGetValue(pointer, out var list))
            {
                if (errors.Count >= MaxErrors)
                {
                    return;
                }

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

        if (errors.Count == 0 && contract.Write.Evaluate(body, FlagOptions).IsValid)
        {
            return new Dictionary<string, string[]>();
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

    private static Dictionary<string, Contract> Load(string directory)
    {
        var contracts = new Dictionary<string, Contract>(StringComparer.Ordinal);
        if (!System.IO.Directory.Exists(directory))
        {
            return contracts;
        }

        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.schema.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var entity = root.GetProperty("entity").GetString()
                    ?? throw new InvalidOperationException("'entity' is not a string.");
                var write = root.GetProperty("write");
                var required = write.TryGetProperty("required", out var r)
                    ? r.EnumerateArray().Select(x => x.GetString()!).ToArray()
                    : [];
                contracts[entity] = new Contract(JsonSchema.FromText(write.GetRawText()), required);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Contract file '{file}' is not a valid contract: {e.Message}", e);
            }
        }

        return contracts;
    }

    private static string EscapePointer(string segment) => segment.Replace("~", "~0").Replace("/", "~1");

    internal sealed record Contract(JsonSchema Write, string[] Required);
}
