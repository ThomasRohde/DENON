using System.Text.Json;
using System.Text.RegularExpressions;

namespace Denon.App.Core.Setup;

/// <summary>
/// A JSON Schema (2020-12) evaluator for the keywords the receiver profile schema uses, so the app needs no schema
/// library. A schema with any other keyword is refused when it loads, so a later schema change cannot quietly go
/// unchecked. Errors read "path: message" with the JSON Pointer of the value ("(root)" for the whole document).
/// </summary>
public sealed class MiniJsonSchema
{
    /// <summary>The keywords evaluated, and the annotations that are read past.</summary>
    internal static readonly IReadOnlySet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
    {
        "type", "enum", "const", "properties", "required", "additionalProperties", "propertyNames",
        "items", "minItems", "maxItems", "uniqueItems", "minLength", "maxLength", "pattern",
        "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "$ref",
        "$schema", "$id", "$defs", "title", "description",
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private readonly JsonElement _root;
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);

    private MiniJsonSchema(JsonElement root) => _root = root;

    /// <summary>Reads a schema; throws <see cref="NotSupportedException"/> for a keyword this evaluator does not know.</summary>
    public static MiniJsonSchema Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement.Clone();
        var schema = new MiniJsonSchema(root);
        schema.CheckKeywords(root, "#");
        return schema;
    }

    /// <summary>"path: message" lines, at most 20; empty when the instance fits.</summary>
    public IReadOnlyList<string> Validate(JsonElement instance)
    {
        var errors = new List<string>();
        Evaluate(_root, instance, string.Empty, errors);
        return errors.Distinct().Take(20).ToList();
    }

    private void CheckKeywords(JsonElement schema, string where)
    {
        if (schema.ValueKind == JsonValueKind.True || schema.ValueKind == JsonValueKind.False)
        {
            return;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new NotSupportedException($"{where}: a schema must be an object or a boolean.");
        }

        foreach (var property in schema.EnumerateObject())
        {
            if (!Keywords.Contains(property.Name))
            {
                throw new NotSupportedException($"{where}: the keyword '{property.Name}' is not supported by this evaluator.");
            }

            switch (property.Name)
            {
                case "properties" or "$defs":
                    foreach (var child in property.Value.EnumerateObject())
                    {
                        CheckKeywords(child.Value, $"{where}/{property.Name}/{child.Name}");
                    }

                    break;
                case "allOf" or "anyOf" or "oneOf":
                    var index = 0;
                    foreach (var child in property.Value.EnumerateArray())
                    {
                        CheckKeywords(child, $"{where}/{property.Name}/{index++}");
                    }

                    break;
                case "additionalProperties" or "propertyNames" or "items" or "not" or "if" or "then" or "else":
                    CheckKeywords(property.Value, $"{where}/{property.Name}");
                    break;
                case "$ref":
                    _ = Resolve(property.Value.GetString());
                    break;
                case "pattern":
                    _ = Pattern(property.Value.GetString()!);
                    break;
            }
        }
    }

    private JsonElement Resolve(string? reference)
    {
        const string Prefix = "#/$defs/";
        if (reference is null || !reference.StartsWith(Prefix, StringComparison.Ordinal) ||
            !_root.TryGetProperty("$defs", out var defs) || !defs.TryGetProperty(reference[Prefix.Length..], out var target))
        {
            throw new NotSupportedException($"Only local references to $defs are supported ('{reference}').");
        }

        return target;
    }

    private Regex Pattern(string pattern)
    {
        lock (_patterns)
        {
            if (!_patterns.TryGetValue(pattern, out var regex))
            {
                regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
                _patterns[pattern] = regex;
            }

            return regex;
        }
    }

    /// <summary>True when <paramref name="instance"/> fits; adds messages to <paramref name="errors"/> when it is given.</summary>
    private bool Evaluate(JsonElement schema, JsonElement instance, string path, List<string>? errors)
    {
        if (schema.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (schema.ValueKind == JsonValueKind.False)
        {
            errors?.Add($"{Show(path)}: is not allowed.");
            return false;
        }

        var valid = true;

        void Fail(string message, string? at = null)
        {
            valid = false;
            errors?.Add($"{Show(at ?? path)}: {message}");
        }

        if (schema.TryGetProperty("$ref", out var reference))
        {
            valid &= Evaluate(Resolve(reference.GetString()), instance, path, errors);
        }

        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, instance))
        {
            Fail($"expected {Describe(type)}, found {KindName(instance)}.");
            return false; // The other keywords would only repeat it.
        }

        if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(c => JsonElement.DeepEquals(c, instance)))
        {
            Fail($"{Short(instance)} is not one of {string.Join(", ", choices.EnumerateArray().Select(Short))}.");
        }

        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, instance))
        {
            Fail($"must be {Short(constant)}.");
        }

        switch (instance.ValueKind)
        {
            case JsonValueKind.Object:
                EvaluateObject(schema, instance, path, errors, Fail, ref valid);
                break;
            case JsonValueKind.Array:
                EvaluateArray(schema, instance, path, errors, Fail, ref valid);
                break;
            case JsonValueKind.String:
                EvaluateString(schema, instance.GetString()!, Fail);
                break;
        }

        if (schema.TryGetProperty("allOf", out var allOf))
        {
            foreach (var part in allOf.EnumerateArray())
            {
                valid &= Evaluate(part, instance, path, errors);
            }
        }

        if (schema.TryGetProperty("anyOf", out var anyOf) &&
            !anyOf.EnumerateArray().Any(part => Evaluate(part, instance, path, null)))
        {
            Fail(AnyOfRequiredMessage(anyOf) ?? "matches none of the allowed forms.");
        }

        if (schema.TryGetProperty("oneOf", out var oneOf))
        {
            var matches = oneOf.EnumerateArray().Count(part => Evaluate(part, instance, path, null));
            if (matches != 1)
            {
                Fail(matches == 0 ? "matches none of the allowed forms." : "matches more than one of the allowed forms.");
            }
        }

        if (schema.TryGetProperty("not", out var not) && Evaluate(not, instance, path, null))
        {
            Fail(NotRequiredMessage(not) ?? "has a form that is not allowed here.");
        }

        if (schema.TryGetProperty("if", out var condition))
        {
            var branch = Evaluate(condition, instance, path, null) ? "then" : "else";
            if (schema.TryGetProperty(branch, out var consequence))
            {
                valid &= Evaluate(consequence, instance, path, errors);
            }
        }

        return valid;
    }

    private void EvaluateObject(JsonElement schema, JsonElement instance, string path, List<string>? errors, Action<string, string?> fail, ref bool valid)
    {
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(n => n.GetString()!))
            {
                if (!instance.TryGetProperty(name, out _))
                {
                    fail($"the property '{name}' is required.", null);
                }
            }
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties);
        var hasAdditional = schema.TryGetProperty("additionalProperties", out var additional);
        var hasNames = schema.TryGetProperty("propertyNames", out var names);
        foreach (var property in instance.EnumerateObject())
        {
            var childPath = $"{path}/{Escape(property.Name)}";
            if (hasNames)
            {
                using var nameDocument = JsonDocument.Parse(JsonSerializer.Serialize(property.Name));
                if (!Evaluate(names, nameDocument.RootElement, childPath, null))
                {
                    fail($"'{property.Name}' is not an allowed name here.", childPath);
                }
            }

            if (hasProperties && properties.TryGetProperty(property.Name, out var propertySchema))
            {
                valid &= Evaluate(propertySchema, property.Value, childPath, errors);
            }
            else if (hasAdditional)
            {
                if (additional.ValueKind == JsonValueKind.False)
                {
                    fail($"the property '{property.Name}' is not allowed.", childPath);
                }
                else
                {
                    valid &= Evaluate(additional, property.Value, childPath, errors);
                }
            }
        }
    }

    private void EvaluateArray(JsonElement schema, JsonElement instance, string path, List<string>? errors, Action<string, string?> fail, ref bool valid)
    {
        var count = instance.GetArrayLength();
        if (schema.TryGetProperty("minItems", out var minItems) && count < minItems.GetInt32())
        {
            fail($"needs at least {minItems.GetInt32()} item(s), has {count}.", null);
        }

        if (schema.TryGetProperty("maxItems", out var maxItems) && count > maxItems.GetInt32())
        {
            fail($"allows at most {maxItems.GetInt32()} item(s), has {count}.", null);
        }

        if (schema.TryGetProperty("uniqueItems", out var unique) && unique.ValueKind == JsonValueKind.True)
        {
            var items = instance.EnumerateArray().ToList();
            for (var i = 0; i < items.Count; i++)
            {
                for (var j = i + 1; j < items.Count; j++)
                {
                    if (JsonElement.DeepEquals(items[i], items[j]))
                    {
                        fail($"{Short(items[j])} is listed twice.", null);
                    }
                }
            }
        }

        if (schema.TryGetProperty("items", out var itemSchema))
        {
            var index = 0;
            foreach (var item in instance.EnumerateArray())
            {
                valid &= Evaluate(itemSchema, item, $"{path}/{index++}", errors);
            }
        }
    }

    private void EvaluateString(JsonElement schema, string text, Action<string, string?> fail)
    {
        var length = text.EnumerateRunes().Count(); // JSON Schema counts code points.
        if (schema.TryGetProperty("minLength", out var minLength) && length < minLength.GetInt32())
        {
            fail(minLength.GetInt32() == 1 ? "must not be empty." : $"needs at least {minLength.GetInt32()} characters.", null);
        }

        if (schema.TryGetProperty("maxLength", out var maxLength) && length > maxLength.GetInt32())
        {
            fail($"allows at most {maxLength.GetInt32()} characters, has {length}.", null);
        }

        if (schema.TryGetProperty("pattern", out var pattern))
        {
            bool matches;
            try
            {
                matches = Pattern(pattern.GetString()!).IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                matches = false;
            }

            if (!matches)
            {
                fail($"'{text}' does not have the allowed form ({pattern.GetString()}).", null);
            }
        }
    }

    private static bool TypeMatches(JsonElement type, JsonElement instance) =>
        type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => TypeMatches(t.GetString(), instance))
            : TypeMatches(type.GetString(), instance);

    private static bool TypeMatches(string? type, JsonElement instance) => type switch
    {
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => instance.ValueKind == JsonValueKind.Null,
        "number" => instance.ValueKind == JsonValueKind.Number,
        "integer" => instance.ValueKind == JsonValueKind.Number &&
                     instance.TryGetDecimal(out var value) && value == decimal.Truncate(value),
        _ => throw new NotSupportedException($"The type '{type}' is not supported."),
    };

    /// <summary>"is missing one of 'a' or 'b'" for an anyOf of required lists, the common case in the profile schema.</summary>
    private static string? AnyOfRequiredMessage(JsonElement anyOf)
    {
        var names = new List<string>();
        foreach (var part in anyOf.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || part.EnumerateObject().Count() != 1 ||
                !part.TryGetProperty("required", out var required))
            {
                return null;
            }

            names.Add(string.Join(" and ", required.EnumerateArray().Select(n => $"'{n.GetString()}'")));
        }

        return $"needs {string.Join(" or ", names)}.";
    }

    /// <summary>"'write' is not allowed here" for a "not": { "required": [...] }.</summary>
    private static string? NotRequiredMessage(JsonElement not) =>
        not.ValueKind == JsonValueKind.Object && not.EnumerateObject().Count() == 1 && not.TryGetProperty("required", out var required)
            ? $"{string.Join(", ", required.EnumerateArray().Select(n => $"'{n.GetString()}'"))} is not allowed here."
            : null;

    private static string Describe(JsonElement type) =>
        type.ValueKind == JsonValueKind.Array
            ? string.Join(" or ", type.EnumerateArray().Select(t => t.GetString()))
            : type.GetString() ?? "?";

    private static string KindName(JsonElement instance) => instance.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        _ => "nothing",
    };

    private static string Short(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? $"'{value.GetString()}'" : value.GetRawText();
        return text.Length > 60 ? text[..57] + "..." : text;
    }

    private static string Show(string path) => path.Length == 0 ? "(root)" : path;

    private static string Escape(string name) =>
        name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
