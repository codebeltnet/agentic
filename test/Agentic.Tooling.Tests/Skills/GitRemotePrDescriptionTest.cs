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
