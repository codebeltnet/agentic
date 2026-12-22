using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.DotnetNewSlnx;

/// <summary>The <c>restore-missing-shared-assets</c> capability of dotnet-new-app-slnx and dotnet-new-lib-slnx.</summary>
internal static class RestoreMissingSharedAssetsCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Detects missing shared scaffold assets (including dotfiles) and restores them from upstream.
        // Reports status lines on stdout; progress, heartbeats and errors go to stderr.
        const string usage = """
            restore-missing-shared-assets --skill-root <path> [--dry-run] [--max-parallel <1-16>]
                                          [--timeout-seconds <1-300>] [--quiet] [--no-heartbeat]
                                          [--heartbeat-seconds <n>] [--progress-file <path>]
            PowerShell-style names such as -SkillRoot and -DryRun are accepted too.
            Exit codes: 0 restored or nothing missing, 1 missing manifest or upstream failure, 2 usage error.
            """;

        string[] valueOptions = ["skillroot", "maxparallel", "timeoutseconds", .. CommandArguments.ObservabilityValues];
        string[] switchOptions = ["dryrun", .. CommandArguments.ObservabilitySwitches];

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return 0;
        }

        CommandArguments options;
        try
        {
            options = CommandArguments.Parse(args, valueOptions, switchOptions);
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        ProgressWriter? reporter = null;
        try
        {
            // The tool runs from its package, so the assets come from the skill that calls it.
            var skillRoot = Path.GetFullPath(Single("skillroot") ?? throw new UsageException("--skill-root is required: pass the calling skill's directory."));
            var manifestPath = Path.Combine(skillRoot, "assets", "shared.manifest.json");
            var dryRun = options.Has("dryrun");
            var maxParallel = Number("maxparallel", 4, 1, 16);
            var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 30, 1, 300));
            var progressPath = options.ProgressTarget(new ProgressGuardPath("skill assets", Path.Combine(skillRoot, "assets"), ProgressGuard.Tree));
            reporter = ProgressWriter.Begin("restore-missing-shared-assets", $"skillRoot={skillRoot}", progressPath, "dotnet-scaffold:restore-missing-shared-assets",
                options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
            void Downloads(int total, int completed, int failed, int active) => reporter.Count("restoring shared assets",
                new ProgressCounts(total, completed, failed, active, Math.Max(total - completed - failed - active, 0)), $"assets: {completed}/{total} restored, {failed} failed, {active} active");

            if (!File.Exists(manifestPath))
            {
                var message = $"Manifest not found at: {manifestPath}";
                await Console.Error.WriteLineAsync(message);
                reporter.Finish(false, message);
                return 1;
            }

            using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, stop.Token));
            var root = manifestDoc.RootElement;
            var upstream = root.GetProperty("upstream");
            var repoUrl = upstream.GetProperty("repo").GetString() ?? throw new InvalidOperationException("Manifest upstream.repo is missing.");
            var branch = upstream.GetProperty("branch").GetString() ?? throw new InvalidOperationException("Manifest upstream.branch is missing.");
            var remoteRoot = upstream.GetProperty("root").GetString() ?? throw new InvalidOperationException("Manifest upstream.root is missing.");
            var files = root.GetProperty("files").EnumerateArray().Select(item => item.GetString()!).Where(item => !string.IsNullOrWhiteSpace(item)).ToList();

            var localRoot = Path.Combine(skillRoot, "assets", "shared");
            var rawBase = repoUrl.Replace("https://github.com", "https://raw.githubusercontent.com", StringComparison.Ordinal).TrimEnd('/');
            rawBase = $"{rawBase}/{branch}/{remoteRoot.Trim('/')}";

            var missing = new List<string>();
            foreach (var file in files)
            {
                var localPath = Path.Combine(localRoot, file.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(localPath))
                {
                    missing.Add(file);
                }
            }

            if (missing.Count == 0)
            {
                await Console.Out.WriteLineAsync("✅ All shared assets present — nothing to restore.");
                reporter.Finish(true, "all shared assets present");
                return 0;
            }

            await Console.Out.WriteLineAsync($"⚠️  Missing shared assets ({missing.Count}):");
            foreach (var file in missing)
            {
                await Console.Out.WriteLineAsync($"   - {file}");
            }

            if (dryRun)
            {
                await Console.Out.WriteLineAsync();
                await Console.Out.WriteLineAsync("[DryRun] No files downloaded.");
                reporter.Finish(true, $"dry run listed {missing.Count} missing asset(s)");
                return 0;
            }

            await Console.Out.WriteLineAsync();
            await Console.Out.WriteLineAsync($"Restoring from upstream: {repoUrl} (branch: {branch})");

            using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-shared-assets/1.0");

            var outcomes = new (string File, bool Ok, string? Error)[missing.Count];
            var total = missing.Count;
            var completed = 0;
            var failedCount = 0;
            var active = 0;
            Downloads(total, 0, 0, 0);

            using var gate = new SemaphoreSlim(maxParallel, maxParallel);
            var tasks = missing.Select(async (file, index) =>
            {
                await gate.WaitAsync(stop.Token);
                var nowActive = Interlocked.Increment(ref active);
                Downloads(total, Volatile.Read(ref completed), Volatile.Read(ref failedCount), nowActive);
                try
                {
                    var url = $"{rawBase}/{file.TrimStart('/')}";
                    var dest = Path.Combine(localRoot, file.Replace('/', Path.DirectorySeparatorChar));
                    var destDir = Path.GetDirectoryName(dest)!;
                    Directory.CreateDirectory(destDir);

                    var bytes = await DownloadBytesAsync(http, url, timeout, stop.Token);
                    var tempFile = Path.Combine(destDir, $".{Path.GetFileName(dest)}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        await File.WriteAllBytesAsync(tempFile, bytes, stop.Token);
                        File.Move(tempFile, dest, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(tempFile)) File.Delete(tempFile); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            System.Diagnostics.Debug.WriteLine(ex.Message);
                        }
                        throw;
                    }

                    outcomes[index] = (file, true, null);
                    var nowCompleted = Interlocked.Increment(ref completed);
                    nowActive = Interlocked.Decrement(ref active);
                    Downloads(total, nowCompleted, Volatile.Read(ref failedCount), nowActive);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    outcomes[index] = (file, false, exception.Message);
                    var nowFailed = Interlocked.Increment(ref failedCount);
                    nowActive = Interlocked.Decrement(ref active);
                    Downloads(total, Volatile.Read(ref completed), nowFailed, nowActive);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            var restored = new List<string>();
            var failed = new List<string>();
            foreach (var outcome in outcomes)
            {
                if (outcome.Ok)
                {
                    await Console.Out.WriteLineAsync($"  ↓ {outcome.File} ✓");
                    restored.Add(outcome.File);
                }
                else
                {
                    await Console.Out.WriteLineAsync($"  ↓ {outcome.File} ✗ ({outcome.Error})");
                    failed.Add(outcome.File);
                }
            }

            if (restored.Count > 0)
            {
                await Console.Out.WriteLineAsync();
                await Console.Out.WriteLineAsync($"✅ Restored {restored.Count} file(s).");
            }

            if (failed.Count > 0)
            {
                await Console.Out.WriteLineAsync($"❌ Failed to restore {failed.Count} file(s):");
                foreach (var file in failed)
                {
                    await Console.Out.WriteLineAsync($"   - {file}");
                }
                reporter.Finish(false, $"restored {restored.Count}, failed {failed.Count}");
                return 1;
            }

            reporter.Finish(true, $"restored {restored.Count} file(s)");
            return 0;
        }
        catch (UsageException exception)
        {
            reporter?.Finish(false, exception.Message);
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reporter?.Finish(false, "cancelled before it finished");
            return 1;
        }
        catch (Exception exception)
        {
            reporter?.Finish(false, exception.Message);
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
        finally
        {
            reporter?.Dispose();
        }

        static async Task<byte[]> DownloadBytesAsync(HttpClient http, string url, TimeSpan timeout, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s downloading {url}.");
            }
        }

        string? Single(string name) => options.Single(name);

        int Number(string name, int fallback, int minimum, int maximum) => options.Number(name, fallback, minimum, maximum);
    }
}
