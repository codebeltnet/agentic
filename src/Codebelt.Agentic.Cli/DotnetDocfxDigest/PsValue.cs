using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

/// <summary>
/// PowerShell value semantics over <see cref="JsonNode"/>, for logic ported from scripts that read
/// <c>ConvertFrom-Json</c> objects: case-insensitive member access, <c>[string]</c>/<c>[int]</c>/<c>[bool]</c>
/// casts, truthiness, <c>@()</c> wrapping and <c>-eq</c> comparison.
/// </summary>
internal static class PsValue
{
    /// <summary><c>$obj.Name</c>: the member value, or null when <paramref name="node"/> is not an object or lacks it.</summary>
    public static JsonNode? P(JsonNode? node, string name)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        if (obj.TryGetPropertyValue(name, out var value))
        {
            return value;
        }

        foreach (var (key, candidate) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary><c>$obj.PSObject.Properties['Name']</c>: whether the member exists, whatever its value.</summary>
    public static bool Has(JsonNode? node, string name) =>
        node is JsonObject obj && (obj.ContainsKey(name) || obj.Any(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary><c>[string]$value</c>.</summary>
    public static string S(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value => ValueText(value),
        JsonArray array => string.Join(" ", array.Select(S)),
        _ => node.ToJsonString()
    };

    /// <summary><c>if ($value)</c>.</summary>
    public static bool T(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Count switch
        {
            0 => false,
            1 => T(array[0]),
            _ => true
        },
        JsonObject => true,
        JsonValue value => ValueTruth(value),
        _ => true
    };

    /// <summary><c>[int]$value</c> (null is 0; fractions round to even).</summary>
    public static int I(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return 0;
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                return (int)Math.Round(Num(value), MidpointRounding.ToEven);
            case JsonValue value when value.GetValueKind() is JsonValueKind.True or JsonValueKind.False:
                return value.GetValue<bool>() ? 1 : 0;
            default:
                var text = S(node).Trim();
                return text.Length == 0 ? 0 : (int)Math.Round(double.Parse(text, CultureInfo.InvariantCulture), MidpointRounding.ToEven);
        }
    }

    /// <summary><c>if ($obj.Name) { [string]$obj.Name } else { $fallback }</c>: an unset member (absent, null, empty, false or 0) falls back.</summary>
    [return: NotNullIfNotNull(nameof(fallback))]
    public static string? Or(JsonNode? node, string name, string? fallback) => P(node, name) is var value && T(value) ? S(value) : fallback;

    /// <summary><c>if ($obj.Name) { [int]$obj.Name } else { $fallback }</c>: an unset member (absent, null, empty, false or 0) falls back.</summary>
    public static int Or(JsonNode? node, string name, int fallback) => P(node, name) is var value && T(value) ? I(value) : fallback;

    /// <summary><c>@($value)</c>: an array's items, otherwise the value itself, null included.</summary>
    public static List<JsonNode?> Arr(JsonNode? node) => node is JsonArray array ? [.. array] : [node];

    /// <summary><c>foreach ($x in $value)</c> over a pipeline value: null yields nothing.</summary>
    public static IEnumerable<JsonNode?> Each(JsonNode? node) => node switch
    {
        null => [],
        JsonArray array => array,
        _ => [node]
    };

    /// <summary><c>$left -eq $right</c> for scalars: the right side converts to the left side's type.</summary>
    public static bool Eq(JsonNode? left, JsonNode? right)
    {
        if (left is null)
        {
            return right is null;
        }

        if (left is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return value.GetValue<bool>() == T(right);
                case JsonValueKind.Number:
                    return right is not null && double.TryParse(S(right), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                           number.CompareTo(Num(value)) == 0;
            }
        }

        return string.Equals(S(left), S(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A detached copy of <paramref name="node"/> so it can be attached to another parent.</summary>
    public static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

    /// <summary>A JSON string, or null.</summary>
    public static JsonNode? Str(string? text) => text is null ? null : JsonValue.Create(text);

    public static JsonArray StrArray(IEnumerable<string> items) => new(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());

    public static JsonArray NodeArray(IEnumerable<JsonNode?> items) => new(items.Select(Copy).ToArray());

    /// <summary><c>Select-Object -Unique</c>: first occurrence wins, compared case-sensitively.</summary>
    public static List<string> Unique(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return items.Where(seen.Add).ToList();
    }

    // Values created from CLR numbers do not convert through GetValue<double>(); their JSON text always parses.
    private static double Num(JsonValue value) => double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string ValueText(JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                return value.GetValue<string>();
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.False:
                return "False";
            case JsonValueKind.Number:
                var raw = value.ToJsonString();
                if (raw.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                {
                    return whole.ToString(CultureInfo.InvariantCulture);
                }

                return Num(value).ToString(CultureInfo.InvariantCulture);
            default:
                return string.Empty;
        }
    }

    private static bool ValueTruth(JsonValue value) => value.GetValueKind() switch
    {
        JsonValueKind.String => value.GetValue<string>().Length > 0,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => Num(value) != 0,
        JsonValueKind.Null => false,
        _ => true
    };
}
