using System.Text;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class CiSuiteCommand
{
    public static async Task<int> RunAsync(string root, string name, TextWriter output, string? summaryPath, CancellationToken cancellationToken, ProgressWriter? progress = null)
    {
        progress ??= new ProgressWriter(output, "run-ci-suite", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(name);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => $"running {name}", heartbeatStop.Token);
        try
        {
            var workflow = Path.Combine(root, ".github", "workflows", "validate-skill-templates.yml");
            var entry = name == "windows-process-ownership"
                ? new SuiteEntry(name, "scripts/eval-runners/tests/test-windows-process-ownership.ps1", string.Empty)
                : SuiteMatrix.Load(workflow).SingleOrDefault(item => item.Name == name)
                    ?? throw new ValidationSetupException($"No CI validation suite named '{name}' exists.");
            var log = new StringBuilder();
            var gate = new Lock();
            var outcome = await ChildProcess.RunAsync(entry.CreateRequest(root, "pwsh", TimeSpan.FromMinutes(entry.Suite == "Docfx" ? 15 : 5)),
                (line, _) =>
                {
                    lock (gate)
                    {
                        log.AppendLine(line);
                        output.WriteLine(line);
                    }
                }, onStarted: null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var (verified, details) = SuiteLogVerifier.Verify(entry.Script, log.ToString());
            var exitCode = outcome.TimedOut || !verified ? 1 : outcome.ExitCode ?? 1;
            var terminal = $"Validation suite {entry.Name} finished in {ProgressWriter.FormatElapsed(outcome.Elapsed)} (exit {exitCode}).";
            if (summaryPath is not null)
            {
                await File.AppendAllTextAsync(summaryPath, terminal + Environment.NewLine, cancellationToken).ConfigureAwait(false);
            }

            if (outcome.LingeringProcesses)
            {
                progress.Warning("descendant processes outlived the suite root");
            }

            if (exitCode == 0)
            {
                progress.Complete(terminal);
            }
            else
            {
                var reason = outcome.TimedOut ? "timed out" : string.Join("; ", details);
                progress.Failed(string.IsNullOrEmpty(reason) ? terminal : $"{terminal} {reason}");
            }

            return exitCode;
        }
        catch (Exception exception) when (exception is ValidationSetupException or IOException or UnauthorizedAccessException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellationToken);
        }
    }
}
