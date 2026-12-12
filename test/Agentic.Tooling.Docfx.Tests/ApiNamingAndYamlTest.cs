using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>API naming, extension signatures, UID helpers, C# 14 extension-block markers, and ManagedReference YAML parsing.</summary>
public sealed class ApiNamingAndYamlTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("Interface", "public interface IFoo", false)]
    [InlineData("Class", "public static class Foo", false)]
    [InlineData("Class", "public abstract class Foo", false)]
    [InlineData("Class", "public sealed class Foo", true)]
    public void IsExampleRequiredKind_ShouldRequireExamplesOnlyForConcreteTypes(string type, string syntax, bool required)
    {
        Assert.Equal(required, DocfxApiNaming.IsExampleRequiredKind(type, syntax));
    }

    [Theory]
    [InlineData("interface", "public", false)]
    [InlineData("class", "public static", false)]
    [InlineData("class", "public abstract", false)]
    [InlineData("class", "public sealed", true)]
    public void IsExampleRequiredSourceKind_ShouldRequireExamplesOnlyForConcreteTypes(string kind, string modifiers, bool required)
    {
        Assert.Equal(required, DocfxApiNaming.IsExampleRequiredSourceKind(kind, modifiers));
    }

    [Theory]
    [InlineData("internal static void Helper(this string s)")]
    [InlineData("public static void Helper(string s)")]
    public void TryParseExtensionSignature_ShouldRejectNonPublicOrNonExtensionMethods(string syntax)
    {
        Assert.False(DocfxApiNaming.TryParseExtensionSignature(syntax, out _, out _, out _));
    }

    [Theory]
    [InlineData("public static string Format<T, U>([NotNull] this global::System.Collections.Generic.IDictionary<string, int?>?[] map, int x)", "IDictionary<String, Int32?>?[]", "Format", "Format<T, U>")]
    [InlineData("public static void Touch(this int value)", "Int32", "Touch", "Touch")]
    public void TryParseExtensionSignature_ShouldSimplifyTheExtendedTypeAndKeepGenericDisplayNames(string syntax, string extendedType, string name, string display)
    {
        Assert.True(DocfxApiNaming.TryParseExtensionSignature(syntax, out var actualExtended, out var actualName, out var actualDisplay));
        Assert.Equal(extendedType, actualExtended);
        Assert.Equal(name, actualName);
        Assert.Equal(display, actualDisplay);
    }

    [Theory]
    [InlineData("  ", "")]
    [InlineData("T", "T")]
    [InlineData("T>", "T>")]
    [InlineData("<T", "<T")]
    [InlineData("<   >", "")]
    [InlineData("< , >", "")]
    [InlineData("< Dictionary<string, int> , T >", "<Dictionary<string, int>, T>")]
    public void NormalizeGenericArgumentList_ShouldTrimArgumentsAndLeaveMalformedListsAlone(string input, string expected)
    {
        Assert.Equal(expected, DocfxApiNaming.NormalizeGenericArgumentList(input));
    }

    [Theory]
    [InlineData("in Demo.Foo<Bar", "Foo<Bar")]
    [InlineData("ref System.Collections.Generic.List`1", "List")]
    public void SimplifyTypeReference_ShouldDropModifiersNamespacesAndArity(string input, string expected)
    {
        Assert.Equal(expected, DocfxApiNaming.SimplifyTypeReference(input));
    }

    [Theory]
    [InlineData("bool", "Boolean")]
    [InlineData("byte", "Byte")]
    [InlineData("sbyte", "SByte")]
    [InlineData("short", "Int16")]
    [InlineData("ushort", "UInt16")]
    [InlineData("int", "Int32")]
    [InlineData("uint", "UInt32")]
    [InlineData("long", "Int64")]
    [InlineData("ulong", "UInt64")]
    [InlineData("nint", "IntPtr")]
    [InlineData("nuint", "UIntPtr")]
    [InlineData("char", "Char")]
    [InlineData("string", "String")]
    [InlineData("object", "Object")]
    [InlineData("decimal", "Decimal")]
    [InlineData("float", "Single")]
    [InlineData("double", "Double")]
    [InlineData("void", "Void")]
    [InlineData("CustomType", "CustomType")]
    public void SimplifyTypeName_ShouldMapEveryKeywordAlias(string keyword, string type)
    {
        Assert.Equal(type, DocfxApiNaming.SimplifyTypeName(keyword));
    }

    [Fact]
    public void UidHelpers_ShouldSplitNamespacesTypesAndMethods()
    {
        Assert.Equal("Widget", DocfxApiNaming.SimpleNameFromUid("Demo.Core.Widget`2"));
        Assert.Equal("Widget", DocfxApiNaming.SimpleNameFromUid("Widget"));
        Assert.Equal("Demo.Core", DocfxApiNaming.NamespaceFromUid("Demo.Core.Widget"));
        Assert.Equal("", DocfxApiNaming.NamespaceFromUid("Widget"));
        Assert.Equal("DoWork", DocfxApiNaming.MethodNameFromUid("Demo.Widget.DoWork(System.Int32)"));
        Assert.Equal("DoWork", DocfxApiNaming.MethodNameFromUid("Demo.Widget.DoWork"));
        Assert.Equal("Demo.Widget", DocfxApiNaming.DeclaringTypeUidFromMethodUid("Demo.Widget.DoWork(System.Int32)"));
        Assert.Equal("Demo.Widget", DocfxApiNaming.DeclaringTypeUidFromMethodUid("Demo.Widget.DoWork"));
        Assert.Equal("", DocfxApiNaming.DeclaringTypeUidFromMethodUid("DoWork"));
    }

    [Theory]
    [InlineData("Demo.StaticExt")]
    [InlineData("<G>$12345678")]
    [InlineData("Demo.Unknown.<G>$12345678")]
    [InlineData("Demo.Iface.<G>$12345678")]
    [InlineData("Demo.InstanceCls.<G>$12345678")]
    public void TryGetCSharp14ExtensionBlockOwnerUid_ShouldRequireAMarkerOnAKnownStaticClass(string uid)
    {
        Assert.False(DocfxApiNaming.TryGetCSharp14ExtensionBlockOwnerUid(uid, YamlTypes(), out _));
    }

    [Fact]
    public void TryGetCSharp14ExtensionBlockOwnerUid_ShouldResolveTheStaticOwner()
    {
        Assert.True(DocfxApiNaming.TryGetCSharp14ExtensionBlockOwnerUid("Demo.StaticExt.<G>$12345678", YamlTypes(), out var owner));
        Assert.Equal("Demo.StaticExt", owner);
        Assert.True(DocfxApiNaming.ContainsSyntheticExtensionBlockUidMarker("Demo.StaticExt.%3cM%3e%24ABCDEF01"));
        Assert.False(DocfxApiNaming.ContainsSyntheticExtensionBlockUidMarker("Demo.Normal"));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("<  >", 0)]
    [InlineData("<T>", 1)]
    [InlineData("T, Dictionary<K, V>, U", 3)]
    public void CountGenericArity_ShouldCountTopLevelArguments(string generic, int arity)
    {
        Assert.Equal(arity, DocfxApiNaming.CountGenericArity(generic));
        Assert.Equal(2, DocfxApiNaming.CountChar("a{b{c", '{'));
    }

    [Fact]
    public void StripCommentsAndStrings_ShouldBlankCommentsAndLiteralsAcrossLines()
    {
        var stripped = DocfxApiNaming.StripCommentsAndStrings(
        [
            "var a = 1 / 2; // comment {ignored}",
            "/* block * still block",
            "end */ var s = \"hi \\\" {x}\"; var c = '\\'';",
            "var unterm1 = \"abc",
            "var unterm2 = 'a",
        ]);

        Assert.Equal(["var a = 1 / 2; ", "", " var s = \"\"; var c = ' ';", "var unterm1 = \"\"", "var unterm2 = ' '"], stripped);
    }

    [Fact]
    public void ParseManagedReferenceItems_ShouldReadItemsAndKeepTheFirstValueOfEachKey()
    {
        using var temp = new TempDirectory();
        Assert.Empty(DocfxApiNaming.ParseManagedReferenceItems(temp.Combine("missing.yml")));
        var yaml = temp.Write("Demo.yml", string.Join('\n',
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

        var items = DocfxApiNaming.ParseManagedReferenceItems(yaml);

        Assert.Equal(
        [
            new YamlApiItem("Demo.Widget", "Class", "Demo", "Widget", "Demo", "public sealed class Widget : IWidget"),
            new YamlApiItem("Demo.Inline", "Struct", null, null, null, "public struct Inline"),
            new YamlApiItem("Demo.NoSyntax", "Enum", null, null, null, string.Empty),
        ], items);
    }

    [Fact]
    public void ParseManagedReferenceItems_ShouldReadABlockScalarThatEndsTheFile()
    {
        using var temp = new TempDirectory();
        var yaml = temp.Write("Eof.yml", "items:\n- uid: Demo.Eof\n  syntax:\n    content:\n      public class Eof");

        Assert.Equal("public class Eof", DocfxApiNaming.ParseManagedReferenceItems(yaml)[0].Syntax);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"abc'")]
    [InlineData("'abc\"")]
    public void StripYamlScalar_ShouldKeepAValueWithoutMatchingQuotes(string value)
    {
        Assert.Equal(value, DocfxApiNaming.StripYamlScalar(value));
    }

    private static Dictionary<string, YamlApiItem> YamlTypes() => new(StringComparer.Ordinal)
    {
        ["Demo.StaticExt"] = new("Demo.StaticExt", "Class", "Demo", "StaticExt", null, "public static class StaticExt"),
        ["Demo.InstanceCls"] = new("Demo.InstanceCls", "Class", "Demo", "InstanceCls", null, "public class InstanceCls"),
        ["Demo.Iface"] = new("Demo.Iface", "Interface", "Demo", "Iface", null, "public interface Iface"),
    };
}
