using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Strict UID and example-ordinal selector resolution: exact, case-insensitive, arity, suffix and simple-name near
/// matches, and the unknown and ambiguous diagnostics that keep a scoped run from silently widening or narrowing.
/// </summary>
public sealed class UidSelectorTest(ITestOutputHelper output) : Test(output)
{
    private static readonly HashSet<string> None = Set();

    [Theory]
    [InlineData("Cuemon.MutableTuple`1", "Cuemon.MutableTuple", 1)]
    [InlineData("Ns.Map`12", "Ns.Map", 12)]
    [InlineData("Ns.Plain", "Ns.Plain", 0)]
    [InlineData("Ns.Tick`", "Ns.Tick`", 0)]
    [InlineData("Ns.Odd`1x", "Ns.Odd`1x", 0)]
    public void SplitAritySuffix_ShouldReadOnlyATrailingNumericSuffixAsArity(string uid, string baseKey, int arity)
    {
        Assert.Equal((baseKey, arity), DocfxApiNaming.SplitAritySuffix(uid));
    }

    [Theory]
    [InlineData("ns.foo", "Ns.Foo`1,Ns.Foo`2", "Ns.Foo`1", "Ns.Foo`2", "Ns.Foo", "Ns.Food`1")]
    [InlineData("Widget", "A.B.Widget,C.Widget", "C.Widget", "A.B.Widget", "Widgets")]
    [InlineData("b.widget.run(system.int32)", "Ns.B.Widget.Run(System.Int32)", "Ns.Widget.Run(System.Int32)", "Ns.B.Widget.Run(System.Int32)")]
    [InlineData("Run(Ns.Widget)", "Ns.Holder.Run(Ns.Widget)", "Ns.Holder.Run(Ns.Widget)")]
    [InlineData("run(ns.widget)", "Ns.Holder.Run(Ns.Widget)", "Ns.Holder.Run(Ns.Widget)")]
    [InlineData("Inner", "Ns.Outer`1.Inner", "Ns.Outer`1.Inner")]
    [InlineData("box", "Ns.Box`1.Item", "Ns.Box`1.Item")]
    [InlineData("Missing", "", "Ns.Widget", "Ns.Foo`1")]
    public void FindNonExactUidMatches_ShouldMatchCaseInsensitiveArityAndSegmentSuffixes(string selector, string expected, params string[] uids)
    {
        Assert.Equal(expected, string.Join(",", DocfxUidSelectors.FindNonExactUidMatches(selector, Set(uids))));
    }

    public static TheoryData<string, string?, string?, string?, string?> ExampleSelectorCases => new()
    {
        { " Ns.Widget # 2 ", "Ns.Widget#2", "Ns.Widget", null, null },
        { "ns.widget#1", "Ns.Widget#1", "Ns.Widget", null, null },
        { "case.a#1", null, null, "UID_SELECTOR_AMBIGUOUS", "Example selector 'case.a#1' matched multiple example identities: Case.A#1, Case.a#1. Pass an exact case-sensitive <uid>#<ordinal>." },
        { "Gadget#1", null, null, "UID_SELECTOR_AMBIGUOUS", "Example selector 'Gadget#1' matched multiple examples: A.Gadget#1, B.Gadget#1. Pass an exact <uid>#<ordinal>." },
        { "Ns.Widget#3", null, null, "UID_SELECTOR_NOT_FOUND", "Example selector 'Ns.Widget#3' did not match any in-repository example. Available example identities for 'Ns.Widget': Ns.Widget#1, Ns.Widget#2." },
        { "Lone#1", null, null, "UID_SELECTOR_NOT_FOUND", "Example selector 'Lone#1' did not match any in-repository example. Did you mean 'X.Lone#1'?" },
        { "Nope#1", null, null, "UID_SELECTOR_NOT_FOUND", "Example selector 'Nope#1' did not match any in-repository example." },
    };

    [Theory]
    [MemberData(nameof(ExampleSelectorCases))]
    public void ResolveSingleUidSelector_ShouldResolveExampleSelectorsExactlyOrFail(string selector, string? canonicalSelector, string? canonicalUid, string? errorCode, string? errorMessage)
    {
        var uids = Set("Ns.Widget", "A.Gadget", "B.Gadget", "X.Lone");
        var examples = Set("Ns.Widget#1", "Ns.Widget#2", "A.Gadget#1", "B.Gadget#1", "Case.a#1", "Case.A#1", "X.Lone#1");

        var resolution = DocfxUidSelectors.ResolveSingleUidSelector(selector, uids, None, examples);

        Assert.Equal(new UidSelectorResolution(canonicalSelector, canonicalUid, true, false, errorCode, errorMessage), resolution);
    }

