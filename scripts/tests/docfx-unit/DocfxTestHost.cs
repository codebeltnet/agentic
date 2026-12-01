using System.Globalization;
using System.Reflection;

// Reflection host shared by the isolated unit suite (docfx-unit-tests.cs) and the real SDK/MSBuild/process
// integration suite (docfx-integration-tests.cs).
internal sealed class DocfxTestHost(Assembly assembly)
{
    public Assembly Assembly { get; } = assembly;
    public int Assertions { get; private set; }
    public int Suites { get; private set; }

    public void RunSuite(string name, Action<DocfxTestHost> action)
    {
        try
        {
            action(this);
            Suites++;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Suite '{name}' failed: {ex.Message}", ex);
        }
    }

    public Type Type(string fullName) => Assembly.GetType(fullName, throwOnError: true)!;

    public Type NestedType(string parentFullName, string nestedName) =>
        Type(parentFullName).GetNestedType(nestedName, BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Nested type '{parentFullName}+{nestedName}' not found.");

    public object New(string fullName, params object?[] args) =>
        Activator.CreateInstance(Type(fullName), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, args, null)
        ?? throw new InvalidOperationException($"Failed to instantiate '{fullName}'.");

    public object New(Type type, params object?[] args) =>
        Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, args, null)
        ?? throw new InvalidOperationException($"Failed to instantiate '{type.FullName}'.");

    public object? InvokeStatic(Type type, string methodName, params object?[] args)
    {
        var candidates = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length)
            .ToArray();
        if (candidates.Length != 1)
        {
            throw new InvalidOperationException($"Expected 1 overload for {type.FullName}.{methodName} with {args.Length} arg(s), found {candidates.Length}.");
        }
        try
        {
            return candidates[0].Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public object? InvokeStatic(Type type, string methodName, Type[] parameterTypes, object?[] args)
    {
        var method = type.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, parameterTypes, null)
            ?? throw new InvalidOperationException($"Method {type.FullName}.{methodName}({string.Join(", ", parameterTypes.Select(t => t.Name))}) not found.");
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public object? InvokeInstance(object target, string methodName, params object?[] args)
    {
        var candidates = target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length)
            .ToArray();
        if (candidates.Length != 1)
        {
            throw new InvalidOperationException($"Expected 1 overload for {target.GetType().FullName}.{methodName} with {args.Length} arg(s), found {candidates.Length}.");
        }
        try
        {
            return candidates[0].Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public T Get<T>(object target, string propertyName)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        return (T)prop.GetValue(target)!;
    }

    public object? GetObj(object target, string propertyName)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        return prop.GetValue(target);
    }

    public void Set(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        prop.SetValue(target, value);
    }

    public void Equal<T>(T expected, T actual, string context)
    {
        Assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{context}: expected '{expected}', got '{actual}'.");
        }
    }

    public void True(bool condition, string context)
    {
        Assertions++;
        if (!condition)
        {
            throw new InvalidOperationException($"{context}: expected true, got false.");
        }
    }

    public void False(bool condition, string context)
    {
        Assertions++;
        if (condition)
        {
            throw new InvalidOperationException($"{context}: expected false, got true.");
        }
    }

    public void Contains(string expected, string actual, string context)
    {
        Assertions++;
        if (!actual.Contains(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{context}: expected '{expected}' in:\n{actual}");
        }
    }

    public string CaptureConsoleOut(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Out;
        try
        {
            Console.SetOut(writer);
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
