// Strict UID and example-ordinal selector resolution: exact, case-insensitive, arity/suffix/simple-name near matches,
// and the unknown/ambiguous diagnostics that keep a scoped run from silently widening or narrowing.
internal static class UidSelectorTests
{
    public static void Run(DocfxTestHost h)
    {
        SplitAritySuffix(h);
        NonExactMatches(h);
        ExampleSelectors(h);
        UidSelectors(h);
    }

    private static HashSet<string> Set(params string[] items) => new(items, StringComparer.Ordinal);

    private static string Resolve(DocfxTestHost h, string selector, HashSet<string> uids, HashSet<string> namespaces, HashSet<string> examples)
    {
        var r = ScopeTarget.Call(h, "ResolveSingleUidSelector", selector, uids, namespaces, examples)!;
        return $"{h.GetObj(r, "CanonicalSelector")}|{h.GetObj(r, "CanonicalUid")}|{h.Get<bool>(r, "IsExampleSelector")}|{h.Get<bool>(r, "IsNamespaceUid")}|{h.GetObj(r, "ErrorCode")}|{h.GetObj(r, "ErrorMessage")}";
    }

    private static void SplitAritySuffix(DocfxTestHost h)
    {
        string Split(string uid) => ScopeTarget.Call(h, "SplitAritySuffix", uid)!.ToString()!;
        h.Equal("(Cuemon.MutableTuple, 1)", Split("Cuemon.MutableTuple`1"), "a trailing `N suffix is the generic arity");
        h.Equal("(Ns.Map, 12)", Split("Ns.Map`12"), "multi-digit arity");
        h.Equal("(Ns.Plain, 0)", Split("Ns.Plain"), "no backtick means arity 0");
        h.Equal("(Ns.Tick`, 0)", Split("Ns.Tick`"), "an empty suffix is not an arity");
        h.Equal("(Ns.Odd`1x, 0)", Split("Ns.Odd`1x"), "a non-digit suffix is not an arity");
    }

    private static void NonExactMatches(DocfxTestHost h)
    {
        string Matches(string selector, params string[] uids) =>
            string.Join(",", (List<string>)ScopeTarget.Call(h, "FindNonExactUidMatches", selector, Set(uids))!);
        h.Equal("Ns.Foo`1,Ns.Foo`2", Matches("ns.foo", "Ns.Foo`1", "Ns.Foo`2", "Ns.Foo", "Ns.Food`1"),
            "arity-stripped base matches ignore case and leave the non-generic and longer names alone");
        h.Equal("A.B.Widget,C.Widget", Matches("Widget", "C.Widget", "A.B.Widget", "Widgets"), "dot-segment suffix matches are ordinal-sorted");
        h.Equal("Ns.B.Widget.Run(System.Int32)", Matches("b.widget.run(system.int32)", "Ns.Widget.Run(System.Int32)", "Ns.B.Widget.Run(System.Int32)"),
            "suffix matching is case-insensitive and segment-bounded");
        h.Equal("Ns.Holder.Run(Ns.Widget)", Matches("Run(Ns.Widget)", "Ns.Holder.Run(Ns.Widget)"), "a method selector matches its declaring-type suffix");
        h.Equal("Ns.Holder.Run(Ns.Widget)", Matches("run(ns.widget)", "Ns.Holder.Run(Ns.Widget)"), "simple-name matching ignores case");
        h.Equal("Ns.Outer`1.Inner", Matches("Inner", "Ns.Outer`1.Inner"), "a nested type of a generic matches by its dot-segment suffix");
        h.Equal("Ns.Box`1.Item", Matches("box", "Ns.Box`1.Item"), "the simple name is taken before the first generic tick, so a nested member matches its generic owner's name");
        h.Equal(string.Empty, Matches("Missing", "Ns.Widget", "Ns.Foo`1"), "nothing matches an unknown name");
    }