    [Theory]
    [InlineData("#1")]
    [InlineData("Ns.Widget#")]
    [InlineData("Ns.Widget#x")]
    [InlineData("Ns.Widget#0")]
    [InlineData("Ns.Widget#-1")]
    [InlineData("Ns.Widget#+1")]
    public void ResolveSingleUidSelector_ShouldRejectAMalformedExampleSelector(string selector)
    {
        var resolution = DocfxUidSelectors.ResolveSingleUidSelector(selector, Set("Ns.Widget"), None, Set("Ns.Widget#1"));

        Assert.Equal(new UidSelectorResolution(null, null, true, false, "UID_SELECTOR_NOT_FOUND",
            $"Invalid example selector '{selector}'. Expected '<uid>#<positive-ordinal>' (for example 'My.Namespace.MyType#1')."), resolution);
    }

    public static TheoryData<string, string?, string?, bool, string?, string?> UidSelectorCases => new()
    {
        { "   ", null, null, false, "UID_SELECTOR_NOT_FOUND", "Empty --uid selector. Pass an exact DocFX UID or stable example identity (<uid>#<ordinal>)." },
        { "Ns", "Ns", "Ns", true, null, null },
        { "Ns.Widget", "Ns.Widget", "Ns.Widget", false, null, null },
        { "other", "Other", "Other", true, null, null },
        { "NS.WIDGET", "Ns.Widget", "Ns.Widget", false, null, null },
        { "ns.case", null, null, false, "UID_SELECTOR_AMBIGUOUS", "UID selector 'ns.case' matched multiple UIDs differing only by case: Ns.CASE, Ns.Case. Pass an exact case-sensitive UID." },
        { "Ns.Foo", null, null, false, "UID_SELECTOR_AMBIGUOUS", "UID selector 'Ns.Foo' is ambiguous and matched 2 UIDs: Ns.Foo`1, Ns.Foo`2. Pass the exact fully qualified DocFX UID." },
        { "Ns.Single", null, null, false, "UID_SELECTOR_NOT_FOUND", "UID selector 'Ns.Single' did not match any public API UID or authored DocFX overwrite UID. Did you mean exact UID 'Ns.Single`1'?" },
        { "Ns.Missing", null, null, false, "UID_SELECTOR_NOT_FOUND", "UID selector 'Ns.Missing' did not match any public API UID or authored DocFX overwrite UID." },
    };

    [Theory]
    [MemberData(nameof(UidSelectorCases))]
    public void ResolveSingleUidSelector_ShouldResolveUidsExactlyOrFail(string selector, string? canonicalSelector, string? canonicalUid, bool isNamespace, string? errorCode, string? errorMessage)
    {
        var namespaces = Set("Ns", "Other");
        var uids = Set("Ns", "Other", "Ns.Widget", "Ns.Foo`1", "Ns.Foo`2", "Ns.Case", "Ns.CASE", "Ns.Single`1");

        var resolution = DocfxUidSelectors.ResolveSingleUidSelector(selector, uids, namespaces, None);

        Assert.Equal(new UidSelectorResolution(canonicalSelector, canonicalUid, false, isNamespace, errorCode, errorMessage), resolution);
    }

    [Theory]
    [InlineData(12, "N01.Item, N02.Item, N03.Item, N04.Item, N05.Item, N06.Item, N07.Item, N08.Item, N09.Item, N10.Item, ...")]
    [InlineData(10, "N01.Item, N02.Item, N03.Item, N04.Item, N05.Item, N06.Item, N07.Item, N08.Item, N09.Item, N10.Item")]
    public void ResolveSingleUidSelector_ShouldListAtMostTenAmbiguousMatches(int count, string listed)
    {
        var uids = Set(Enumerable.Range(1, count).Select(i => $"N{i:00}.Item").ToArray());

        var resolution = DocfxUidSelectors.ResolveSingleUidSelector("Item", uids, None, None);

        Assert.Equal(new UidSelectorResolution(null, null, false, false, "UID_SELECTOR_AMBIGUOUS",
            $"UID selector 'Item' is ambiguous and matched {count} UIDs: {listed}. Pass the exact fully qualified DocFX UID."), resolution);
    }

    private static HashSet<string> Set(params string[] items) => new(items, StringComparer.Ordinal);
}
