using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

/// <summary>
/// Writes JSON exactly as PowerShell 7 <c>ConvertTo-Json</c> does (Newtonsoft defaults), because the
/// run-action manifest, settings, receipts and hash inputs were produced that way and must stay byte-stable:
/// two-space indentation, <see cref="Environment.NewLine"/> line breaks, <c>"key": value</c>, minimal escaping
/// (control characters, quote, backslash, U+0085, U+2028, U+2029; lowercase hex), integral doubles with ".0".
/// </summary>
internal static class PsJson
{
    public static string Serialize(JsonNode? node, bool compress = false)
    {
        var sb = new StringBuilder();
        Write(sb, node, compress, 0);
        return sb.ToString();
    }

    /// <summary>
    /// Parses JSON the way <c>ConvertFrom-Json</c> reads it: order-preserving, case-insensitive property access
    /// (keys differing only by case are rejected), comments and trailing commas tolerated.
    /// </summary>
    public static JsonNode? Parse(string text) =>
        JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

    private static void Write(StringBuilder sb, JsonNode? node, bool compress, int depth)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                if (obj.Count == 0)
                {
                    sb.Append("{}");
                    return;
                }

                sb.Append('{');
                var firstProperty = true;
                foreach (var (key, value) in obj)
                {
                    if (!firstProperty)
                    {
                        sb.Append(',');
                    }

                    firstProperty = false;
                    NewLine(sb, compress, depth + 1);
                    WriteString(sb, key);
                    sb.Append(compress ? ":" : ": ");
                    Write(sb, value, compress, depth + 1);
                }

                NewLine(sb, compress, depth);
                sb.Append('}');
                return;
            case JsonArray array:
                if (array.Count == 0)
                {
                    sb.Append("[]");
                    return;
                }

                sb.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    NewLine(sb, compress, depth + 1);
                    Write(sb, array[i], compress, depth + 1);
                }

                NewLine(sb, compress, depth);
                sb.Append(']');
                return;
            case JsonValue value:
                WriteValue(sb, value);
                return;
        }
    }

    private static void NewLine(StringBuilder sb, bool compress, int depth)
    {
        if (compress)
        {
            return;
        }

        sb.Append(Environment.NewLine);
        sb.Append(' ', depth * 2);
    }

    private static void WriteValue(StringBuilder sb, JsonValue value)
    {
        if (value.TryGetValue<JsonElement>(out var element))
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    WriteString(sb, element.GetString()!);
                    return;
                case JsonValueKind.True:
                    sb.Append("true");
                    return;
                case JsonValueKind.False:
                    sb.Append("false");
                    return;
                case JsonValueKind.Null:
                    sb.Append("null");
                    return;
                case JsonValueKind.Number:
                    var raw = element.GetRawText();
                    if (raw.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                    {
                        sb.Append(whole.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(FormatDouble(element.GetDouble()));
                    }

                    return;
                default:
                    Write(sb, JsonNode.Parse(element.GetRawText()), true, 0);
                    return;
            }
        }

        if (value.TryGetValue<string>(out var text))
        {
            WriteString(sb, text);
        }
        else if (value.TryGetValue<bool>(out var flag))
        {
            sb.Append(flag ? "true" : "false");
        }
        else if (value.TryGetValue<double>(out var d))
        {
            sb.Append(FormatDouble(d));
        }
        else if (value.TryGetValue<float>(out var f))
        {
            sb.Append(FormatDouble(f));
        }
        else if (value.TryGetValue<decimal>(out var m))
        {
            sb.Append(m.ToString(CultureInfo.InvariantCulture));
        }
        else if (value.TryGetValue<long>(out var l))
        {
            sb.Append(l.ToString(CultureInfo.InvariantCulture));
        }
        else if (value.TryGetValue<int>(out var i))
        {
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            // Remaining primitives (short, byte, ulong, ...) format like their invariant text.
            sb.Append(Convert.ToString(value.GetValue<object>(), CultureInfo.InvariantCulture));
        }
    }

    internal static string FormatDouble(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') || text.Contains('e') || text.Contains("Infinity") || text.Contains("NaN")
            ? text
            : text + ".0";
    }

    internal static void WriteString(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < ' ' || c == '\u0085' || c == '\u2028' || c == '\u2029')
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }
}
