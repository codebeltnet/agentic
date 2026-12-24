using System.Diagnostics;

// Executes a scripted sequence in argument order, so tests can produce exact output timing, exit codes and descendants:
//   --stdout <text>   --stderr <text>   --echo-env <name>   --sleep <ms>   --write-pid <path>
//   --wait-file <path> (blocks until the file exists, so a test releases the process instead of sleeping)
//   --wait-gone <dir> (blocks up to 15s while the directory exists)
//   --spawn-sleeper <ms> (detached grandchild that sleeps)
//   --spawn-sleeper-pid <path> <ms> (grandchild that records its PID, inherits stdio pipes and sleeps)
//   --spawn-stream-holder <dir> (grandchild that writes stdout/stderr and holds pipes while directory exists)
//   --echo-stdin (copies standard input to stdout, as UTF-8, until end of input)
//   --exit <code>
//   restore <project> (stands in for `dotnet restore`: logs the project's sorted id=version set to FAKE_DOTNET_LOG and
//                      fails when FAKE_DOTNET_MODE is FailAll, FailPackageVersion with FAKE_DOTNET_FAIL_PKG and
//                      FAKE_DOTNET_FAIL_VER, or FailCombination with FAKE_DOTNET_FAIL_COMBO)
//   Copied to an executable named docker, it stands in for the Docker CLI instead; see FakeDocker.
//   With FAKE_PROCESS_HOLD=<dir> it ignores its arguments and stands in for a program such as dotnet or git; see HeldProgram.
if (Environment.GetEnvironmentVariable("FAKE_PROCESS_HOLD") is { Length: > 0 } hold)
{
    return HeldProgram.Run(hold, args);
}

if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "docker")
{
    return FakeDocker.Run(args);
}

// Packed as Codebelt.Agentic.Cli with this marker, it stands in for another version of the tool; see FakeAgentic.
if (File.Exists(FakeAgentic.Marker))
{
    return FakeAgentic.Run(args);
}

if (args is ["restore", var restoredProject, ..])
{
    return FakeRestore.Run(restoredProject);
}

var exitCode = 0;
for (var i = 0; i < args.Length; i++)
{
    var value = i + 1 < args.Length ? args[i + 1] : string.Empty;
    switch (args[i])
    {
        case "--stdout":
            Console.Out.WriteLine(value);
            Console.Out.Flush();
            i++;
            break;
        case "--stderr":
            Console.Error.WriteLine(value);
            Console.Error.Flush();
            i++;
            break;
        case "--echo-env":
            Console.Out.WriteLine($"ENV={Environment.GetEnvironmentVariable(value)}");
            Console.Out.Flush();
            i++;
            break;
        case "--sleep":
            Thread.Sleep(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
            i++;
            break;
        case "--wait-file":
            while (!File.Exists(value))
            {
                Thread.Sleep(10);
            }

            i++;
            break;
        case "--wait-gone":
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(15) && Directory.Exists(value))
            {
                Thread.Sleep(50);
            }

            i++;
            break;
        case "--write-pid":
            PidFile.Write(value, Environment.ProcessId);
            i++;
            break;
        case "--spawn-sleeper":
            var self = Environment.ProcessPath ?? throw new InvalidOperationException("Process path is unknown.");
            var child = new ProcessStartInfo(self) { UseShellExecute = false };
            child.ArgumentList.Add("--sleep");
            child.ArgumentList.Add(value);
            Process.Start(child)!.Dispose();
            i++;
            break;
        case "--spawn-sleeper-pid":
            var selfPath = Environment.ProcessPath ?? throw new InvalidOperationException("Process path is unknown.");
            var sleepMs = i + 2 < args.Length ? args[i + 2] : "30000";
            var grandchild = new ProcessStartInfo(selfPath) { UseShellExecute = false };
            grandchild.ArgumentList.Add("--sleep");
            grandchild.ArgumentList.Add(sleepMs);
            using (var spawned = Process.Start(grandchild)!)
            {
                PidFile.Write(value, spawned.Id);
            }
            i += 2;
            break;
        case "--spawn-stream-holder":
            var holderExe = Environment.ProcessPath ?? throw new InvalidOperationException("Process path is unknown.");
            var readyFile = Path.Combine(value, "holder-ready.pid");
            var holder = new ProcessStartInfo(holderExe) { UseShellExecute = false };
            holder.ArgumentList.Add("--stdout");
            holder.ArgumentList.Add("descendant-stdout");
            holder.ArgumentList.Add("--stderr");
            holder.ArgumentList.Add("descendant-stderr");
            holder.ArgumentList.Add("--write-pid");
            holder.ArgumentList.Add(readyFile);
            holder.ArgumentList.Add("--wait-gone");
            holder.ArgumentList.Add(value);
            using (var holderProc = Process.Start(holder))
            {
                if (holderProc is null)
                {
                    return 98;
                }
            }
            var readyDeadline = Stopwatch.StartNew();
            while (!File.Exists(readyFile) && readyDeadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(10);
            }
            i++;
            break;
        case "--echo-stdin":
            using (var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false)))
            using (var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)))
            {
                output.Write(input.ReadToEnd());
            }

            break;
        case "--exit":
            exitCode = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            i++;
            break;
        default:
            Console.Error.WriteLine($"Unknown fake-process instruction: {args[i]}");
            return 64;
    }
}

