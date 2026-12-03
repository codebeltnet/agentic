#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Agentic.Evals
{
    // Prerequisite readiness for prepared eval packages. Packages contain no SDK project, so process-ownership.ps1
    // compiles this file on the execution host; tooling/ compiles the same file for its deterministic tests.
    public static class EvalReadiness
    {
        private const int DefaultTimeoutMs = 10000;
        private const int BuiltInTimeoutMs = 8000;
        private const int GraceMs = 5000;
        private const int DiagnosticLimit = 2000;
        private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // The probe runs in the shell that the worker will use, so it is written in that shell's language.
        // PowerShell uses the Unix temp API, which reads TMPDIR, and the Windows temp API, which reads TMP/TEMP.
        // All three point to the same directory.
        private const string EnvironmentCheck = @"$expected = @{ ENVIRONMENT_PAIRS }
foreach ($name in $expected.Keys) {
    if ([Environment]::GetEnvironmentVariable($name) -cne $expected[$name]) { throw ""Missing or unexpected environment value: $name"" }
}
foreach ($name in 'OPENAI_API_KEY', 'CODEX_API_KEY', 'ANTHROPIC_API_KEY', 'GH_TOKEN', 'GITHUB_TOKEN', 'CODEX_HOME', 'NODE_PATH') {
    if ([Environment]::GetEnvironmentVariable($name)) { throw ""Unexpected shell variable: $name"" }
}
foreach ($path in ($env:PATH -split [IO.Path]::PathSeparator)) {
    if (-not [IO.Path]::IsPathFullyQualified($path)) { throw ""PATH contains a relative or empty entry: $path"" }
}
if ($IsWindows -and @('.EXE', '.CMD' | Where-Object { $_ -notin ($env:PATHEXT -split ';') }).Count -gt 0) { throw 'PATHEXT cannot discover Windows executables.' }
if ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -ne $env:TEMP) { throw 'OS temporary directory differs from the isolated TEMP path.' }
if (-not [IO.Path]::EndsInDirectorySeparator($env:NUGET_PACKAGES)) { throw 'NUGET_PACKAGES must end with a directory separator for MSBuild SourceRoot compatibility.' }";

        public static string HashTree(string root, string[] excludeSegments)
        {
            if (IsLink(root)) throw new InvalidOperationException("Dependency contains an unsupported link: " + root);
            var entries = new List<string>();
            CollectEntries(root, root, excludeSegments ?? Array.Empty<string>(), entries);
            using (var sha = SHA256.Create())
            {
                // The preparer sorts with Sort-Object, and both sides must produce the same hash.
                var sorted = entries.OrderBy(entry => entry, StringComparer.Create(CultureInfo.CurrentCulture, true));
                return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", sorted))));
            }
        }

        private static void CollectEntries(string root, string directory, string[] excludeSegments, List<string> entries)
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("Dependency contains an unsupported link: " + item.FullName);
                }

                if (item is DirectoryInfo)
                {
                    CollectEntries(root, item.FullName, excludeSegments, entries);
                    continue;
                }

                var relative = Path.GetRelativePath(root, item.FullName).Replace('\\', '/');
                if (relative.Split('/').Any(segment => excludeSegments.Contains(segment, StringComparer.OrdinalIgnoreCase))) continue;
                entries.Add(relative + ":" + HashFile(item.FullName));
            }
        }

        public static void AssertDeclarations(string requirementsJson)
        {
            using (var document = JsonDocument.Parse(requirementsJson)) AssertDeclarations(document.RootElement);
        }

        private static void AssertDeclarations(JsonElement requirements)
        {
            var executables = Strings(requirements, "executables");
            foreach (var name in executables)
            {
                if (!Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._+-]*$") ||
                    Regex.IsMatch(name, @"^(claude|codex|opencode|copilot|gemini)(\.|$)", IgnoreCase))
                {
                    throw new InvalidOperationException($"Invalid prerequisite executable '{name}'. Declare a model-free engineering tool by its application name.");
                }
            }

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "isolated-shell-environment" };
            foreach (var probe in Items(requirements, "probes"))
            {
                var id = Text(probe, "id");
                var command = Strings(probe, "command");
                if (!Regex.IsMatch(id, "^[a-z0-9][a-z0-9-]*$", IgnoreCase) || !ids.Add(id) ||
                    command.Length == 0 || !executables.Contains(command[0], StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Invalid readiness probe '{id}'. Use a unique id and a declared model-free executable.");
                }

                var pattern = Text(probe, "outputPattern");
                if (pattern.Length > 0) _ = new Regex(pattern, RegexOptions.Multiline, TimeSpan.FromSeconds(1));
                var timeoutMs = Timeout(probe);
                if (timeoutMs < 1 || timeoutMs > 90000) throw new InvalidOperationException($"Invalid timeoutMs for readiness probe '{id}'.");
            }
        }

        public static void AssertStagedDependencies(string runRoot, string contractJson)
        {
            using (var document = JsonDocument.Parse(contractJson)) AssertStagedDependencies(runRoot, document.RootElement);
        }

        private static void AssertStagedDependencies(string runRoot, JsonElement contract)
        {
            if (!TryGet(contract, "prerequisites", out var requirements)) return;
            foreach (var relative in new[] { "dependencies", "dependencies/tools", "home", "home/tools", "home/restore-probe" })
            {
                var directory = Path.Combine(runRoot, relative);
                if ((Directory.Exists(directory) || File.Exists(directory)) && IsLink(directory))
                {
                    throw new InvalidOperationException($"Staged prerequisite directory '{relative}' must be an ordinary directory.");
                }
            }

            foreach (var asset in Items(requirements, "stagedHome"))
            {
                var path = Text(asset, "path");
                if (path != "home/tools" && path != "home/restore-probe") throw new InvalidOperationException($"Invalid staged home prerequisite '{path}'.");
                if (!HashMatches(asset, HashTree(Staged(runRoot, path, "staged home prerequisite", true), null)))
                {
                    throw new InvalidOperationException($"Staged home prerequisite hash mismatch: {path}");
                }
            }

            var expected = new HashSet<string>(StringComparer.Ordinal);
            var candidate = Text(contract, "skillDirectory");
            if (candidate.StartsWith("dependencies/", StringComparison.OrdinalIgnoreCase)) expected.Add(candidate);
            foreach (var dependency in Items(requirements, "skills"))
            {
                var path = Text(dependency, "path");
                if (!Regex.IsMatch(path, "^dependencies/[a-z0-9][a-z0-9-]*$", IgnoreCase) ||
                    path.Equals("dependencies/" + Text(contract, "candidateSkillName"), StringComparison.OrdinalIgnoreCase) || !expected.Add(path))
                {
                    throw new InvalidOperationException($"Invalid staged skill prerequisite '{path}'.");
                }

                if (!HashMatches(dependency, HashTree(Staged(runRoot, path, "skill prerequisite", true), null)))
                {
                    throw new InvalidOperationException($"Staged skill prerequisite hash mismatch: {path}");
                }
            }

            var downloads = new HashSet<string>(StringComparer.Ordinal);
            foreach (var asset in Items(requirements, "downloads"))
            {
                var relative = Text(asset, "path");
                if (!Regex.IsMatch(relative, "^dependencies/tools/[a-z0-9][a-z0-9._-]*$", IgnoreCase)) throw new InvalidOperationException($"Invalid staged file prerequisite '{relative}'.");
                var path = Staged(runRoot, relative, "file prerequisite", false);
                if (IsLink(path) || !HashMatches(asset, HashFile(path))) throw new InvalidOperationException($"Staged file prerequisite hash mismatch: {relative}");
                downloads.Add(relative);
            }

            var dependencyRoot = new DirectoryInfo(Path.Combine(runRoot, "dependencies"));
            if (File.Exists(dependencyRoot.FullName)) throw new InvalidOperationException("Undeclared staged dependency 'dependencies'.");
            if (!dependencyRoot.Exists) return;
            foreach (var item in dependencyRoot.EnumerateFileSystemInfos())
            {
                var isTools = item.Name.Equals("tools", StringComparison.OrdinalIgnoreCase);
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || !(item is DirectoryInfo directory) ||
                    (!isTools && !expected.Contains("dependencies/" + item.Name)))
                {
                    throw new InvalidOperationException($"Undeclared staged dependency '{item.Name}'.");
                }

                if (!isTools) continue;
                foreach (var tool in directory.EnumerateFileSystemInfos())
                {
                    if (tool is DirectoryInfo || !downloads.Contains("dependencies/tools/" + tool.Name))
                    {
                        throw new InvalidOperationException($"Undeclared staged tool '{tool.Name}'.");
                    }
                }
            }
        }

        // Returns null when the staged files are intact.
        public static OrderedDictionary FindStagedFailure(string runRoot, string workingDirectory, bool verifyFixture, string fixtureHash, string contractJson)
        {
            try
            {
                using (var document = JsonDocument.Parse(contractJson))
                {
                    if (!TryGet(document.RootElement, "prerequisites", out var requirements)) return null;
                    AssertDeclarations(requirements);
                    AssertStagedDependencies(runRoot, document.RootElement);
                }

                if (verifyFixture && !HashTree(workingDirectory, new[] { ".git" }).Equals(fixtureHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Staged repository fixture hash mismatch: repo/");
                }

                return null;
            }
            catch (Exception exception)
            {
                return new OrderedDictionary
                {
                    { "id", "staged-prerequisites" },
                    { "command", new[] { "Verify staged prerequisites" } },
                    { "exit_code", null },
                    { "transport", "runner-filesystem" },
                    { "status", "infrastructure_blocked" },
                    { "diagnostic", exception.Message },
                    { "remediation", "Prepare a fresh iteration with intact fixtures and declared dependencies." }
                };
            }
        }

        public static List<OrderedDictionary> CreateProbes(string contractJson, IDictionary environment, string visibleRunRoot)
        {
            using (var document = JsonDocument.Parse(contractJson))
            {
                var probes = new List<OrderedDictionary>();
                var pairs = environment.Keys.Cast<object>().Select(key => key.ToString())
                    .Where(key => !key.Equals("PATH", StringComparison.OrdinalIgnoreCase) && !key.Equals("PATHEXT", StringComparison.OrdinalIgnoreCase))
                    .Select(key => "'" + key + "'=" + Quote(Value(environment, key)));
                probes.Add(NewProbe("isolated-shell-environment", EnvironmentCheck.Replace("ENVIRONMENT_PAIRS", string.Join("; ", pairs)),
                    new[] { "pwsh", "-NoProfile", "-NonInteractive", "-Command", "<verify isolated environment>" }, string.Empty, BuiltInTimeoutMs));
                if (!TryGet(document.RootElement, "prerequisites", out var requirements)) return probes;

                AssertDeclarations(requirements);
                var executables = Strings(requirements, "executables");
                foreach (var name in executables)
                {
                    probes.Add(NewProbe("executable:" + name,
                        $"if (-not (Get-Command -Name '{name}' -CommandType Application -ErrorAction SilentlyContinue)) {{ throw \"Executable '{name}' was not found on the isolated PATH.\" }}",
                        new[] { "Get-Command", "-CommandType", "Application", name }, string.Empty, BuiltInTimeoutMs));
                }

                foreach (var probe in Items(requirements, "probes"))
                {
                    probes.Add(NewCommandProbe(Text(probe, "id"), Strings(probe, "command"), Text(probe, "outputPattern"), Timeout(probe), visibleRunRoot));
                }

                foreach (var tool in Items(requirements, "dotnetTools"))
                {
                    var executable = Text(tool, "executable");
                    var version = Text(tool, "requested_version");
                    if (!executables.Contains(executable, StringComparer.OrdinalIgnoreCase) ||
                        !Regex.IsMatch(version, @"^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$"))
                    {
                        throw new InvalidOperationException($"Invalid staged .NET tool prerequisite '{executable}'.");
                    }

                    probes.Add(NewCommandProbe("tool-version:" + executable, new[] { executable, "--version" },
                        "^" + Regex.Escape(version) + @"(?:\+|\s|$)", DefaultTimeoutMs, visibleRunRoot));
                }

                return probes;
            }
        }

        private static OrderedDictionary NewCommandProbe(string id, string[] declared, string pattern, int timeoutMs, string visibleRunRoot)
        {
            var command = declared.Select(argument => argument.Replace("{run}", visibleRunRoot)).ToArray();
            var script = "$ErrorActionPreference = \"Stop\"; $app = Get-Command -CommandType Application " + Quote(command[0]) +
                " | Select-Object -First 1; & $app.Source " + string.Join(" ", command.Skip(1).Select(Quote)) + "; exit $LASTEXITCODE";
            return NewProbe(id, script, command, pattern, timeoutMs);
        }

        private static OrderedDictionary NewProbe(string id, string script, string[] command, string expected, int timeoutMs) =>
            new OrderedDictionary { { "id", id }, { "script", script }, { "command", command }, { "expected", expected }, { "timeoutMs", timeoutMs } };

        // exitCode is null when the probe produced no exit status.
        public static OrderedDictionary Observe(IDictionary probe, object exitCode, string stdout, string stderr, string error, string transport)
        {
            stdout = stdout ?? string.Empty;
            stderr = (stderr ?? string.Empty).Trim();
            var id = Value(probe, "id");
            var expected = Value(probe, "expected");
            var matched = expected.Length == 0 || Regex.IsMatch(stdout, expected, RegexOptions.Multiline, TimeSpan.FromSeconds(1));
            var exitedCleanly = exitCode != null && Convert.ToInt64(exitCode, CultureInfo.InvariantCulture) == 0;
            var passed = exitedCleanly && matched;
            string diagnostic;
            if (exitCode == null)
            {
                diagnostic = stderr.Length > 0 ? stderr : !string.IsNullOrEmpty(error) ? error : "No exit status from " + transport + ".";
            }
            else if (!exitedCleanly)
            {
                diagnostic = stderr.Length > 0 ? stderr : stdout.Trim();
            }
            else
            {
                diagnostic = matched ? stdout.Trim() : "Output did not match " + expected + ". Observed: " + stdout.Trim();
            }

            var remediation = passed ? null
                : id == "isolated-shell-environment" ? "Check isolated PATH, home, and temporary directory configuration on the execution host."
                : "Check the reported command on the execution host and install the required tool or version, or restore the required service.";
            return new OrderedDictionary
            {
                { "id", id },
                { "command", probe["command"] },
                { "exit_code", exitCode },
                { "transport", transport },
                { "status", passed ? "ready" : "infrastructure_blocked" },
                { "diagnostic", diagnostic.Substring(0, Math.Min(diagnostic.Length, DiagnosticLimit)) },
                { "remediation", remediation }
            };
        }

        // Verifies the staged files, then runs the probes in order until one fails or the shared deadline passes.
        // launchPrefix holds the arguments before the shell's own, which is how a sandbox wraps the shell.
        public static List<OrderedDictionary> Run(string contractJson, string runRoot, string workingDirectory, string visibleRunRoot,
            IDictionary environment, IDictionary visibleEnvironment, string fileName, string[] launchPrefix, int budgetMs)
        {
            var clock = Stopwatch.StartNew();
            var observations = new List<OrderedDictionary>();
            var failure = FindStagedFailure(runRoot, workingDirectory, false, null, contractJson);
            if (failure != null)
            {
                observations.Add(failure);
                return observations;
            }

            foreach (var probe in CreateProbes(contractJson, visibleEnvironment, visibleRunRoot))
            {
                var timeoutMs = (int)Math.Min(Math.Max(0, budgetMs - clock.ElapsedMilliseconds), (int)probe["timeoutMs"]);
                int? exitCode = null;
                var stdout = string.Empty;
                string stderr;
                try
                {
                    if (timeoutMs < 1) throw new TimeoutException("The readiness deadline expired before this probe could start.");
                    var arguments = (launchPrefix ?? Array.Empty<string>()).Concat(new[] { "-NoProfile", "-NonInteractive", "-Command", (string)probe["script"] });
                    exitCode = RunProcess(fileName, arguments, workingDirectory, environment, timeoutMs, out stdout, out stderr);
                }
                catch (Exception exception)
                {
                    stderr = exception.Message;
                }

                var observation = Observe(probe, exitCode, stdout, stderr, null, "runner-process");
                observations.Add(observation);
                if ((string)observation["status"] != "ready") break;
            }

            return observations;
        }

        // Returns null on timeout. The process tree does not outlive a timeout; on Windows it never outlives the probe.
        private static int? RunProcess(string fileName, IEnumerable<string> arguments, string workingDirectory, IDictionary environment,
            int timeoutMs, out string stdout, out string stderr)
        {
            var start = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var key in environment.Keys) start.Environment[key.ToString()] = Value(environment, key);

            var clock = Stopwatch.StartNew();
            if (Path.DirectorySeparatorChar == '\\')
            {
                using (var owned = new WindowsOwnedProcess { StartInfo = start })
                {
                    owned.Start();
                    return Complete(owned.StandardInput, owned.StandardOutput, owned.StandardError, owned.WaitForExit, () => owned.ExitCode,
                        timedOut => owned.StopOwnedProcesses(GraceMs), clock, timeoutMs, out stdout, out stderr);
                }
            }

            using (var process = new Process { StartInfo = start })
            {
                process.Start();
                try
                {
                    return Complete(process.StandardInput, process.StandardOutput, process.StandardError, process.WaitForExit, () => process.ExitCode,
                        timedOut =>
                        {
                            if (!timedOut) return;
                            process.Kill(true);
                            if (!process.WaitForExit(GraceMs)) throw new TimeoutException("Process termination grace expired before the probe exited.");
                        }, clock, timeoutMs, out stdout, out stderr);
                }
                catch
                {
                    if (!process.HasExited) process.Kill(true);
                    throw;
                }
            }
        }

        private static int? Complete(StreamWriter input, StreamReader output, StreamReader error, Func<int, bool> waitForExit, Func<int> exitCode,
            Action<bool> stop, Stopwatch clock, int timeoutMs, out string stdout, out string stderr)
        {
            var stdoutPump = new Pump(output.BaseStream);
            var stderrPump = new Pump(error.BaseStream);
            try { input.Close(); } catch (IOException) { }
            var exited = waitForExit((int)Math.Max(0, timeoutMs - clock.ElapsedMilliseconds));
            stop(!exited);
            var drain = Stopwatch.StartNew();
            var drained = stdoutPump.Wait(GraceMs);
            drained &= stderrPump.Wait((int)Math.Max(0, GraceMs - drain.ElapsedMilliseconds));
            stdout = stdoutPump.Text;
            stderr = stderrPump.Text;
            if (!drained) stderr += " A descendant process kept the probe output open.";
            if (exited) return exitCode();
            stderr = $"Probe exceeded its deadline of {timeoutMs} ms. {stderr}";
            return null;
        }

        // Reads one pipe on its own thread, because redirected Windows pipes block the thread that reads them.
        private sealed class Pump
        {
            private readonly MemoryStream buffer = new MemoryStream();
            private readonly Task task;

            public Pump(Stream source)
            {
                task = Task.Factory.StartNew(() => Copy(source), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            public string Text
            {
                get { lock (buffer) return new UTF8Encoding(false).GetString(buffer.ToArray()); }
            }

            public bool Wait(int milliseconds) => task.Wait(milliseconds);

            private void Copy(Stream source)
            {
                var chunk = new byte[8192];
                try
                {
                    int count;
                    while ((count = source.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        lock (buffer) buffer.Write(chunk, 0, count);
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is ObjectDisposedException)
                {
                    // The pipe closed with the process tree; what arrived is the evidence.
                }
            }
        }

        private static string Staged(string runRoot, string relative, string field, bool directory)
        {
            // Callers accept only fixed names or single names after a fixed directory, so the path stays inside the run.
            var path = Path.GetFullPath(Path.Combine(runRoot, relative));
            if (directory ? Directory.Exists(path) : File.Exists(path)) return path;
            throw new InvalidOperationException($"{field} '{relative}' does not exist under '{runRoot}'.");
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static bool HashMatches(JsonElement asset, string actual) => actual.Equals(Text(asset, "sha256"), StringComparison.OrdinalIgnoreCase);

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return Hex(sha.ComputeHash(stream));
            }
        }

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();

        private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

        private static string Value(IDictionary values, object key) =>
            values.Contains(key) ? Convert.ToString(values[key], CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;

        private static bool TryGet(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null)
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        // A single value counts as a list of one, as it does in the PowerShell callers.
        private static JsonElement[] Items(JsonElement element, string name) =>
            !TryGet(element, name, out var value) ? Array.Empty<JsonElement>()
            : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray()
            : new[] { value };

        private static string[] Strings(JsonElement element, string name) => Items(element, name).Select(item => item.ToString()).ToArray();

        private static string Text(JsonElement element, string name) => TryGet(element, name, out var value) ? value.ToString() : string.Empty;

        private static int Timeout(JsonElement probe) =>
            TryGet(probe, "timeoutMs", out var value) ? int.Parse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture) : DefaultTimeoutMs;
    }
}
