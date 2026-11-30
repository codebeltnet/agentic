using System.Collections;
using System.Diagnostics;
using System.Reflection;

// Resolves Wave 5 members either from their extracted module or, before extraction, from DocfxValidator.
// The same tests therefore characterize the code before extraction and verify it afterwards.
internal static class RunActionTarget
{
    private static readonly string[] OwnerTypeNames =
    [
        "DocfxProjectInputs",
        "DocfxMsBuildProjectEvaluator",
        "DocfxRunActionDependencies",
        "DocfxRunActionClassifier",
        "DocfxRunActionInventory",
        "DocfxValidator"
    ];

    public static Type Model(DocfxTestHost h, string name) =>
        h.Assembly.GetType(name) ?? h.NestedType("DocfxValidator", name);

    public static MethodInfo Method(DocfxTestHost h, string name, int arity)
    {
        foreach (var ownerName in OwnerTypeNames)
        {
            var owner = h.Assembly.GetType(ownerName);
            var method = owner?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == arity);
            if (method is not null)
            {
                return method;
            }
        }

        throw new InvalidOperationException($"Static method '{name}' with {arity} parameter(s) not found.");
    }

    public static object? Call(DocfxTestHost h, string name, params object?[] args)
    {
        try
        {
            return Method(h, name, args.Length).Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public static object ProjectInfo(DocfxTestHost h, string path, string assemblyName, IEnumerable<string> tfms, bool isTest, string? packageId = null) =>
        h.New(ConsumerApiTestTarget.ProjectInfoType(h), path, assemblyName, tfms.ToList(), isTest, packageId);

    public static IList ProjectInfoList(DocfxTestHost h, params object[] projects)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ConsumerApiTestTarget.ProjectInfoType(h)))!;
        foreach (var p in projects)
        {
            list.Add(p);
        }
        return list;
    }

    // True once MSBuild evaluation receives its process runner instead of calling RunProcess directly.
    public static bool HasInjectedMsBuildRunner(DocfxTestHost h) =>
        Method(h, "EvaluateProjectsWithMsBuild", 4).GetParameters()[3].ParameterType != NestedOrNull(h, "ProcessPermission");

    private static Type? NestedOrNull(DocfxTestHost h, string name) =>
        h.Type("DocfxValidator").GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);

    // Allows or forbids MSBuild evaluation through DocfxValidator's process guard.
    public static void AllowMsBuildEvaluation(DocfxTestHost h, bool allow)
    {
        var validator = h.Type("DocfxValidator");
        var permissionType = NestedOrNull(h, "ProcessPermission")!;
        var setType = typeof(HashSet<>).MakeGenericType(permissionType);
        var set = Activator.CreateInstance(setType)!;
        var add = setType.GetMethod("Add")!;
        add.Invoke(set, [Enum.Parse(permissionType, "Git")]);
        if (allow)
        {
            add.Invoke(set, [Enum.Parse(permissionType, "MsBuildEval")]);
        }
        validator.GetField("_allowedPermissions", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, set);
        validator.GetField("_quietProgress", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, true);
    }

    // Runs `dotnet <arguments>` the way the validator does, for tests that drive the injected runner.
    public static (int ExitCode, string StdOut) RunDotnet(string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        psi.Environment["MSBUILDNOINPROCNODE"] = "1";
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result);
    }

    // Calls EvaluateProjectsWithMsBuild with real MSBuild, before or after the runner was injected.
    public static IDictionary EvaluateWithRealMsBuild(DocfxTestHost h, string root, IReadOnlyList<string> paths, string? framework)
    {
        if (HasInjectedMsBuildRunner(h))
        {
            return EvaluateWithRunner(h, root, paths, framework, RunDotnet);
        }

        AllowMsBuildEvaluation(h, allow: true);
        return (IDictionary)Call(h, "EvaluateProjectsWithMsBuild", root, paths, framework,
            Enum.Parse(NestedOrNull(h, "ProcessPermission")!, "MsBuildEval"))!;
    }

    // Calls EvaluateProjectsWithMsBuild with a process that is refused or fails to start.
    public static IDictionary EvaluateWithRefusedProcess(DocfxTestHost h, string root, IReadOnlyList<string> paths)
    {
        if (HasInjectedMsBuildRunner(h))
        {
            return EvaluateWithRunner(h, root, paths, null, (_, _) => throw new InvalidOperationException("refused"));
        }

        AllowMsBuildEvaluation(h, allow: false);
        return (IDictionary)Call(h, "EvaluateProjectsWithMsBuild", root, paths, null,
            Enum.Parse(NestedOrNull(h, "ProcessPermission")!, "MsBuildEval"))!;
    }

    public static IDictionary EvaluateWithRunner(DocfxTestHost h, string root, IReadOnlyList<string> paths, string? framework,
        Func<string, string, (int ExitCode, string StdOut)> runner)
    {
        var runnerType = Method(h, "EvaluateProjectsWithMsBuild", 4).GetParameters()[3].ParameterType;
        return (IDictionary)Call(h, "EvaluateProjectsWithMsBuild", root, paths, framework, CreateRunner(runnerType, runner))!;
    }

    // Builds the run-action dependency index with real MSBuild, before or after the runner was injected.
    public static object BuildIndex(DocfxTestHost h, string root, IList discoveredProjects, string[] platformAssemblyPaths, string? framework)
    {
        if (!HasInjectedMsBuildRunner(h))
        {
            AllowMsBuildEvaluation(h, allow: true);
            return Call(h, "BuildRunActionDependencyIndex", root, discoveredProjects, platformAssemblyPaths, framework)!;
        }

        var runnerType = Method(h, "BuildRunActionDependencyIndex", 5).GetParameters()[4].ParameterType;
        return Call(h, "BuildRunActionDependencyIndex", root, discoveredProjects, platformAssemblyPaths, framework, CreateRunner(runnerType, RunDotnet))!;
    }

    private static Delegate CreateRunner(Type runnerType, Func<string, string, (int ExitCode, string StdOut)> runner)
    {
        var invoke = runnerType.GetMethod("Invoke")!;
        var resultType = invoke.ReturnType;
        Func<string, string, object> adapter = (arguments, workingDirectory) =>
        {
            var (exitCode, stdout) = runner(arguments, workingDirectory);
            return Activator.CreateInstance(resultType, exitCode, stdout)!;
        };
        var argumentsParam = System.Linq.Expressions.Expression.Parameter(typeof(string), "arguments");
        var workingDirectoryParam = System.Linq.Expressions.Expression.Parameter(typeof(string), "workingDirectory");
        var body = System.Linq.Expressions.Expression.Convert(
            System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(adapter), argumentsParam, workingDirectoryParam),
            resultType);
        return System.Linq.Expressions.Expression.Lambda(runnerType, body, argumentsParam, workingDirectoryParam).Compile();
    }

    public static string[] PlatformAssemblyPaths() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
            .ToArray();

    public static string NewTempRoot(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return Path.GetFullPath(root);
    }

    public static string Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        return path;
    }
}