return exitCode;

internal static class PidFile
{
    // Tests poll for the file's existence and then parse it, so it must appear with its content: write a sibling and rename.
    public static void Write(string path, int pid)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Lets a test inspect the program that runs this one: it writes &lt;name&gt;.pid to a directory and fails once that
/// directory contains <c>release</c>. It leaves a server behind, as a build does, which writes server.pid and ends with the
/// directory. Neither outlives a minute.
/// </summary>
internal static class HeldProgram
{
    public static int Run(string directory, string[] args)
    {
        var isServer = args is ["server"];
        if (!isServer && !File.Exists(Path.Combine(directory, "server.pid")))
        {
            // Through the shell, so that the server does not inherit, and hold open, the output of this process.
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "server") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden })!.Dispose();
        }

        PidFile.Write(Path.Combine(directory, (isServer ? "server" : Path.GetFileNameWithoutExtension(Environment.ProcessPath)) + ".pid"), Environment.ProcessId);
        for (var held = Stopwatch.StartNew(); held.Elapsed < TimeSpan.FromMinutes(1) && Directory.Exists(directory);)
        {
            if (!isServer && File.Exists(Path.Combine(directory, "release")))
            {
                break;
            }

            Thread.Sleep(50);
        }

        return 1;
    }
}

internal static class FakeRestore
{
    public static int Run(string project)
    {
        var references = System.Xml.Linq.XDocument.Load(project).Descendants().Where(e => e.Name.LocalName == "PackageReference")
            .Select(e => (Id: e.Attribute("Include")?.Value ?? string.Empty, Version: e.Attribute("Version")?.Value ?? string.Empty))
            .OrderBy(reference => reference.Id, StringComparer.Ordinal)
            .ToList();
        var key = string.Join(';', references.Select(reference => $"{reference.Id}={reference.Version}"));
        if (Environment.GetEnvironmentVariable("FAKE_DOTNET_LOG") is { Length: > 0 } log)
        {
            File.AppendAllText(log, key + Environment.NewLine);
        }

        var failure = Environment.GetEnvironmentVariable("FAKE_DOTNET_MODE") switch
        {
            "FailAll" => "NU_TEST_RESTORE_FAILURE: forced restore failure.",
            "FailPackageVersion" when references.Any(reference => reference.Id == Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_PKG") &&
                                                                 reference.Version == Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_VER")) =>
                "NU_TEST_RESTORE_FAILURE: forced candidate failure.",
            "FailCombination" when key == Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_COMBO") => "NU_TEST_RESTORE_FAILURE: forced combined-package failure.",
            _ => null,
        };
        Console.Out.WriteLine(failure ?? "restore succeeded");
        return failure is null ? 0 : 1;
    }
}

// A daemon that has every image and whose container completes all phases: `run` writes one TRX to the /results mount.
// FAKE_DOCKER_FAILED_TESTS is the number of failing tests, and `rm` fails with FAKE_DOCKER_RM_ERROR when that is set.
internal static class FakeDocker
{
    public static int Run(string[] args)
    {
        switch (args[0])
        {
            case "run":
                var failed = int.Parse(Environment.GetEnvironmentVariable("FAKE_DOCKER_FAILED_TESTS") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
                const string Source = "type=bind,source=";
                const string Target = ",target=/results";
                var results = args.Single(argument => argument.StartsWith(Source, StringComparison.Ordinal) && argument.EndsWith(Target, StringComparison.Ordinal))[Source.Length..^Target.Length];
                File.WriteAllText(Path.Combine(results, "fake.trx"), $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                      <ResultSummary><Counters total="2" passed="{2 - failed}" failed="{failed}" /></ResultSummary>
                    </TestRun>
                    """);
                var test = failed > 0 ? 1 : 0;
                Console.Out.WriteLine($"##RT_PHASE_END:restore:0##\n##RT_PHASE_END:build:0##\n##RT_PHASE_END:test:{test}##");
                return test;
            case "rm" when Environment.GetEnvironmentVariable("FAKE_DOCKER_RM_ERROR") is { Length: > 0 } error:
                Console.Error.WriteLine(error);
                return 1;
            default:
                Console.Out.WriteLine("fake");
                return 0;
        }
    }
}
