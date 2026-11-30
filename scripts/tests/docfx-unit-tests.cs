#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include docfx-unit/ApiNamingAndYamlTests.cs
#:include docfx-unit/BehavioralEvidenceTests.cs
#:include docfx-unit/BehavioralInventoryTests.cs
#:include docfx-unit/BehavioralLedgerTests.cs
#:include docfx-unit/CliOptionsTests.cs
#:include docfx-unit/CompletionAndAssessmentQueueTests.cs
#:include docfx-unit/ConsumerApiClassifierTests.cs
#:include docfx-unit/ConsumerApiDiscoveryTests.cs
#:include docfx-unit/ConsumerApiInvocationAnalysisTests.cs
#:include docfx-unit/ConsumerApiModelsTests.cs
#:include docfx-unit/ConsumerApiTestSupport.cs
#:include docfx-unit/DocfxConfigLayoutTests.cs
#:include docfx-unit/ExampleQualityValidationTests.cs
#:include docfx-unit/MarkdownParsingTests.cs
#:include docfx-unit/MsBuildProjectEvaluationTests.cs
#:include docfx-unit/NamespaceAndXrefValidationTests.cs
#:include docfx-unit/ProjectInputsTests.cs
#:include docfx-unit/ReportModelsTests.cs
#:include docfx-unit/RunActionClassificationTests.cs
#:include docfx-unit/RunActionDependenciesTests.cs
#:include docfx-unit/RunActionInventoryTests.cs
#:include docfx-unit/RunActionTestSupport.cs
#:include docfx-unit/GenericArityFamilyTests.cs
#:include docfx-unit/ProjectPacketTests.cs
#:include docfx-unit/ScopePlanTests.cs
#:include docfx-unit/ScopeReportingTests.cs
#:include docfx-unit/ScopeResolutionTests.cs
#:include docfx-unit/ScopeTestSupport.cs
#:include docfx-unit/SymbolOwnershipTests.cs
#:include docfx-unit/UidSelectorTests.cs

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var host = new DocfxTestHost(app);

host.RunSuite("ReportModels", ReportModelsTests.Run);
host.RunSuite("CliOptions", CliOptionsTests.Run);
host.RunSuite("CompletionAndAssessmentQueue", CompletionAndAssessmentQueueTests.Run);
host.RunSuite("MarkdownParsing", MarkdownParsingTests.Run);
host.RunSuite("ApiNamingAndYaml", ApiNamingAndYamlTests.Run);
host.RunSuite("DocfxConfigLayout", DocfxConfigLayoutTests.Run);
host.RunSuite("NamespaceAndXrefValidation", NamespaceAndXrefValidationTests.Run);
host.RunSuite("ExampleQualityValidation", ExampleQualityValidationTests.Run);
host.RunSuite("BehavioralEvidence", BehavioralEvidenceTests.Run);
host.RunSuite("BehavioralInventory", BehavioralInventoryTests.Run);
host.RunSuite("BehavioralLedger", BehavioralLedgerTests.Run);
host.RunSuite("ConsumerApiModels", ConsumerApiModelsTests.Run);
host.RunSuite("ConsumerApiClassifier", ConsumerApiClassifierTests.Run);
host.RunSuite("ConsumerApiDiscovery", ConsumerApiDiscoveryTests.Run);
host.RunSuite("ConsumerApiInvocationAnalysis", ConsumerApiInvocationAnalysisTests.Run);
host.RunSuite("ProjectInputs", ProjectInputsTests.Run);
host.RunSuite("RunActionClassification", RunActionClassificationTests.Run);
host.RunSuite("RunActionDependencies", RunActionDependenciesTests.Run);
host.RunSuite("MsBuildProjectEvaluation", MsBuildProjectEvaluationTests.Run);
host.RunSuite("RunActionInventory", RunActionInventoryTests.Run);
host.RunSuite("UidSelectors", UidSelectorTests.Run);
host.RunSuite("ScopePlan", ScopePlanTests.Run);
host.RunSuite("ProjectPackets", ProjectPacketTests.Run);
host.RunSuite("ScopeResolution", ScopeResolutionTests.Run);
host.RunSuite("GenericArityFamilies", GenericArityFamilyTests.Run);
host.RunSuite("SymbolOwnership", SymbolOwnershipTests.Run);
host.RunSuite("ScopeReporting", ScopeReportingTests.Run);

Console.WriteLine($"DocFX unit tests passed ({host.Assertions} assertions across {host.Suites} suite(s)).");
return 0;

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
