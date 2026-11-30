using System.Text.Json;
using Denon.App.Core.Setup;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The app's own JSON Schema evaluator (in place of JsonSchema.Net) for the receiver profile schema: every keyword the
/// schema uses, its messages, and a refusal for a keyword it does not know.
/// </summary>
public sealed class MiniJsonSchemaTests
{
    private static IReadOnlyList<string> Check(string schema, string json) =>
        MiniJsonSchema.Parse(schema).Validate(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_bundled_profile_schema_loads_and_the_bundled_profile_fits_it()
    {
        var schema = MiniJsonSchema.Parse(ProfileValidator.ReadSchemaText());
        var library = ReceiverProfileLibrary.Load(null);

        Assert.NotEmpty(library.Profiles);
        Assert.Empty(library.Problems);
        Assert.NotNull(schema);
    }

    [Fact]
    public void A_schema_with_a_keyword_it_does_not_know_is_refused()
    {
        var ex = Assert.Throws<NotSupportedException>(() => MiniJsonSchema.Parse("""{ "type": "string", "format": "email" }"""));
        Assert.Contains("format", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => MiniJsonSchema.Parse("""{ "$ref": "other.json#/x" }"""));
    }

    [Fact]
    public void Types_required_and_unknown_properties()
    {
        const string schema = """
            { "type": "object", "required": ["id", "count"], "additionalProperties": false,
              "properties": { "id": { "type": "string" }, "count": { "type": "integer" } } }
            """;

        Assert.Empty(Check(schema, """{ "id": "a", "count": 3 }"""));
        Assert.Contains("(root): the property 'count' is required.", Check(schema, """{ "id": "a" }"""));
        Assert.Contains("/count: expected integer, found a number.", Check(schema, """{ "id": "a", "count": 2.5 }"""));
        Assert.Empty(Check(schema, """{ "id": "a", "count": 2.0 }"""));
        Assert.Contains("/extra: the property 'extra' is not allowed.", Check(schema, """{ "id": "a", "count": 1, "extra": true }"""));
        Assert.Contains("(root): expected object, found an array.", Check(schema, "[]"));
    }

    [Fact]
    public void Strings_arrays_and_enums()
    {
        const string schema = """
            { "type": "object", "properties": {
                "id": { "type": "string", "pattern": "^[a-z]+$", "minLength": 2, "maxLength": 4 },
                "tags": { "type": "array", "minItems": 1, "maxItems": 2, "uniqueItems": true, "items": { "enum": ["a", "b", "c"] } } } }
            """;

        Assert.Empty(Check(schema, """{ "id": "abc", "tags": ["a", "b"] }"""));
        var errors = Check(schema, """{ "id": "A", "tags": [] }""");
        Assert.Contains(errors, e => e.StartsWith("/id: 'A' does not have the allowed form", StringComparison.Ordinal));
        Assert.Contains("/id: needs at least 2 characters.", errors);
        Assert.Contains("/tags: needs at least 1 item(s), has 0.", errors);
        Assert.Contains("/tags: 'a' is listed twice.", Check(schema, """{ "tags": ["a", "a"] }"""));
        Assert.Contains("/tags: allows at most 2 item(s), has 3.", Check(schema, """{ "tags": ["a", "b", "c"] }"""));
        Assert.Contains("/tags/0: 'z' is not one of 'a', 'b', 'c'.", Check(schema, """{ "tags": ["z"] }"""));
        Assert.Contains("/id: allows at most 4 characters, has 5.", Check(schema, """{ "id": "abcde" }"""));
    }

    [Fact]
    public void References_one_of_any_of_not_and_if_then_else()
    {
        const string schema = """
            { "$defs": { "token": { "type": "string", "pattern": "^[A-Z]+$" } },
              "type": "object",
              "properties": {
                "value": { "oneOf": [ { "$ref": "#/$defs/token" }, { "type": "array", "items": { "$ref": "#/$defs/token" } } ] },
                "names": { "type": "object", "propertyNames": { "enum": ["films", "music"] } } },
              "anyOf": [ { "required": ["a"] }, { "required": ["b"] } ],
              "if": { "properties": { "tier": { "const": "advice" } }, "required": ["tier"] },
              "then": { "not": { "required": ["write"] } },
              "else": { "required": ["write"] } }
            """;

        Assert.Empty(Check(schema, """{ "a": 1, "value": "ON", "write": "X" }"""));
        Assert.Empty(Check(schema, """{ "b": 1, "value": ["ON", "OFF"], "tier": "advice" }"""));
        Assert.Contains("(root): needs 'a' or 'b'.", Check(schema, """{ "write": "X" }"""));
        Assert.Contains("/value: matches none of the allowed forms.", Check(schema, """{ "a": 1, "value": "on", "write": "X" }"""));
        Assert.Contains("(root): 'write' is not allowed here.", Check(schema, """{ "a": 1, "tier": "advice", "write": "X" }"""));
        Assert.Contains("(root): the property 'write' is required.", Check(schema, """{ "a": 1, "tier": "apply" }"""));
        Assert.Contains("/names/opera: 'opera' is not an allowed name here.", Check(schema, """{ "a": 1, "write": "X", "names": { "opera": 1 } }"""));
    }
}
