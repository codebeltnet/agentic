using System.Xml;
using System.Xml.Linq;
using Agentic.Tooling.Diagnostics;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Finds the tests that a CI host skipped and no CI host ran, from the TRX reports that every test job uploads. Selecting a
/// test class in a job does not show that its tests ran there, so only a recorded outcome counts.
/// </summary>
/// <remarks>
/// A test may skip itself where a platform or a capability is missing, as long as another host runs it. The hosted Windows
/// runner is the only host that can run the Windows tests, so a skip there, for its energy saver, efficiency mode or Windows
/// version, counts like any other: nothing verified the behavior. A developer machine may still skip; this check runs in CI only.
/// </remarks>
internal static class TestExecutionCheck
{
    /// <summary>
    /// The findings for the artifacts that were downloaded to <paramref name="resultsDirectory"/>, one directory each. Every
    /// prefix in <paramref name="artifacts"/> names an artifact that must be there and hold test results, because the skips
    /// of a missing report are unknown.
    /// </summary>
    internal static IReadOnlyList<string> Inspect(string resultsDirectory, IReadOnlyList<string> artifacts, CancellationToken cancellationToken)
    {
        var findings = new List<string>();
        var directories = Directory.Exists(resultsDirectory) ? Directory.GetDirectories(resultsDirectory) : [];
        var reports = new List<ILookup<string, bool>>();
        foreach (var artifact in artifacts)
        {
            var files = directories.Where(directory => Path.GetFileName(directory).StartsWith(artifact, StringComparison.Ordinal))
                .SelectMany(directory => Directory.GetFiles(directory, "*.trx", SearchOption.AllDirectories))
                .ToArray();
            if (files.Length == 0)
            {
                findings.Add($"{artifact}: no test report (*.trx) was downloaded, so its skipped tests are unknown");
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    reports.Add(Read(file));
                }
                catch (Exception exception) when (exception is XmlException or InvalidDataException)
                {
                    findings.Add($"{artifact}: {Path.GetFileName(file)} is not a usable test report: {exception.Message}");
                }
            }
        }

        // xUnit shortens long arguments, so cases of one theory can share a name. One of them that ran must not hide another
        // that did not: a host has to run as many cases of that name as there are.
        findings.AddRange(reports.SelectMany(report => report.Select(test => test.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(name => reports.Max(report => report[name].Count(ran => ran)) < reports.Max(report => report[name].Count()))
            .Select(name => $"{name}: skipped, and no CI job ran it"));
        return findings;
    }

    internal static async Task<int> RunAsync(string resultsDirectory, IReadOnlyList<string> artifacts, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var progress = new ProgressWriter(diagnostics, "verify-test-execution", quiet: false, heartbeats: false, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start($"{artifacts.Count} artifact(s) in {resultsDirectory}");
        IReadOnlyList<string> findings;
        try
        {
            findings = Inspect(resultsDirectory, artifacts, cancellationToken);
            foreach (var finding in findings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await output.WriteLineAsync(finding).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            progress.Failed(exception.Message);
            return 1;
        }

        progress.Finish(findings.Count == 0, findings.Count == 0
            ? "every test that a CI job skipped ran in another"
            : $"{findings.Count} finding(s). Select a platform's test class in the job of that platform in .github/workflows/verify.yml, or provide what the test needs there.");
        return findings.Count == 0 ? 0 : 1;
    }

    /// <summary>For each test name, whether each of its cases ran. An outcome that does not show that counts as a skip.</summary>
    private static ILookup<string, bool> Read(string file)
    {
        using var reader = XmlReader.Create(file);
        var results = XDocument.Load(reader).Descendants().Where(element => element.Name.LocalName == "UnitTestResult")
            .Select(result => (Name: (string?)result.Attribute("testName"), Outcome: (string?)result.Attribute("outcome")))
            .ToArray();
        if (results.Length == 0)
        {
            throw new InvalidDataException("it holds no test results.");
        }

        if (results.Any(result => string.IsNullOrWhiteSpace(result.Name) || string.IsNullOrWhiteSpace(result.Outcome)))
        {
            throw new InvalidDataException("a test result has no name or no outcome.");
        }

        return results.ToLookup(result => result.Name!, result => result.Outcome is "Passed" or "Failed", StringComparer.Ordinal);
    }
}
