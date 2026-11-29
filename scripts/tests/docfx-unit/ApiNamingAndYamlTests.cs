using System.Collections;
using System.Reflection;

internal static class ApiNamingAndYamlTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxApiNaming");

        // 1. IsExampleRequiredKind + IsExampleRequiredSourceKind
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Interface", "public interface IFoo")!, "interface yaml");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public static class Foo")!, "static yaml");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public abstract class Foo")!, "abstract yaml");
        h.True((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public sealed class Foo")!, "concrete class yaml");

        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "interface", "public")!, "interface source");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public static")!, "static source");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public abstract")!, "abstract source");
        h.True((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public sealed")!, "concrete source");

        // 2. TryParseExtensionSignature + ComposeMethodDisplayName + NormalizeGenericArgumentList + SplitTopLevelCommaSeparated
        var tryExt = t.GetMethod("TryParseExtensionSignature", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        (bool Ok, string Ext, string Name, string Display) ParseExt(string syntax)
        {
            var a = new object?[] { syntax, string.Empty, string.Empty, string.Empty };
            var ok = (bool)tryExt.Invoke(null, a)!;
            return (ok, (string)a[1]!, (string)a[2]!, (string)a[3]!);
        }

        h.False(ParseExt("internal static void Helper(this string s)").Ok, "non-public rejected");
        h.False(ParseExt("public static void Helper(string s)").Ok, "missing this rejected");
        var ext1 = ParseExt("public static string Format<T, U>([NotNull] this global::System.Collections.Generic.IDictionary<string, int?>?[] map, int x)");
        h.True(ext1.Ok, "complex extension parsed");
        h.Equal("Format", ext1.Name, "extension method name");
        h.Equal("Format<T, U>", ext1.Display, "extension display name");
        h.Equal("IDictionary<String, Int32?>?[]", ext1.Ext, "simplified extended type");

        var ext2 = ParseExt("public static void Touch(this int value)");
        h.True(ext2.Ok, "simple extension parsed");
        h.Equal("Touch", ext2.Display, "non-generic display name");
        h.Equal("Int32", ext2.Ext, "int -> Int32");

        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "  ")!, "empty generic list");
        h.Equal("T", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "T")!, "unbracketed generic");
        h.Equal("T>", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "T>")!, "missing open angle");
        h.Equal("<T", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "<T")!, "missing close angle");
        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "<   >")!, "whitespace inside <>");
        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "< , >")!, "empty parts inside <>");
        h.Equal("<Dictionary<string, int>, T>", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "< Dictionary<string, int> , T >")!, "nested generic args");

        // 3. SimplifyTypeReference + SimplifyTypeName (all 18 C# keyword aliases + modifiers + malformed generic)
        h.Equal("Foo<Bar", (string)h.InvokeStatic(t, "SimplifyTypeReference", "in Demo.Foo<Bar")!, "unclosed generic falls back");
        h.Equal("List", (string)h.InvokeStatic(t, "SimplifyTypeReference", "ref System.Collections.Generic.List`1")!, "backtick arity stripped");
        var aliasMap = new Dictionary<string, string>
        {
            ["bool"] = "Boolean", ["byte"] = "Byte", ["sbyte"] = "SByte",
            ["short"] = "Int16", ["ushort"] = "UInt16", ["int"] = "Int32", ["uint"] = "UInt32",
            ["long"] = "Int64", ["ulong"] = "UInt64", ["nint"] = "IntPtr", ["nuint"] = "UIntPtr",
            ["char"] = "Char", ["string"] = "String", ["object"] = "Object", ["decimal"] = "Decimal",
            ["float"] = "Single", ["double"] = "Double", ["void"] = "Void", ["CustomType"] = "CustomType"
        };
        foreach (var kv in aliasMap)
        {
            h.Equal(kv.Value, (string)h.InvokeStatic(t, "SimplifyTypeName", kv.Key)!, "alias " + kv.Key);
        }

        // 4. UID helpers
        h.Equal("Widget", (string)h.InvokeStatic(t, "SimpleNameFromUid", "Demo.Core.Widget`2")!, "SimpleNameFromUid dotted+generic");
        h.Equal("Widget", (string)h.InvokeStatic(t, "SimpleNameFromUid", "Widget")!, "SimpleNameFromUid bare");
        h.Equal("Demo.Core", (string)h.InvokeStatic(t, "NamespaceFromUid", "Demo.Core.Widget")!, "NamespaceFromUid dotted");
        h.Equal("", (string)h.InvokeStatic(t, "NamespaceFromUid", "Widget")!, "NamespaceFromUid bare");
        h.Equal("DoWork", (string)h.InvokeStatic(t, "MethodNameFromUid", "Demo.Widget.DoWork(System.Int32)")!, "MethodNameFromUid with parens");
        h.Equal("DoWork", (string)h.InvokeStatic(t, "MethodNameFromUid", "Demo.Widget.DoWork")!, "MethodNameFromUid without parens");
        h.Equal("Demo.Widget", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "Demo.Widget.DoWork(System.Int32)")!, "DeclaringTypeUid with parens");
        h.Equal("Demo.Widget", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "Demo.Widget.DoWork")!, "DeclaringTypeUid without parens");
        h.Equal("", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "DoWork")!, "DeclaringTypeUid bare");

        // 5. C# 14 synthetic extension-block UID markers
        var yamlItemType = h.Type("YamlApiItem");
        var dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), yamlItemType);
        var map = (IDictionary)Activator.CreateInstance(dictType, StringComparer.Ordinal)!;
        map.Add("Demo.StaticExt", h.New(yamlItemType, "Demo.StaticExt", "Class", "Demo", "StaticExt", null, "public static class StaticExt"));
        map.Add("Demo.InstanceCls", h.New(yamlItemType, "Demo.InstanceCls", "Class", "Demo", "InstanceCls", null, "public class InstanceCls"));
        map.Add("Demo.Iface", h.New(yamlItemType, "Demo.Iface", "Interface", "Demo", "Iface", null, "public interface Iface"));

        var tryOwner = t.GetMethod("TryGetCSharp14ExtensionBlockOwnerUid", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        (bool Ok, string Owner) GetOwner(string uid)
        {
            var a = new object?[] { uid, map, string.Empty };
            var ok = (bool)tryOwner.Invoke(null, a)!;
            return (ok, (string)a[2]!);
        }

        h.False(GetOwner("Demo.StaticExt").Ok, "no marker");
        h.False(GetOwner("<G>$12345678").Ok, "marker at index 0");
        h.False(GetOwner("Demo.Unknown.<G>$12345678").Ok, "owner missing");
        h.False(GetOwner("Demo.Iface.<G>$12345678").Ok, "owner not class");
        h.False(GetOwner("Demo.InstanceCls.<G>$12345678").Ok, "owner not static");
        var validOwner = GetOwner("Demo.StaticExt.<G>$12345678");
        h.True(validOwner.Ok, "valid synthetic owner");
        h.Equal("Demo.StaticExt", validOwner.Owner, "resolved owner uid");
        h.True((bool)h.InvokeStatic(t, "ContainsSyntheticExtensionBlockUidMarker", "Demo.StaticExt.%3cM%3e%24ABCDEF01")!, "encoded marker detected");
        h.False((bool)h.InvokeStatic(t, "ContainsSyntheticExtensionBlockUidMarker", "Demo.Normal")!, "normal uid not synthetic");

        // 6. CountGenericArity + CountChar
        h.Equal(0, (int)h.InvokeStatic(t, "CountGenericArity", "")!, "empty arity");
        h.Equal(0, (int)h.InvokeStatic(t, "CountGenericArity", "<  >")!, "blank <> arity");
        h.Equal(1, (int)h.InvokeStatic(t, "CountGenericArity", "<T>")!, "arity 1");
        h.Equal(3, (int)h.InvokeStatic(t, "CountGenericArity", "T, Dictionary<K, V>, U")!, "nested arity 3");
        h.Equal(2, (int)h.InvokeStatic(t, "CountChar", "a{b{c", '{')!, "CountChar");

        // 7. StripCommentsAndStrings + SkipStringLiteral + SkipCharLiteral
        var stripped = (string[])h.InvokeStatic(t, "StripCommentsAndStrings", (object)new[]
        {
            "var a = 1 / 2; // comment {ignored}",
            "/* block * still block",
            "end */ var s = \"hi \\\" {x}\"; var c = '\\'';",
            "var unterm1 = \"abc",
            "var unterm2 = 'a"
        })!;
        h.Equal("var a = 1 / 2; ", stripped[0], "line comment stripped, division kept");
        h.Equal("", stripped[1], "block comment start stripped");
        h.Equal(" var s = \"\"; var c = ' ';", stripped[2], "block end + string/char blanked");
        h.Equal("var unterm1 = \"\"", stripped[3], "unterminated string handled");
        h.Equal("var unterm2 = ' '", stripped[4], "unterminated char handled");

        // 8. ParseManagedReferenceItems + StripYamlScalar
        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-yaml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var missingItems = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", Path.Combine(tempDir, "missing.yml"))!;
            h.Equal(0, missingItems.Count, "missing yaml returns empty");

            var yamlPath = Path.Combine(tempDir, "Demo.yml");
            File.WriteAllText(yamlPath, string.Join('\n',
                "### YamlMime:ManagedReference",
                "items:",
                "  # comment before first item",
                "  orphan: ignored",
                "- uid: \"Demo.Widget\"",
                "  type: 'Class'",
                "  type: IgnoredSecondType",
                "  namespace: Demo",
                "  name: Widget",
                "  name: IgnoredSecondName",
                "  parent: Demo",
                "  other: value",
                "  syntax:",
                "    content: >-",
                "",
                "      public sealed class Widget",
                "      : IWidget",
                "    parameters:",
                "    content: ignored second content",
                "- uid: Demo.Inline",
                "  type: Struct",
                "  syntax:",
                "    content: \"public struct Inline\"",
                "- uid: Demo.NoSyntax",
                "  type: Enum",
                "references:",
                "- uid: IgnoredRef"));

            var parsed = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", yamlPath)!;
            h.Equal(3, parsed.Count, "3 managed reference items");
            h.Equal("Demo.Widget", h.Get<string>(parsed[0]!, "Uid"), "item 0 uid");
            h.Equal("Class", h.Get<string>(parsed[0]!, "Type"), "item 0 first type preserved");
            h.Equal("Demo", h.Get<string>(parsed[0]!, "Namespace"), "item 0 namespace");
            h.Equal("Widget", h.Get<string>(parsed[0]!, "Name"), "item 0 first name preserved");
            h.Equal("Demo", h.Get<string>(parsed[0]!, "Parent"), "item 0 parent");
            h.Equal("public sealed class Widget : IWidget", h.Get<string>(parsed[0]!, "Syntax"), "item 0 block scalar syntax");
            h.Equal("public struct Inline", h.Get<string>(parsed[1]!, "Syntax"), "item 1 inline syntax");
            h.Equal(string.Empty, h.Get<string>(parsed[2]!, "Syntax"), "item 2 empty syntax");

            // Also test block scalar hitting EOF inside loop + StripYamlScalar edge cases
            var eofYaml = Path.Combine(tempDir, "Eof.yml");
            File.WriteAllText(eofYaml, "items:\n- uid: Demo.Eof\n  syntax:\n    content:\n      public class Eof");
            var eofParsed = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", eofYaml)!;
            h.Equal("public class Eof", h.Get<string>(eofParsed[0]!, "Syntax"), "eof block scalar syntax");

            h.Equal("\"", (string)h.InvokeStatic(t, "StripYamlScalar", "\"")!, "single quote char length < 2");
            h.Equal("\"abc'", (string)h.InvokeStatic(t, "StripYamlScalar", "\"abc'")!, "mismatched quotes preserved");
            h.Equal("'abc\"", (string)h.InvokeStatic(t, "StripYamlScalar", "'abc\"")!, "mismatched single/double preserved");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
