using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AppApi.Contracts;
using AppApi.Contracts.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace AppApi.Tests;

public class ContractGeneratorTests
{
    [Fact]
    public void Fixture_compiles_into_a_record_with_every_property_typed_from_the_schema()
    {
        var props = typeof(Widget).GetProperties().ToDictionary(p => p.Name, p => p.PropertyType);

        Assert.Equal(typeof(string), props["Id"]);
        Assert.Equal(typeof(string), props["Name"]);
        Assert.Equal(typeof(WidgetKind), props["Kind"]);
        Assert.Equal(typeof(double), props["Power"]);
        Assert.Equal(typeof(long), props["Count"]);
        Assert.Equal(typeof(bool), props["Active"]);
        Assert.Equal(typeof(string[]), props["Tags"]);
        Assert.Equal(typeof(string), props["Born"]);
        Assert.Equal(typeof(double), props["Level"]);
        Assert.Equal(11, props.Count);
    }

    [Fact]
    public void Properties_that_may_be_absent_or_null_are_nullable()
    {
        var nullability = new NullabilityInfoContext();
        string State(Type t, string name) => nullability.Create(t.GetProperty(name)!).ReadState.ToString();

        Assert.Equal("Nullable", State(typeof(Widget), "OwnerId"));
        Assert.Equal("Nullable", State(typeof(Widget), "Note"));
        Assert.Equal("NotNull", State(typeof(Widget), "Name"));
        Assert.Equal("Nullable", State(typeof(WidgetWrite), "OwnerId"));
    }

    [Fact]
    public void Write_record_has_only_the_write_schema_properties()
    {
        var names = typeof(WidgetWrite).GetProperties().Select(p => p.Name).Order().ToArray();

        Assert.Equal(["Active", "Kind", "Name", "Note", "OwnerId", "Power", "Tags"], names);
        Assert.Equal(typeof(WidgetKind), typeof(WidgetWrite).GetProperty("Kind")!.PropertyType);
    }

    [Fact]
    public void Enum_round_trips_through_system_text_json_using_the_schema_values()
    {
        var json = """{"name":"w","kind":"b-c","power":5,"active":true,"ownerId":null,"tags":["a"]}""";

        var write = JsonSerializer.Deserialize<WidgetWrite>(json, JsonSerializerOptions.Web)!;

        Assert.Equal(WidgetKind.BC, write.Kind);
        Assert.Contains("\"kind\":\"b-c\"", JsonSerializer.Serialize(write, JsonSerializerOptions.Web));
    }

    [Fact]
    public void Unmappable_keyword_reports_AJC001_naming_the_file_and_property()
    {
        var diagnostics = Run(("bad.schema.json", Contract("""{ "type": "object", "properties": { "shape": { "allOf": [ { "type": "string" } ] } }, "required": ["shape"] }""")));

        var d = diagnostics.First(x => x.Id == "AJC001");
        Assert.All(diagnostics, x => Assert.Equal("AJC001", x.Id));
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        var message = d.GetMessage();
        Assert.Contains("bad.schema.json", message);
        Assert.Contains("shape", message);
        Assert.Contains("allOf", message);
    }

    [Fact]
    public void Meta_and_annotation_keywords_are_ignored()
    {
        var diagnostics = Run(("ok.schema.json", Contract("""{ "$schema": "x", "title": "t", "type": "object", "properties": { "a": { "type": "string", "label": "A", "options": [{ "value": "1" }], "default": "z", "description": "d" } }, "required": ["a"], "additionalProperties": false }""")));

        Assert.DoesNotContain(diagnostics, x => x.Severity == DiagnosticSeverity.Error);
    }

    private static string Contract(string schema) => $$"""{ "entity": "Thing", "plural": "things", "schema": {{schema}}, "write": {{schema}} }""";

    private static ImmutableArray<Diagnostic> Run(params (string Path, string Text)[] files)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("t", [], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new ContractGenerator())
            .AddAdditionalTexts([.. files.Select(f => (AdditionalText)new InMemoryText(f.Path, f.Text))]);

        driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult().Diagnostics;
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text, Encoding.UTF8);
    }
}
