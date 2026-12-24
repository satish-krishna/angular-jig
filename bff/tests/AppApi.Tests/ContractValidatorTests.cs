using System.Text.Json;
using AppApi.Contracts;

namespace AppApi.Tests;

public class ContractValidatorTests
{
    private const string Valid = """{"name":"w","kind":"gear","power":50,"active":true,"ownerId":null,"tags":["a"]}""";

    private static readonly ContractValidator Validator = new(Path.Combine(AppContext.BaseDirectory, "Contracts"));

    private static IReadOnlyDictionary<string, string[]> Validate(string json, string entity = "Widget") =>
        Validator.Validate(entity, JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Valid_body_has_no_errors() => Assert.Empty(Validate(Valid));

    [Fact]
    public void Value_above_maximum_is_an_error_at_that_property()
    {
        var errors = Validate(Valid.Replace("\"power\":50", "\"power\":101"));

        var error = Assert.Single(errors);
        Assert.Equal("/power", error.Key);
        Assert.NotEmpty(error.Value);
    }

    [Fact]
    public void Missing_required_property_is_an_error_at_that_property()
    {
        var errors = Validate("""{"kind":"gear","power":1,"active":true,"ownerId":null,"tags":[]}""");

        var error = Assert.Single(errors);
        Assert.Equal("/name", error.Key);
    }

    [Fact]
    public void Unknown_extra_property_is_an_error()
    {
        var errors = Validate(Valid.Replace("}", ",\"admin\":true}"));

        Assert.Single(errors);
        Assert.Contains("/admin", errors.Keys);
    }

    [Fact]
    public void Value_outside_the_enum_is_an_error_at_that_property()
    {
        var errors = Validate(Valid.Replace("gear", "nope"));

        Assert.Equal(["/kind"], errors.Keys);
    }

    [Fact]
    public void Empty_required_string_violates_min_length()
    {
        Assert.Equal(["/name"], Validate(Valid.Replace("\"w\"", "\"\"")).Keys);
    }

    [Fact]
    public void Body_that_is_not_an_object_is_an_error_on_the_root()
    {
        Assert.Contains("", Validate("[]").Keys);
    }

    [Fact]
    public void Unknown_entity_throws()
    {
        Assert.Throws<InvalidOperationException>(() => Validate("{}", "Nope"));
    }
}
