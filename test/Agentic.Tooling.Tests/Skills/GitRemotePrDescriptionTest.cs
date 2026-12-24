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
    [InlineData("See [the parser](diffhunk://#diff-1a2b) first.\n\n## Rollout\n\nDeploy on Thursday.")]
    [InlineData("See [the parser](diffhunk://#diff-1a2b) first.")]
    [InlineData("## Rollout\n\nDeploy on Tuesday.\n\nSee [the parser](diffhunk://#diff-1a2b) first.")]
    public void TargetedEdit_ShouldAcceptChangesAroundLegacyContent(string body) => PullRequestRules.AssertBody(Evidence(Legacy), [PullRequestRules.EditDescription], body);

    [Fact]
    public void TargetedEdit_ShouldRemoveTheLastParagraphButNotClearADescription()
    {
        PullRequestRules.AssertBody(Evidence("Known issue: the cache is cold."), [PullRequestRules.EditDescription], string.Empty);

        Assert.Contains("clear all 3 paragraphs", Assert.Throws<InvalidOperationException>(() => PullRequestRules.AssertBody(Evidence(Legacy), [PullRequestRules.EditDescription], " \n")).Message);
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

    private static JsonObject Evidence(string? body) => new()
    {
        ["existing_pr"] = body is null ? null : new JsonObject { ["body"] = body },
        ["files"] = new JsonArray(),
    };

    /// <summary>The shown lines as operation and text, without the Markdown around them.</summary>
    private static string[] Lines(string current, string proposed) =>
        [.. DescriptionChanges.Between(current, proposed).Describe().Where(line => line.StartsWith("    ") && !line.Contains("@@")).Select(line => line[4] + line[6..])];
}