    private static void ExampleSelectors(DocfxTestHost h)
    {
        var uids = Set("Ns.Widget", "A.Gadget", "B.Gadget", "X.Lone");
        var examples = Set("Ns.Widget#1", "Ns.Widget#2", "A.Gadget#1", "B.Gadget#1", "Case.a#1", "Case.A#1", "X.Lone#1");
        var none = Set();
        h.Equal("Ns.Widget#2|Ns.Widget|True|False||", Resolve(h, " Ns.Widget # 2 ", uids, none, examples), "an exact example selector is trimmed and accepted");
        h.Equal("Ns.Widget#1|Ns.Widget|True|False||", Resolve(h, "ns.widget#1", uids, none, examples), "a unique case-insensitive example identity is canonicalized");
        h.Equal("||True|False|UID_SELECTOR_AMBIGUOUS|Example selector 'case.a#1' matched multiple example identities: Case.A#1, Case.a#1. Pass an exact case-sensitive <uid>#<ordinal>.",
            Resolve(h, "case.a#1", uids, none, examples), "example identities differing only by case are ambiguous");
        h.Equal("||True|False|UID_SELECTOR_AMBIGUOUS|Example selector 'Gadget#1' matched multiple examples: A.Gadget#1, B.Gadget#1. Pass an exact <uid>#<ordinal>.",
            Resolve(h, "Gadget#1", uids, none, examples), "a short name matching several owners' examples is ambiguous");
        h.Equal("||True|False|UID_SELECTOR_NOT_FOUND|Example selector 'Ns.Widget#3' did not match any in-repository example. Available example identities for 'Ns.Widget': Ns.Widget#1, Ns.Widget#2.",
            Resolve(h, "Ns.Widget#3", uids, none, examples), "an unknown ordinal lists the base UID's examples");
        h.Equal("||True|False|UID_SELECTOR_NOT_FOUND|Example selector 'Lone#1' did not match any in-repository example. Did you mean 'X.Lone#1'?",
            Resolve(h, "Lone#1", uids, none, examples), "a unique near match is suggested, never selected");
        h.Equal("||True|False|UID_SELECTOR_NOT_FOUND|Example selector 'Nope#1' did not match any in-repository example.",
            Resolve(h, "Nope#1", uids, none, examples), "an unknown example selector has no hint");
        foreach (var invalid in new[] { "#1", "Ns.Widget#", "Ns.Widget#x", "Ns.Widget#0", "Ns.Widget#-1", "Ns.Widget#+1" })
        {
            h.Equal($"||True|False|UID_SELECTOR_NOT_FOUND|Invalid example selector '{invalid}'. Expected '<uid>#<positive-ordinal>' (for example 'My.Namespace.MyType#1').",
                Resolve(h, invalid, uids, none, examples), $"malformed example selector '{invalid}'");
        }
    }

    private static void UidSelectors(DocfxTestHost h)
    {
        var namespaces = Set("Ns", "Other");
        var uids = Set("Ns", "Other", "Ns.Widget", "Ns.Foo`1", "Ns.Foo`2", "Ns.Case", "Ns.CASE", "Ns.Single`1");
        var none = Set();
        h.Equal("||False|False|UID_SELECTOR_NOT_FOUND|Empty --uid selector. Pass an exact DocFX UID or stable example identity (<uid>#<ordinal>).",
            Resolve(h, "   ", uids, namespaces, none), "a blank selector is rejected");
        h.Equal("Ns|Ns|False|True||", Resolve(h, "Ns", uids, namespaces, none), "an exact namespace UID");
        h.Equal("Ns.Widget|Ns.Widget|False|False||", Resolve(h, "Ns.Widget", uids, namespaces, none), "an exact type UID");
        h.Equal("Other|Other|False|True||", Resolve(h, "other", uids, namespaces, none), "a unique case-insensitive namespace UID");
        h.Equal("Ns.Widget|Ns.Widget|False|False||", Resolve(h, "NS.WIDGET", uids, namespaces, none), "a unique case-insensitive type UID");
        h.Equal("||False|False|UID_SELECTOR_AMBIGUOUS|UID selector 'ns.case' matched multiple UIDs differing only by case: Ns.CASE, Ns.Case. Pass an exact case-sensitive UID.",
            Resolve(h, "ns.case", uids, namespaces, none), "UIDs differing only by case are ambiguous");
        h.Equal("||False|False|UID_SELECTOR_AMBIGUOUS|UID selector 'Ns.Foo' is ambiguous and matched 2 UIDs: Ns.Foo`1, Ns.Foo`2. Pass the exact fully qualified DocFX UID.",
            Resolve(h, "Ns.Foo", uids, namespaces, none), "an arity-stripped name matching several generic types is ambiguous");
        h.Equal("||False|False|UID_SELECTOR_NOT_FOUND|UID selector 'Ns.Single' did not match any public API UID or authored DocFX overwrite UID. Did you mean exact UID 'Ns.Single`1'?",
            Resolve(h, "Ns.Single", uids, namespaces, none), "a unique near match is suggested, never selected");
        h.Equal("||False|False|UID_SELECTOR_NOT_FOUND|UID selector 'Ns.Missing' did not match any public API UID or authored DocFX overwrite UID.",
            Resolve(h, "Ns.Missing", uids, namespaces, none), "an unknown UID has no suggestion");

        var many = Set(Enumerable.Range(1, 12).Select(i => $"N{i:00}.Item").ToArray());
        h.Equal("||False|False|UID_SELECTOR_AMBIGUOUS|UID selector 'Item' is ambiguous and matched 12 UIDs: N01.Item, N02.Item, N03.Item, N04.Item, N05.Item, N06.Item, N07.Item, N08.Item, N09.Item, N10.Item, .... Pass the exact fully qualified DocFX UID.",
            Resolve(h, "Item", many, none, none), "more than ten ambiguous matches are truncated");
        h.Equal("||False|False|UID_SELECTOR_AMBIGUOUS|UID selector 'Item' is ambiguous and matched 10 UIDs: N01.Item, N02.Item, N03.Item, N04.Item, N05.Item, N06.Item, N07.Item, N08.Item, N09.Item, N10.Item. Pass the exact fully qualified DocFX UID.",
            Resolve(h, "Item", Set(many.Where(u => string.CompareOrdinal(u, "N11") < 0).ToArray()), none, none), "exactly ten ambiguous matches are listed in full");
    }
}
