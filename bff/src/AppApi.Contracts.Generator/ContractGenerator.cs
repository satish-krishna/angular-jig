using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace AppApi.Contracts.Generator;

/// <summary>
/// Turns every <c>*.schema.json</c> AdditionalFile into C# records. The files are written by the Angular
/// side (<c>npm run contracts</c>) from the zod schemas, so the C# shape can never drift from the form.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ContractGenerator : IIncrementalGenerator
{
    internal static readonly DiagnosticDescriptor Unmappable = new(
        id: "AJC001",
        title: "Contract cannot be mapped to C#",
        messageFormat: "{0}",
        category: "AppApi.Contracts",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor Malformed = new(
        id: "AJC002",
        title: "Contract file is not a valid contract",
        messageFormat: "{0}",
        category: "AppApi.Contracts",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider
            .Where(static f => f.Path.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase))
            .Select(static (f, ct) => (f.Path, Text: f.GetText(ct)?.ToString() ?? string.Empty));

        context.RegisterSourceOutput(files, static (spc, file) =>
        {
            var result = JsonSchemaToCSharp.Generate(file.Path, file.Text);
            foreach (var diagnostic in result.Diagnostics)
            {
                spc.ReportDiagnostic(diagnostic);
            }

            if (result.Source is not null)
            {
                spc.AddSource(Path.GetFileNameWithoutExtension(file.Path) + ".g.cs", SourceText.From(result.Source, Encoding.UTF8));
            }
        });
    }
}
