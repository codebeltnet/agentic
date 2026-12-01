using System.Collections;
using System.Globalization;
using System.Reflection;

// Drives Wave 7C process execution either through the extracted per-run DocfxProcessRunner or, before extraction,
// through DocfxValidator's process statics. The same tests characterize the code before extraction and verify it after.
internal sealed class ProcessUnderTest
{
    private static readonly string[] OwnerTypeNames = ["DocfxProcessRunner", "DocfxExecutionSettings", "DocfxValidator"];
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly DocfxTestHost _h;
    private readonly object? _runner;

    private ProcessUnderTest(DocfxTestHost h, object? runner)
    {
        _h = h;
        _runner = runner;
    }

    public static bool Extracted(DocfxTestHost h) => h.Assembly.GetType("DocfxProcessRunner") is not null;

    public static Type Model(DocfxTestHost h, string name) =>
        h.Assembly.GetType(name) ?? h.NestedType("DocfxValidator", name);

    public static object Permission(DocfxTestHost h, string name) => Enum.Parse(Model(h, "ProcessPermission"), name);

    public static object? CallStatic(DocfxTestHost h, string name, params object?[] args)
    {
        foreach (var ownerName in OwnerTypeNames)
        {
            var method = h.Assembly.GetType(ownerName)?.GetMethods(AnyStatic)
                .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
            if (method is not null)
            {
                return Invoke(method, null, args);
            }
        }

        throw new InvalidOperationException($"Static process helper '{name}' with {args.Length} parameter(s) not found.");
    }

    // A runner that allows exactly the named permissions.
    public static ProcessUnderTest Create(DocfxTestHost h, string[] permissions, TimeSpan timeout, bool quiet)
    {
        var permissionType = Model(h, "ProcessPermission");
        var set = (IEnumerable)Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(permissionType))!;
        var add = set.GetType().GetMethod("Add")!;
        foreach (var permission in permissions)
        {
            add.Invoke(set, [Enum.Parse(permissionType, permission)]);
        }

        if (Extracted(h))
        {
            return new ProcessUnderTest(h, h.New("DocfxProcessRunner", set, timeout, quiet));
        }

        var validator = h.Type("DocfxValidator");
        validator.GetField("_allowedPermissions", AnyStatic)!.SetValue(null, set);
        validator.GetField("_processTimeout", AnyStatic)!.SetValue(null, timeout);
        validator.GetField("_quietProgress", AnyStatic)!.SetValue(null, quiet);
        ResetLegacyCounts(h);
        return new ProcessUnderTest(h, null);
    }

    // The runner a command configures from its parsed options (process guard + quiet progress + timeout).
    public static ProcessUnderTest ForOptions(DocfxTestHost h, object options, TimeSpan timeout)
    {
        if (Extracted(h))
        {
            return new ProcessUnderTest(h, CallStatic(h, "ForOptions", options, timeout));
        }

        var validator = h.Type("DocfxValidator");
        validator.GetField("_processTimeout", AnyStatic)!.SetValue(null, timeout);
        validator.GetField("_quietProgress", AnyStatic)!.SetValue(null, h.Get<bool>(options, "QuietProgress"));
        CallStatic(h, "ConfigureProcessGuard", options);
        return new ProcessUnderTest(h, null);
    }

    private static void ResetLegacyCounts(DocfxTestHost h)
    {
        var counts = (Dictionary<string, int>)h.Type("DocfxValidator").GetField("ProcessCounts", AnyStatic)!.GetValue(null)!;
        foreach (var key in counts.Keys.ToList())
        {
            counts[key] = 0;
        }
    }

    public object Progress(string phase, string detail) => _h.New(Model(_h, "ProcessProgress"), phase, detail);

    public (int ExitCode, string StdOut, string StdErr) Run(string fileName, string arguments, string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null, string permission = "NoBuild",
        CancellationToken cancellationToken = default, object? progress = null)
    {
        object?[] args = [fileName, arguments, workingDirectory, environment, Permission(_h, permission), cancellationToken, progress];
        var result = _runner is null
            ? CallStatic(_h, "RunProcess", args)!
            : Invoke(_runner.GetType().GetMethod("Run", AnyInstance)!, _runner, args)!;
        return (_h.Get<int>(result, "ExitCode"), _h.Get<string>(result, "StdOut"), _h.Get<string>(result, "StdErr"));
    }

    public (int ExitCode, string StdOut) RunMsBuild(string arguments, string workingDirectory)
    {
        var result = _runner is null
            ? CallStatic(_h, "RunMsBuild", arguments, workingDirectory)!
            : Invoke(_runner.GetType().GetMethod("RunMsBuild", AnyInstance)!, _runner, [arguments, workingDirectory])!;
        return (_h.Get<int>(result, "ExitCode"), _h.Get<string>(result, "StdOut"));
    }

    public Dictionary<string, int> Counts() => (Dictionary<string, int>)(_runner is null
        ? CallStatic(_h, "SnapshotProcessCounts")!
        : Invoke(_runner.GetType().GetMethod("SnapshotCounts", AnyInstance)!, _runner, [])!);

    public void WriteProgress(string state, object progress, int processId, TimeSpan elapsed, TimeSpan idle, string? status)
    {
        object?[] args = [state, progress, processId, elapsed, idle, status];
        if (_runner is null)
        {
            CallStatic(_h, "WriteProcessProgress", args);
        }
        else
        {
            Invoke(_runner.GetType().GetMethod("WriteProcessProgress", AnyInstance)!, _runner, args);
        }
    }

    private static object? Invoke(MethodInfo method, object? target, object?[] args)
    {
        try
        {
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public static string CaptureConsoleError(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Error;
        try
        {
            Console.SetError(TextWriter.Synchronized(writer));
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetError(original);
        }
    }

    public static object ParseOptions(DocfxTestHost h, params string[] cliArgs)
    {
        var tryParse = h.Type("DocfxCliOptions").GetMethod("TryParse", AnyStatic)!;
        var invokeArgs = new object?[] { cliArgs, null, null, null };
        if (!(bool)tryParse.Invoke(null, invokeArgs)!)
        {
            throw new InvalidOperationException($"Options did not parse: {invokeArgs[2]}");
        }

        return invokeArgs[1]!;
    }
}
