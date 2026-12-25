using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>What a description edit may contain, and how the preview shows it: in-process.</summary>
public class GitRemotePrDescriptionTest : Test
{
    private const string Legacy = "See [the parser](diffhunk://#diff-1a2b) first.\n\n## Rollout\n\nDeploy on Tuesday.";

    public GitRemotePrDescriptionTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("moved", "a\nb\nc", "b\nc\na", "-a", "+a")]
    [InlineData("moved under another heading", "# X\nline\n# Y", "# X\n# Y\nline", "-line", "+line")]
    [InlineData("repeated", "a\nb", "a\na\nb", "+a")]
    [InlineData("one of several removed", "a\nx\na\ny\na", "a\nx\ny\na", "-a")]
    [InlineData("replaced", "one\ntwo\nthree", "one\n2\nthree", "-two", "+2")]
    [InlineData("indentation", "a\nb", "a\n    b", "-b", "+    b")]
    [InlineData("trailing spaces", "a\nb", "a  \nb", "-a", "+a··")]
    [InlineData("tab for spaces", "    a", "\ta", "-    a", "+→a")]
    [InlineData("blank line", "a\nb", "a\n\nb", "+")]
    [InlineData("final newline", "a", "a\n", "+")]
    [InlineData("cleared", "a", "", "-a", "+")]
    public void Changes_ShouldShowEveryLineChangeInOrder(string scenario, string current, string proposed, params string[] expected)
    {
        TestOutput.WriteLine(scenario);
        Assert.Equal(expected, Lines(current, proposed).Where(line => line[0] != ' '));
        Assert.Equal(DescriptionChanges.Between(current, proposed).Describe(), DescriptionChanges.Between(current, proposed).Describe());
    }

    [Fact]
    public void Changes_ShouldRebuildTheProposedTextFromAnyEdit()
    {
        // Applying the shown lines to the current text must give the proposed text, or the preview hides something.
        var random = new Random(62);
        for (var round = 0; round < 200; round++)
        {
            string[] current = [.. Enumerable.Range(0, random.Next(1, 7)).Select(_ => "abc"[random.Next(3)].ToString())];
            string[] proposed = [.. Enumerable.Range(0, random.Next(1, 7)).Select(_ => "abc"[random.Next(3)].ToString())];
            var lines = Lines(string.Join('\n', current), string.Join('\n', proposed));
            if (current.SequenceEqual(proposed)) continue;
            Assert.Contains(string.Concat(lines.Where(line => line[0] != '-').Select(line => line[1..])), string.Concat(proposed));
            Assert.Equal(proposed.Length - current.Length, lines.Count(line => line[0] == '+') - lines.Count(line => line[0] == '-'));
        }
    }

    [Fact]
    public void Changes_ShouldGiveContextAndSeparateDistantEdits()
    {
        var current = string.Join('\n', Enumerable.Range(1, 40).Select(line => $"line {line}"));
        var described = DescriptionChanges.Between(current, current.Replace("line 5\n", "five\n").Replace("line 30\n", "thirty\n")).Describe().ToArray();

        Assert.Equal(2, described.Count(line => line.Contains("@@")));
        Assert.Contains(described, line => line.Contains("line 4"));
        Assert.DoesNotContain(described, line => line.Contains("line 20"));
    }

    [Fact]
    public void Changes_ShouldReportLineEndingsApartFromText()
    {
        var described = string.Join('\n', DescriptionChanges.Between("one\r\ntwo\r\nthree", "one\ntoo\nthree").Describe());

        Assert.Equal(["-two", "+too"], Lines("one\r\ntwo\r\nthree", "one\ntoo\nthree").Where(line => line[0] != ' '));
        Assert.Contains("CRLF", described);
        Assert.DoesNotContain('\r', described);
    }

    [Fact]
    public void Changes_ShouldStayCompleteForAnExtremeRewrite()
    {
        var current = string.Join('\n', Enumerable.Range(0, 5000).Select(line => $"old {line}"));
        var proposed = string.Join('\n', Enumerable.Range(0, 5000).Select(line => $"new {line}"));

        Assert.Equal(10_000, Lines(current, proposed).Count(line => line[0] != ' '));
    }

    [Theory]
    [InlineData("Tuesday", "Thursday", "See [the parser](diffhunk://#diff-1a2b) first.\n\n## Rollout\n\nDeploy on Thursday.")]
    [InlineData("\n\n## Rollout\n\nDeploy on Tuesday.", "", "See [the parser](diffhunk://#diff-1a2b) first.")]
    [InlineData("\r\n\r\n## Rollout", "\r\n\r\nNew paragraph.\r\n\r\n## Rollout", "See [the parser](diffhunk://#diff-1a2b) first.\n\nNew paragraph.\n\n## Rollout\n\nDeploy on Tuesday.")]
    public void TargetedEdit_ShouldChangeOnlyTheQuotedTextAroundLegacyContent(string old, string replacement, string expected)
    {
        var (body, replacesAll) = Apply(Legacy, (old, replacement));

        Assert.Equal((expected, false), (body, replacesAll));
        PullRequestRules.AssertBody(Evidence(Legacy), [PullRequestRules.EditDescription], body);
    }

    [Fact]
    public void TargetedEdit_ShouldKeepTheLineEndingsOfTheDescription()
    {
        Assert.Equal("one\r\n\r\n2\r\nand more\r\n\r\nthree", Apply("one\r\n\r\ntwo\r\n\r\nthree", ("one\n\ntwo", "one\n\n2\nand more")).Body);
        Assert.Equal("1\n\ntwo\n\n3", Apply("one\n\ntwo\n\nthree", ("three", "3"), ("one", "1")).Body);
    }

    [Fact]
    public void TargetedEdit_ShouldPreferExactMatchInMixedLineEndingDescriptions()
    {
        const string mixed = "A\nB\n\nA\r\nB";

        // Quoting the exact LF excerpt edits the LF occurrence and preserves the CRLF occurrence byte-for-byte.
        Assert.Equal("A\nC\n\nA\r\nB", Apply(mixed, ("A\nB", "A\nC")).Body);

        // Quoting the exact CRLF excerpt edits the CRLF occurrence and preserves the LF occurrence byte-for-byte.
        Assert.Equal("A\nB\n\nA\r\nC", Apply(mixed, ("A\r\nB", "A\nC")).Body);

        // Both exact excerpts can be edited independently in one changeset when another paragraph remains untouched.
        Assert.Equal("Intro\n\nA\nC\n\nA\r\nD", Apply("Intro\n\n" + mixed, ("A\r\nB", "A\r\nD"), ("A\nB", "A\nC")).Body);

        // Quoting both paragraphs of a two-paragraph mixed-ending description is still rejected as a full replacement.
        Assert.Contains("all 2 paragraphs", Assert.Throws<InvalidOperationException>(() => Apply(mixed, ("A\r\nB", "A\r\nD"), ("A\nB", "A\nC"))).Message);

        // A multiline quote that exists only in an LF region succeeds even when CRLF appears elsewhere in the description.
        Assert.Equal("X\nY\r\nC", Apply("A\nB\r\nC", ("A\nB", "X\nY")).Body);
    }

    [Fact]
    public void TargetedEdit_ShouldRejectDuplicateExactAndAmbiguousNormalizedMatches()
    {
        // Duplicate exact LF and CRLF excerpts are rejected.
        Assert.Contains("more than once", Assert.Throws<InvalidOperationException>(() => Apply("A\nB\n\nA\nB", ("A\nB", "X"))).Message);
        Assert.Contains("more than once", Assert.Throws<InvalidOperationException>(() => Apply("A\r\nB\r\n\r\nA\r\nB", ("A\r\nB", "X"))).Message);

        // When exact text is absent, ambiguous normalized matches across mixed endings are rejected rather than picking one silently.
        const string ambiguous = "A\nB\r\nC\n\nA\r\nB\nC";
        Assert.Contains("more than once", Assert.Throws<InvalidOperationException>(() => Apply(ambiguous, ("A\nB\nC", "X"))).Message);
        Assert.Contains("more than once", Assert.Throws<InvalidOperationException>(() => Apply(ambiguous, ("A\r\nB\r\nC", "X"))).Message);
    }

    [Fact]
    public void TargetedEdit_ShouldRespectSurroundingEndingsAndNotSplitCrlfPairs()
    {
        const string mixed = "first\r\nsecond\r\n\nthird\nfourth\n";

        // Multiline insertion into a CRLF line inherits CRLF while keeping the LF region untouched byte-for-byte.
        Assert.Equal("first\r\n2a\r\n2b\r\n\nthird\nfourth\n", Apply(mixed, ("second", "2a\n2b")).Body);

        // Multiline insertion into an LF line inherits LF while keeping the CRLF region untouched byte-for-byte.
        Assert.Equal("first\r\nsecond\r\n\n3a\n3b\nfourth\n", Apply(mixed, ("third", "3a\r\n3b")).Body);

        // A leading LF quote against a CRLF boundary replaces the full CRLF sequence rather than leaving an orphaned CR.
        Assert.Equal("line1\r\n## Plan\r\n\r\nBody", Apply("line1\r\n## Rollout\r\n\r\nBody", ("\n## Rollout", "\n## Plan")).Body);

        // Overlapping normalized spans are rejected before any write.
        Assert.Contains("overlap", Assert.Throws<InvalidOperationException>(() => Apply("foo\nbar\r\nbaz", ("foo\r\nbar", "X"), ("bar\nbaz", "Y"))).Message);
    }

    [Theory]
    [InlineData("Known issue: teh cache is cold.", "teh", "the", "Known issue: the cache is cold.", false)]
    [InlineData("Known issue: the cache is cold.", "Known issue: the cache is cold.", "The cache is warm.", "The cache is warm.", true)]
    [InlineData("Known issue: the cache is cold.", "Known issue: the cache is cold.", "", "", true)]
    [InlineData("", "", "A first description.", "A first description.", false)]
    public void TargetedEdit_ShouldAcceptAnyChangeOfAtMostOneParagraph(string current, string old, string replacement, string expected, bool replacesAll) =>
        Assert.Equal((expected, replacesAll), Apply(current, (old, replacement)));

    [Fact]
    public void TargetedEdit_ShouldNotReplaceOrClearSeveralParagraphs()
    {
        string Rejected(params (string, string)[] changes) => Assert.Throws<InvalidOperationException>(() => Apply(Legacy, changes)).Message;

        Assert.Contains("all 3 paragraphs", Rejected((Legacy, "An entirely different text.")));
        Assert.Contains("all 3 paragraphs", Rejected((Legacy, string.Empty)));
        Assert.Contains("all 3 paragraphs", Rejected(("See [the parser](diffhunk://#diff-1a2b) first.", "One."), ("## Rollout", "Two."), ("Deploy on Tuesday.", "Three.")));
        Assert.Contains("does not contain", Rejected(("Deploy on Friday.", "Deploy on Thursday.")));
        Assert.Contains("more than once", Rejected(("e", "E")));
        Assert.Contains("overlap", Rejected(("Deploy on", "Ship on"), ("on Tuesday", "on Thursday")));
        Assert.Contains("no old text", Rejected((string.Empty, "Appended.")));
        Assert.Contains("JSON array", Rejected());
        Assert.Contains("JSON array", Assert.Throws<InvalidOperationException>(() => PullRequestRules.ApplyChanges(Legacy, JsonNode.Parse("""[{"old":"Tuesday"}]"""))).Message);
    }

    [Fact]
    public void CompleteDescription_ShouldNotBeEmpty()
    {
        Assert.Contains("nonempty", Assert.Throws<InvalidOperationException>(() => PullRequestRules.AssertBody(Evidence("One paragraph."), [PullRequestRules.EditFullDescription], string.Empty)).Message);
        Assert.Contains("nonempty", Assert.Throws<InvalidOperationException>(() => PullRequestRules.AssertBody(Evidence(null), [], string.Empty)).Message);
    }

    [Theory]
    [InlineData(PullRequestRules.EditDescription, Legacy + "\n\nSee diffhunk://#diff-9f9f too.")]
    [InlineData(PullRequestRules.EditDescription, Legacy + "\n\nSee diffhunk://#diff-1a2b again.")]
    [InlineData(PullRequestRules.EditFullDescription, Legacy)]
    public void Body_ShouldNotGainADiffhunkReference(string edit, string body) =>
        Assert.Contains("diffhunk", Assert.Throws<InvalidOperationException>(() => PullRequestRules.AssertBody(Evidence(Legacy), [edit], body)).Message);

    [Theory]
    [InlineData(null, false, "", null)]
    [InlineData(null, true, "Ask which PR type", null)]
    [InlineData("bug.md", true, "", "bug.md")]
    [InlineData("other.md", true, "no such choice", null)]
    [InlineData("bug.md", false, "no such choice", null)]
    public void Template_ShouldBeNeededOnlyByACompleteDescription(string? chosen, bool isGenerated, string error, string? expected)
    {
        var evidence = new JsonObject { ["template_path"] = null, ["template_candidates"] = new JsonArray("bug.md", "feature.md") };
        if (error.Length == 0) Assert.Equal(expected, PullRequestRules.GetTemplate(evidence, chosen, isGenerated));
        else Assert.Contains(error, Assert.Throws<InvalidOperationException>(() => PullRequestRules.GetTemplate(evidence, chosen, isGenerated)).Message);
    }

    private static (string Body, bool ReplacesAll) Apply(string current, params (string Old, string New)[] changes) =>
        PullRequestRules.ApplyChanges(current, new JsonArray([.. changes.Select(change => (JsonNode)new JsonObject { ["old"] = change.Old, ["new"] = change.New })]));

    private static JsonObject Evidence(string? body) => new()
    {
        ["existing_pr"] = body is null ? null : new JsonObject { ["body"] = body },
        ["files"] = new JsonArray(),
    };

    /// <summary>The shown lines as operation and text, without the Markdown around them.</summary>
    private static string[] Lines(string current, string proposed) =>
        [.. DescriptionChanges.Between(current, proposed).Describe().Where(line => line.StartsWith("    ") && !line.Contains("@@")).Select(line => line[4] + line[6..])];
}
