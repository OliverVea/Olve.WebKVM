using System.Text.Json;
using System.Text.RegularExpressions;

namespace Olve.WebKVM.UnitTests.Devices;

/// <summary>
/// Checks JSON against the device contract's JSON Schema bundle (<c>artifacts/device/device-link.json</c>), for the
/// keywords that bundle uses. A keyword it doesn't know is an error, so a schema that starts using one fails the test
/// instead of passing unchecked.
/// </summary>
internal sealed class JsonSchemaCheck
{
    private static readonly HashSet<string> Annotations = ["$schema", "$id", "$defs", "description"];

    private readonly Dictionary<string, JsonElement> _schemas = new(StringComparer.Ordinal);

    public JsonSchemaCheck(JsonElement bundle)
    {
        foreach (var definition in bundle.GetProperty("$defs").EnumerateObject())
        {
            _schemas[definition.Value.GetProperty("$id").GetString()!] = definition.Value;
        }
    }

    /// <summary>What doesn't fit the schema with <paramref name="id"/> (e.g. <c>DeviceMessage.json</c>); empty when it fits.</summary>
    public IReadOnlyList<string> Check(string id, JsonElement value)
    {
        List<string> errors = [];
        Check(_schemas[id], value, "$", errors);
        return errors;
    }

    private void Check(JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        foreach (var keyword in schema.EnumerateObject())
        {
            var rule = keyword.Value;
            switch (keyword.Name)
            {
                case var annotation when Annotations.Contains(annotation):
                    break;
                case "$ref":
                    Check(_schemas[rule.GetString()!], value, path, errors);
                    break;
                case "type":
                    if (!(rule.ValueKind == JsonValueKind.Array ? rule.EnumerateArray().Any(t => IsType(value, t.GetString()!)) : IsType(value, rule.GetString()!)))
                    {
                        errors.Add($"{path}: not of type {rule}");
                    }

                    break;
                case "const":
                    if (!JsonElement.DeepEquals(rule, value))
                    {
                        errors.Add($"{path}: not {rule}");
                    }

                    break;
                case "enum":
                    if (!rule.EnumerateArray().Any(option => JsonElement.DeepEquals(option, value)))
                    {
                        errors.Add($"{path}: not one of {rule}");
                    }

                    break;
                case "minimum":
                    if (value.ValueKind == JsonValueKind.Number && value.GetDecimal() < rule.GetDecimal())
                    {
                        errors.Add($"{path}: below {rule}");
                    }

                    break;
                case "maximum":
                    if (value.ValueKind == JsonValueKind.Number && value.GetDecimal() > rule.GetDecimal())
                    {
                        errors.Add($"{path}: above {rule}");
                    }

                    break;
                case "minLength":
                    if (value.ValueKind == JsonValueKind.String && value.GetString()!.EnumerateRunes().Count() < rule.GetInt32())
                    {
                        errors.Add($"{path}: shorter than {rule}");
                    }

                    break;
                case "maxLength":
                    if (value.ValueKind == JsonValueKind.String && value.GetString()!.EnumerateRunes().Count() > rule.GetInt32())
                    {
                        errors.Add($"{path}: longer than {rule}");
                    }

                    break;
                case "pattern":
                    if (value.ValueKind == JsonValueKind.String && !Regex.IsMatch(value.GetString()!, rule.GetString()!))
                    {
                        errors.Add($"{path}: doesn't match {rule}");
                    }

                    break;
                case "properties":
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in rule.EnumerateObject())
                        {
                            if (value.TryGetProperty(property.Name, out var member))
                            {
                                Check(property.Value, member, $"{path}.{property.Name}", errors);
                            }
                        }
                    }

                    break;
                case "required":
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var name in rule.EnumerateArray().Select(n => n.GetString()!).Where(n => !value.TryGetProperty(n, out _)))
                        {
                            errors.Add($"{path}: '{name}' missing");
                        }
                    }

                    break;
                case "items":
                    if (value.ValueKind == JsonValueKind.Array)
                    {
                        var index = 0;
                        foreach (var item in value.EnumerateArray())
                        {
                            Check(rule, item, $"{path}[{index++}]", errors);
                        }
                    }

                    break;
                case "anyOf":
                    if (!rule.EnumerateArray().Any(option => Fits(option, value)))
                    {
                        errors.Add($"{path}: fits none of anyOf");
                    }

                    break;
                case "oneOf":
                    var fitting = rule.EnumerateArray().Count(option => Fits(option, value));
                    if (fitting != 1)
                    {
                        errors.Add($"{path}: fits {fitting} of oneOf, not 1");
                    }

                    break;
                default:
                    errors.Add($"{path}: the schema uses '{keyword.Name}', which this check doesn't know");
                    break;
            }
        }
    }

    private bool Fits(JsonElement schema, JsonElement value)
    {
        List<string> errors = [];
        Check(schema, value, "$", errors);
        return errors.Count == 0;
    }

    private static bool IsType(JsonElement value, string type) =>
        type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && decimal.IsInteger(value.GetDecimal()),
            _ => false,
        };
}
