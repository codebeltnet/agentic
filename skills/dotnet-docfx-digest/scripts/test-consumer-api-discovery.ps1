param(
    [string]$ValidatorPath = (Join-Path $PSScriptRoot 'docfx.cs'),
    [string]$AgentsPath = (Join-Path $PSScriptRoot 'agents.cs'),
    [string]$GeneratorPath = (Join-Path $PSScriptRoot 'generate-run-actions.ps1')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('dotnet-docfx-consumer-api-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

$fileBasedAppHelper = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path 'scripts/file-based-app.ps1'
if (Test-Path -LiteralPath $fileBasedAppHelper -PathType Leaf) {
    . $fileBasedAppHelper
} else {
    function Get-FileBasedAppCommand { param([string]$SourcePath) [pscustomobject]@{ Executable = 'dotnet'; ArgumentPrefix = @('run', '--file', $SourcePath, '--'); Mode = 'dotnet-run'; Assembly = $null } }
}
$validatorApp = Get-FileBasedAppCommand -SourcePath $ValidatorPath
$agentsApp = Get-FileBasedAppCommand -SourcePath $AgentsPath
$hasDocfxCli = $null -ne (Get-Command docfx -ErrorAction SilentlyContinue)

function Write-Utf8File {
    param([string]$Path, [string]$Content)
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Invoke-DocfxValidator {
    param(
        [string]$RepoRoot,
        [string[]]$ExtraArgs = @()
    )

    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $validatorApp.Executable @($validatorApp.ArgumentPrefix + @('--repo-root', $RepoRoot, '--json', '--quiet') + $ExtraArgs) 2>$null
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }

    $text = ($output -join "`n")
    $start = $text.IndexOf('{')
    if ($start -lt 0) { throw "DocFX validator returned no JSON document (exit=$exitCode). Output: $text" }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Report = ($text.Substring($start) | ConvertFrom-Json)
    }
}

function Invoke-RunActionInventory {
    param(
        [string]$RepoRoot,
        [string[]]$ExtraArgs = @()
    )

    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $validatorApp.Executable @($validatorApp.ArgumentPrefix + @('--repo-root', $RepoRoot, '--run-action-inventory') + $ExtraArgs) 2>$null
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }

    $text = ($output -join "`n")
    $start = $text.IndexOf('{')
    if ($start -lt 0) { throw "Run-action inventory returned no JSON document (exit=$exitCode). Output: $text" }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Inventory = ($text.Substring($start) | ConvertFrom-Json)
    }
}

function Assert-CodePresent {
    param([object]$Report, [string]$Code, [string]$Context = '')
    if (-not @($Report.errors | Where-Object code -eq $Code)) {
        $codes = (@($Report.errors | ForEach-Object code | Sort-Object -Unique) -join ', ')
        throw "Expected diagnostic '$Code' $Context; actual error codes: [$codes]"
    }
}

function Assert-CodeAbsent {
    param([object]$Report, [string]$Code, [string]$Context = '')
    $matches = @($Report.errors | Where-Object code -eq $Code)
    if ($matches.Count -gt 0) {
        throw "Unexpected diagnostic '$Code' $Context; details: $($matches | ConvertTo-Json -Compress -Depth 4)"
    }
}

function Save-LedgerJson {
    param([string]$Path, [object]$Ledger)
    Write-Utf8File $Path ($Ledger | ConvertTo-Json -Depth 20)
}

try {
    # =========================================================================
    # PART 1 & 2 & 3: Cuemon-shaped multi-project consumer API discovery,
    # indirect target usage, public factories, unrelated same-name rejection,
    # companion packages (in & outside docfx.json), placeholder preservation,
    # and behavioral ledger candidate assessment.
    # =========================================================================
    $repo = Join-Path $workRoot 'consumer-api-repo'
    $ledgerDir = Join-Path $workRoot 'ledgers'
    New-Item -ItemType Directory -Path $repo, $ledgerDir -Force | Out-Null

    Write-Utf8File "$repo/Directory.Packages.props" @'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
</Project>
'@

    # Project 1: Demo.AspNetCore (owns IServerTiming, ServerTiming, ServerTimingOptions, ServerTimingMiddleware)
    Write-Utf8File "$repo/src/Demo.AspNetCore/Demo.AspNetCore.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.AspNetCore/Diagnostics/ServerTiming.cs" @'
using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Demo.AspNetCore.Diagnostics;

/// <summary>Represents a Server-Timing service.</summary>
public interface IServerTiming
{
    /// <summary>Adds a timing metric.</summary>
    IServerTiming AddServerTiming(string name, TimeSpan duration);
    /// <summary>Gets recorded metrics.</summary>
    IReadOnlyList<string> Metrics { get; }
}

/// <summary>Default Server-Timing implementation.</summary>
public sealed class ServerTiming : IServerTiming
{
    private readonly List<string> _metrics = new();
    /// <summary>Gets the HTTP header name.</summary>
    public const string HeaderName = "Server-Timing";
    /// <inheritdoc />
    public IReadOnlyList<string> Metrics => _metrics;
    /// <inheritdoc />
    public IServerTiming AddServerTiming(string name, TimeSpan duration)
    {
        _metrics.Add($"{name};dur={duration.TotalMilliseconds:F1}");
        return this;
    }
}

/// <summary>Options for Server-Timing profiling.</summary>
public sealed class ServerTimingOptions
{
    /// <summary>Gets or sets whether profiling is enabled.</summary>
    public bool UseTimeMeasureProfiler { get; set; }
}

/// <summary>Middleware that writes Server-Timing headers.</summary>
public sealed class ServerTimingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ServerTimingOptions _options;
    /// <summary>Initializes the middleware.</summary>
    public ServerTimingMiddleware(RequestDelegate next, IOptions<ServerTimingOptions> options)
    {
        _next = next;
        _options = options.Value;
    }
    /// <summary>Invokes the middleware.</summary>
    public System.Threading.Tasks.Task InvokeAsync(HttpContext context) => _next(context);
}
'@

    # Project 2: Demo.AspNetCore.Mvc (owns ServerTimingFilter, ServerTimingAttribute, AuditFilter, Widget, WidgetFactory)
    Write-Utf8File "$repo/src/Demo.AspNetCore.Mvc/Demo.AspNetCore.Mvc.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Demo.AspNetCore\Demo.AspNetCore.csproj" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs" @'
using System;
using Demo.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Demo.AspNetCore.Mvc.Filters.Diagnostics;

/// <summary>Base configurable filter.</summary>
public abstract class ConfigurableActionFilter<TOptions> : IActionFilter where TOptions : class, new()
{
    /// <summary>Initializes the base filter.</summary>
    protected ConfigurableActionFilter(IOptions<TOptions> setup) => Options = setup.Value;
    /// <summary>Gets configured options.</summary>
    protected TOptions Options { get; }
    /// <inheritdoc />
    public virtual void OnActionExecuting(ActionExecutingContext context) { }
    /// <inheritdoc />
    public virtual void OnActionExecuted(ActionExecutedContext context) { }
}

/// <summary>A filter that records action timing into Server-Timing headers.</summary>
public class ServerTimingFilter : ConfigurableActionFilter<ServerTimingOptions>
{
    private readonly ILogger<ServerTimingFilter> _logger;
    /// <summary>Initializes a new instance.</summary>
    public ServerTimingFilter(IOptions<ServerTimingOptions> setup, ILogger<ServerTimingFilter> logger) : base(setup)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public override void OnActionExecuted(ActionExecutedContext context)
    {
        var serverTiming = context.HttpContext.RequestServices.GetRequiredService<IServerTiming>();
        if (Options.UseTimeMeasureProfiler)
        {
            serverTiming.AddServerTiming("action", TimeSpan.FromMilliseconds(5));
        }
        _logger.LogDebug("Metrics: {Count}", serverTiming.Metrics.Count);
    }
}

/// <summary>Attribute factory creating ServerTimingFilter.</summary>
public sealed class ServerTimingAttribute : ActionFilterAttribute, IFilterFactory
{
    /// <inheritdoc />
    public bool IsReusable => false;
    /// <inheritdoc />
    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider)
    {
        var logger = serviceProvider.GetRequiredService<ILogger<ServerTimingFilter>>();
        return new ServerTimingFilter(Options.Create(new ServerTimingOptions { UseTimeMeasureProfiler = true }), logger);
    }
}
'@
    Write-Utf8File "$repo/src/Demo.AspNetCore.Mvc/Filters/AuditFilter.cs" @'
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Demo.AspNetCore.Mvc.Filters;

/// <summary>Descriptor wrapping a filter type.</summary>
public sealed class FilterDescriptor
{
    /// <summary>Initializes a descriptor.</summary>
    public FilterDescriptor(Type filterType) => FilterType = filterType;
    /// <summary>Gets the filter type.</summary>
    public Type FilterType { get; }
}

/// <summary>Simple filter registry.</summary>
public sealed class FilterRegistry
{
    private readonly List<string> _entries = new();
    /// <summary>Gets registered entries.</summary>
    public IReadOnlyList<string> Entries => _entries;
    /// <summary>Adds a filter by generic type.</summary>
    public FilterRegistry Add<TFilter>() { _entries.Add(typeof(TFilter).Name); return this; }
    /// <summary>Adds a filter by runtime type.</summary>
    public FilterRegistry Add(Type filterType) { _entries.Add(filterType.Name); return this; }
    /// <summary>Adds a filter instance.</summary>
    public FilterRegistry Add(object instance) { _entries.Add(instance.GetType().Name); return this; }
    /// <summary>Adds a filter descriptor.</summary>
    public FilterRegistry Add(FilterDescriptor descriptor) { _entries.Add(descriptor.FilterType.Name); return this; }
}

/// <summary>Audit filter demonstrating direct registration patterns.</summary>
public sealed class AuditFilter
{
    /// <summary>Gets the audit tag.</summary>
    public string Tag => "audit";
}

/// <summary>Direct registration extensions for AuditFilter.</summary>
public static class AuditFilterExtensions
{
    /// <summary>Registers AuditFilter via generic Add.</summary>
    public static FilterRegistry AddAuditFilter(this FilterRegistry registry) => registry.Add<AuditFilter>();
    /// <summary>Registers AuditFilter via typeof.</summary>
    public static FilterRegistry AddAuditByTypeOf(this FilterRegistry registry) => registry.Add(typeof(AuditFilter));
    /// <summary>Registers AuditFilter via descriptor.</summary>
    public static FilterRegistry AddAuditByDescriptor(this FilterRegistry registry) => registry.Add(new FilterDescriptor(typeof(AuditFilter)));
    /// <summary>Registers AuditFilter via instance creation.</summary>
    public static FilterRegistry AddAuditByNew(this FilterRegistry registry) => registry.Add(new AuditFilter());
    /// <summary>Registers AuditFilter via private helper delegation.</summary>
    public static FilterRegistry AddAuditDelegated(this FilterRegistry registry) => AddAuditCore(registry);
    private static FilterRegistry AddAuditCore(FilterRegistry registry) => registry.Add<AuditFilter>();

    // Negative controls: must NOT be discovered as consumer APIs for AuditFilter.
    /// <summary>Metadata-only inspection of AuditFilter.</summary>
    public static string MetadataOnlyTypeOf() => typeof(AuditFilter).Name;
    /// <summary>Throw-only stub.</summary>
    public static AuditFilter ThrowOnlyFactory() => throw new NotImplementedException();
    /// <summary>Default-null stub.</summary>
    public static AuditFilter DefaultNullFactory() => default!;
    /// <summary>Logger helper (ILogger of AuditFilter must not count as registering AuditFilter).</summary>
    public static ILogger LogHelper(ILoggerFactory factory) => factory.CreateLogger<AuditFilter>();
}
'@
    Write-Utf8File "$repo/src/Demo.AspNetCore.Mvc/Widgets/Widget.cs" @'
using System;
using System.Threading.Tasks;

namespace Demo.AspNetCore.Mvc.Widgets;

/// <summary>Widget kind enum (enums must be skipped cleanly by consumer API discovery).</summary>
public enum WidgetKind { Standard, Premium }

/// <summary>Represents a configurable widget.</summary>
public class Widget
{
    /// <summary>Initializes a widget.</summary>
    public Widget(string name) => Name = name;
    /// <summary>Gets the widget name.</summary>
    public string Name { get; }
}

/// <summary>Subclass whose fluent method returns base Widget (must NOT be classified as a consumer factory).</summary>
public sealed class SpecialWidget : Widget
{
    /// <summary>Initializes a special widget.</summary>
    public SpecialWidget(string name) : base(name) { }
    /// <summary>Fluent instance method returning this as Widget.</summary>
    public Widget AsBaseWidget() => this;
}

/// <summary>Custom exception whose throw-site must NOT be classified as a consumer factory.</summary>
public sealed class WidgetException : Exception
{
    /// <summary>Initializes a widget exception.</summary>
    public WidgetException(string message) : base(message) { }
}

/// <summary>Guard helper throwing WidgetException (must NOT count as constructing WidgetException as a consumer API).</summary>
public static class WidgetGuard
{
    /// <summary>Throws WidgetException when invalid.</summary>
    public static void Ensure(bool ok)
    {
        if (!ok) { throw new WidgetException("invalid"); }
    }
}

/// <summary>Public factory for creating Widget instances.</summary>
public static class WidgetFactory
{
    /// <summary>Creates a named widget.</summary>
    public static Widget Create(string name) => new Widget(name);
    /// <summary>Creates a named widget through an internal helper (internal helper must stay hidden).</summary>
    public static Widget CreateViaInternal(string name) => CreateCore(name);
    internal static Widget CreateCore(string name) => new Widget(name);
    /// <summary>Creates a named widget asynchronously.</summary>
    public static Task<Widget> CreateAsync(string name) => Task.FromResult(new Widget(name));
}

/// <summary>Public builder for Widget instances.</summary>
public sealed class WidgetBuilder
{
    private string _name = "default";
    /// <summary>Sets the widget name.</summary>
    public WidgetBuilder WithName(string name) { _name = name; return this; }
    /// <summary>Builds the widget.</summary>
    public Widget Build() => new Widget(_name);
}

/// <summary>Instance-receiver extensions on Widget (must NOT be treated as a construction/registration entry point).</summary>
public static class WidgetExtensions
{
    /// <summary>Returns a normalized copy of an existing widget.</summary>
    public static Widget Normalize(this Widget widget) => new Widget(widget.Name.Trim());
}

/// <summary>Single-type-parameter pipeline anchor.</summary>
public sealed class Pipeline<T>
{
    /// <summary>Initializes a pipeline.</summary>
    public Pipeline(T seed) => Seed = seed;
    /// <summary>Gets the seed.</summary>
    public T Seed { get; }
}

/// <summary>Two-type-parameter pipeline sibling covered by the generic-arity family anchor.</summary>
public sealed class Pipeline<T1, T2>
{
    /// <summary>Initializes a two-stage pipeline.</summary>
    public Pipeline(T1 first, T2 second) { First = first; Second = second; }
    /// <summary>Gets the first value.</summary>
    public T1 First { get; }
    /// <summary>Gets the second value.</summary>
    public T2 Second { get; }
}

/// <summary>Public generic factory for Pipeline instances.</summary>
public static class PipelineFactory
{
    /// <summary>Creates a single-stage pipeline.</summary>
    public static Pipeline<T> Create<T>(T seed) => new Pipeline<T>(seed);
}
'@

    # Non-packable sibling reverse-dependent project under src/ (must NOT leak candidates into public discovery)
    Write-Utf8File "$repo/src/Demo.InternalApp/Demo.InternalApp.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Demo.AspNetCore.Mvc\Demo.AspNetCore.Mvc.csproj" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.InternalApp/InternalExtensions.cs" @'
using Demo.AspNetCore.Mvc.Filters.Diagnostics;
using Microsoft.AspNetCore.Mvc.Filters;
namespace Demo.InternalApp;
public static class InternalExtensions
{
    public static IFilterMetadata AddInternalOnlyTiming(this FilterCollection filters) => filters.Add<ServerTimingFilter>();
}
'@

    # Project 3: Demo.Extensions.AspNetCore (companion DI + middleware extensions referencing Demo.AspNetCore)
    Write-Utf8File "$repo/src/Demo.Extensions.AspNetCore/Demo.Extensions.AspNetCore.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Demo.AspNetCore\Demo.AspNetCore.csproj" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.Extensions.AspNetCore/Diagnostics/ServiceCollectionExtensions.cs" @'
using System;
using Demo.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demo.Extensions.AspNetCore.Diagnostics;

/// <summary>Service collection extensions for ServerTiming.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Adds default ServerTiming service and options.</summary>
    public static IServiceCollection AddServerTiming(this IServiceCollection services, Action<ServerTimingOptions>? setup = null)
        => services.AddServerTiming<ServerTiming>(setup);

    /// <summary>Adds custom IServerTiming implementation and options.</summary>
    public static IServiceCollection AddServerTiming<T>(this IServiceCollection services, Action<ServerTimingOptions>? setup = null) where T : class, IServerTiming
    {
        services.TryAddScoped<IServerTiming, T>();
        services.AddServerTimingOptions(setup);
        return services;
    }

    /// <summary>Configures ServerTimingOptions.</summary>
    public static IServiceCollection AddServerTimingOptions(this IServiceCollection services, Action<ServerTimingOptions>? setup = null)
    {
        if (setup is not null) { services.Configure(setup); }
        return services;
    }
}

/// <summary>Application builder extensions for ServerTimingMiddleware (must NOT match ServerTimingFilter).</summary>
public static class ApplicationBuilderExtensions
{
    /// <summary>Registers ServerTimingMiddleware.</summary>
    public static IApplicationBuilder UseServerTiming(this IApplicationBuilder app)
        => app.UseMiddleware<ServerTimingMiddleware>();
}
'@

    # Project 4: Demo.Extensions.AspNetCore.Mvc (companion MVC extensions referencing Demo.AspNetCore.Mvc & Demo.Extensions.AspNetCore)
    Write-Utf8File "$repo/src/Demo.Extensions.AspNetCore.Mvc/Demo.Extensions.AspNetCore.Mvc.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Demo.AspNetCore.Mvc\Demo.AspNetCore.Mvc.csproj" />
    <ProjectReference Include="..\Demo.Extensions.AspNetCore\Demo.Extensions.AspNetCore.csproj" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.Extensions.AspNetCore.Mvc/Filters/FilterCollectionExtensions.cs" @'
using Demo.AspNetCore.Mvc.Filters.Diagnostics;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Demo.Extensions.AspNetCore.Mvc.Filters;

/// <summary>FilterCollection extensions for Demo.AspNetCore.Mvc.</summary>
public static class FilterCollectionExtensions
{
    /// <summary>Adds ServerTimingFilter to the MVC filter collection.</summary>
    public static IFilterMetadata AddServerTiming(this FilterCollection filters)
        => filters.Add<ServerTimingFilter>();
}
'@

    # Project 5: Demo.CompanionOutsideDocfx (NOT in docfx.json! Must still be discovered as a read-only reverse dependent without expanding repair scope!)
    Write-Utf8File "$repo/src/Demo.CompanionOutsideDocfx/Demo.CompanionOutsideDocfx.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Demo.AspNetCore.Mvc\Demo.AspNetCore.Mvc.csproj" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.CompanionOutsideDocfx/CompanionMvcExtensions.cs" @'
using Demo.AspNetCore.Mvc.Filters.Diagnostics;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Demo.CompanionOutsideDocfx;

/// <summary>Companion extension outside docfx.json metadata inputs.</summary>
public static class CompanionMvcExtensions
{
    /// <summary>Adds ServerTimingFilter via companion package.</summary>
    public static IFilterMetadata AddCompanionTiming(this FilterCollection filters)
        => filters.Add<ServerTimingFilter>();
}
'@

    # Project 6: Demo.Unrelated (no references to/from Demo.AspNetCore*; colliding type name + same-name method + broken example)
    Write-Utf8File "$repo/src/Demo.Unrelated/Demo.Unrelated.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$repo/src/Demo.Unrelated/UnrelatedTypes.cs" @'
using System.Collections.Generic;

namespace Demo.Unrelated;

/// <summary>Unrelated builder.</summary>
public sealed class FakeBuilder
{
    /// <summary>Steps.</summary>
    public List<string> Steps { get; } = new();
}

/// <summary>Colliding type name in an unrelated project.</summary>
public sealed class ServerTimingFilter
{
    /// <summary>Unrelated label.</summary>
    public string Label => "colliding";
}

/// <summary>Unrelated extension with the same method name AddServerTiming.</summary>
public static class UnrelatedExtensions
{
    /// <summary>Unrelated AddServerTiming.</summary>
    public static FakeBuilder AddServerTiming(this FakeBuilder builder)
    {
        builder.Steps.Add("unrelated");
        return builder;
    }

    /// <summary>Registers the colliding Demo.Unrelated.ServerTimingFilter (different symbol identity!).</summary>
    public static FakeBuilder AddCollidingFilter(this FakeBuilder builder)
    {
        var filter = new ServerTimingFilter();
        builder.Steps.Add(filter.Label);
        return builder;
    }
}

/// <summary>Unrelated type whose example intentionally fails compilation if expanded out of scope.</summary>
public sealed class BrokenUnrelated
{
    /// <summary>Tag.</summary>
    public string Tag => "broken";
}
'@

    Write-Utf8File "$repo/.docfx/docfx.json" @'
{
  "metadata": [
    {
      "src": [
        {
          "files": [
            "Demo.AspNetCore/Demo.AspNetCore.csproj",
            "Demo.AspNetCore.Mvc/Demo.AspNetCore.Mvc.csproj",
            "Demo.Extensions.AspNetCore/Demo.Extensions.AspNetCore.csproj",
            "Demo.Extensions.AspNetCore.Mvc/Demo.Extensions.AspNetCore.Mvc.csproj",
            "Demo.Unrelated/Demo.Unrelated.csproj"
          ],
          "src": "../src"
        }
      ],
      "dest": "api",
      "properties": {
        "TargetFramework": "net10.0"
      }
    }
  ],
  "build": {
    "content": [
      {
        "files": ["api/**/*.yml"],
        "exclude": ["api/namespaces/**", "api/types/**"]
      }
    ],
    "overwrite": [
      {
        "files": ["api/namespaces/**/*.md", "api/types/**/*.md"]
      }
    ],
    "dest": "_site",
    "template": ["default", "modern"]
  }
}
'@
    Write-Utf8File "$repo/.docfx/includes/availability.md" "Available on .NET 10.0.`n"
    Write-Utf8File "$repo/.docfx/api/namespaces/Demo.AspNetCore.Mvc.Filters.Diagnostics.md" @'
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics
summary: *content
---
The `Demo.AspNetCore.Mvc.Filters.Diagnostics` namespace profiles MVC action execution and emits `Server-Timing` headers. Start with `ServerTimingFilter`.

[!INCLUDE [availability](../../includes/availability.md)]
'@
    Write-Utf8File "$repo/.docfx/api/namespaces/Demo.AspNetCore.Mvc.Filters.md" @'
---
uid: Demo.AspNetCore.Mvc.Filters
summary: *content
---
The `Demo.AspNetCore.Mvc.Filters` namespace registers audit filters in a pipeline. Start with `AuditFilter` or `AuditFilterExtensions`.

[!INCLUDE [availability](../../includes/availability.md)]
'@
    Write-Utf8File "$repo/.docfx/api/namespaces/Demo.AspNetCore.Mvc.Widgets.md" @'
---
uid: Demo.AspNetCore.Mvc.Widgets
summary: *content
---
The `Demo.AspNetCore.Mvc.Widgets` namespace creates and configures widgets and typed pipelines. Start with `WidgetFactory` or `Pipeline` (`Pipeline<T>`), and choose among the generic `Pipeline` arity overloads depending on how many stage values your workflow carries.

[!INCLUDE [availability](../../includes/availability.md)]
'@

    Write-Utf8File "$repo/.docfx/api/types/Demo.AspNetCore.Mvc.Widgets.Pipeline`1.md" @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Pipeline`1
example:
- *content
---
The following standalone program creates a single-stage pipeline through the public `PipelineFactory` and prints its seed value.

```csharp
// Program.cs
using System;
using Demo.AspNetCore.Mvc.Widgets;

var pipeline = PipelineFactory.Create("step-1");
Console.WriteLine($"Seed={pipeline.Seed}");
```
'@

    $stfPage = "$repo/.docfx/api/types/Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter.md"
    $manualStfMd = @'
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following standalone program configures MVC with `ServerTimingFilter` manually, resolves `IServerTiming`, and prints the configured filter count for diagnostics.

```csharp
// Program.cs
using System;
using Demo.AspNetCore.Diagnostics;
using Demo.AspNetCore.Mvc.Filters.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddScoped<IServerTiming, ServerTiming>();
services.Configure<ServerTimingOptions>(options => { options.UseTimeMeasureProfiler = true; });
var mvcOptions = new MvcOptions();
mvcOptions.Filters.Add<ServerTimingFilter>();
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
```
'@
    Write-Utf8File $stfPage $manualStfMd

    $auditPage = "$repo/.docfx/api/types/Demo.AspNetCore.Mvc.Filters.AuditFilter.md"
    Write-Utf8File $auditPage @'
---
uid: Demo.AspNetCore.Mvc.Filters.AuditFilter
example:
- *content
---
The following standalone program registers the audit filter through the delegated extension method and prints the registered filter count.

```csharp
// Program.cs
using System;
using Demo.AspNetCore.Mvc.Filters;

var registry = new FilterRegistry().AddAuditDelegated();
Console.WriteLine($"Registered={registry.Entries.Count}");
```
'@

    $widgetPage = "$repo/.docfx/api/types/Demo.AspNetCore.Mvc.Widgets.Widget.md"
    $goodWidgetMd = @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following standalone program creates a widget via the established public factory and prints its configured name.

```csharp
// Program.cs
using System;
using Demo.AspNetCore.Mvc.Widgets;

var item = WidgetFactory.Create("alpha");
Console.WriteLine($"Name={item.Name}");
```
'@
    Write-Utf8File $widgetPage $goodWidgetMd

    Write-Utf8File "$repo/.docfx/api/types/Demo.Unrelated.BrokenUnrelated.md" @'
---
uid: Demo.Unrelated.BrokenUnrelated
example:
- *content
---
Intentionally broken unrelated example to prove scoped runs do not compile out-of-scope projects.

```csharp
// Program.cs
using Demo.Unrelated;

var b = new BrokenUnrelated();
THIS_DOES_NOT_COMPILE(b.Tag);
```
'@

    & $agentsApp.Executable @($agentsApp.ArgumentPrefix + @('--repo-root', $repo)) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'agents.cs failed on consumer-api-repo.' }

    Push-Location $repo
    try {
        & git init -q 2>$null | Out-Null
        & git config core.autocrlf false 2>$null | Out-Null
        & git config core.safecrlf false 2>$null | Out-Null
        & git -c user.email=t@e.com -c user.name=t add -A 2>$null | Out-Null
        & git -c user.email=t@e.com -c user.name=t commit -q -m base 2>$null | Out-Null
    } finally { Pop-Location }

    # -------------------------------------------------------------------------
    # 1A. Scoped discovery on ServerTimingFilter (fast path: dotnet=0, msbuild=0)
    # -------------------------------------------------------------------------
    $stfUid = 'Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter'
    $stfQueue = Join-Path $ledgerDir 'stf-queue.md'
    $stfFast = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid, '--assessment-queue', $stfQueue)
    if ($stfFast.ExitCode -ne 0) {
        throw "Scoped fast validation of manual ServerTimingFilter failed: $($stfFast.Report.errors | ConvertTo-Json -Compress)"
    }
    if ($stfFast.Report.summary.processes.dotnet -ne 0 -or $stfFast.Report.summary.processes.msbuild -ne 0) {
        throw "Fast path must not launch dotnet or msbuild: $($stfFast.Report.summary.processes | ConvertTo-Json -Compress)"
    }
    if (@($stfFast.Report.scope.selectedProjects).Count -ne 1 -or $stfFast.Report.scope.selectedProjects[0] -ne 'src/Demo.AspNetCore.Mvc/Demo.AspNetCore.Mvc.csproj') {
        throw "Scoped discovery expanded selectedProjects: $($stfFast.Report.scope.selectedProjects | ConvertTo-Json -Compress)"
    }
    $stfCandEntry = @($stfFast.Report.consumerApiCandidates | Where-Object uid -eq $stfUid)[0]
    if ($null -eq $stfCandEntry) {
        throw 'Expected consumerApiCandidates entry for ServerTimingFilter.'
    }
    $cands = @($stfCandEntry.candidates)
    $candIds = @($cands | ForEach-Object methodIdentity)
    # Direct candidates (owning project + companion inside docfx.json + companion outside docfx.json)
    $filterExtCand = @($cands | Where-Object { $_.methodIdentity -like '*FilterCollectionExtensions.AddServerTiming(*FilterCollection)' })
    $attrCand = @($cands | Where-Object { $_.methodIdentity -like '*ServerTimingAttribute.CreateInstance(*IServiceProvider)' })
    $outsideCand = @($cands | Where-Object { $_.methodIdentity -like '*CompanionMvcExtensions.AddCompanionTiming(*FilterCollection)' })
    if ($filterExtCand.Count -ne 1 -or $filterExtCand[0].relationshipScope -ne 'direct' -or -not $filterExtCand[0].indirectUsageEligible -or $filterExtCand[0].owningPackage -ne 'Demo.Extensions.AspNetCore.Mvc' -or $filterExtCand[0].sourceLocation -notmatch '^src/Demo\.Extensions\.AspNetCore\.Mvc/Filters/FilterCollectionExtensions\.cs:\d+$') {
        throw "Missing or malformed FilterCollectionExtensions.AddServerTiming candidate: $($cands | ConvertTo-Json -Depth 5 -Compress)"
    }
    if ($attrCand.Count -ne 1 -or $attrCand[0].relationshipScope -ne 'direct' -or $attrCand[0].relationshipKind -ne 'constructs' -or -not $attrCand[0].indirectUsageEligible) {
        throw "Missing or malformed ServerTimingAttribute.CreateInstance candidate: $($cands | ConvertTo-Json -Depth 5 -Compress)"
    }
    if ($outsideCand.Count -ne 1 -or $outsideCand[0].relationshipScope -ne 'direct' -or -not $outsideCand[0].indirectUsageEligible -or $outsideCand[0].owningPackage -ne 'Demo.CompanionOutsideDocfx') {
        throw "Companion project outside docfx.json was not discovered as direct candidate: $($cands | ConvertTo-Json -Depth 5 -Compress)"
    }
    # Related candidates (IServerTiming & ServerTimingOptions in Demo.Extensions.AspNetCore)
    $svcExtCands = @($cands | Where-Object { $_.declaringType -eq 'Demo.Extensions.AspNetCore.Diagnostics.ServiceCollectionExtensions' })
    if ($svcExtCands.Count -lt 3 -or @($svcExtCands | Where-Object { $_.relationshipScope -ne 'related' -or $_.indirectUsageEligible }).Count -gt 0) {
        throw "Expected related non-indirect-eligible ServiceCollectionExtensions candidates: $($svcExtCands | ConvertTo-Json -Depth 5 -Compress)"
    }
    # Negative exclusions: fluent ServerTiming.AddServerTiming, UseServerTiming, Demo.Unrelated.*, non-packable Demo.InternalApp
    foreach ($forbidden in @('ServerTiming.AddServerTiming', 'ApplicationBuilderExtensions.UseServerTiming', 'Demo.Unrelated', 'AddCollidingFilter', 'AddInternalOnlyTiming')) {
        if (@($candIds | Where-Object { $_ -like "*$forbidden*" }).Count -gt 0) {
            throw "Unexpected unrelated/fluent/non-packable candidate matching '$forbidden': $($candIds -join '; ')"
        }
    }
    # Verify scoped discovery did NOT scan unrelated projects (Demo.Unrelated has 1 file; total files parsed must stay minimal)
    $discoveryPhase = @($stfFast.Report.summary.phases | Where-Object name -eq 'consumer api discovery')[0]
    if ($null -eq $discoveryPhase -or $discoveryPhase.detail -notmatch '^1 target\(s\), (\d+) project\(s\), (\d+) file\(s\) parsed') {
        throw "Missing consumer api discovery phase detail: $($stfFast.Report.summary.phases | ConvertTo-Json -Compress)"
    }
    if ([int]$Matches[1] -gt 5 -or [int]$Matches[2] -gt 6) {
        throw "Scoped discovery touched too many projects/files ($($discoveryPhase.detail)); possible repository-wide scan."
    }
    $stfQueueText = [IO.File]::ReadAllText($stfQueue)
    if (-not $stfQueueText.Contains('## Related Consumer API Candidates') -or -not $stfQueueText.Contains('FilterCollectionExtensions.AddServerTiming')) {
        throw 'Assessment queue did not include compact Related Consumer API Candidates section.'
    }

    # -------------------------------------------------------------------------
    # 1B. Indirect target usage: valid companion calls PASS & COMPILE;
    #     related-only, unrelated same-name, local fake, prose/comment/nameof,
    #     dead branch, and uncalled helper all FAIL EXAMPLE_TARGET_NOT_USED.
    # -------------------------------------------------------------------------
    $idiomaticStfMd = @'
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following standalone program configures `ServerTiming` services and registers the MVC filter using the established `AddServerTiming` extensions and prints the registered filter count.

```csharp
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Diagnostics;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddServerTiming(options => { options.UseTimeMeasureProfiler = true; });
var mvcOptions = new MvcOptions();
mvcOptions.Filters.AddServerTiming();
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
```
'@
    Write-Utf8File $stfPage $idiomaticStfMd
    $stfIdiomatic = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid, '--validate-samples')
    Assert-CodeAbsent $stfIdiomatic.Report 'EXAMPLE_TARGET_NOT_USED' 'for idiomatic options.Filters.AddServerTiming()'
    Assert-CodeAbsent $stfIdiomatic.Report 'SAMPLE_COMPILE_FAILED' 'because companion extension namespace must compile under --validate-samples'
    if ($stfIdiomatic.ExitCode -ne 0 -or $stfIdiomatic.Report.summary.samplesCompiled -ne 1) {
        throw "Idiomatic AddServerTiming example did not pass & compile: $($stfIdiomatic.Report.errors | ConvertTo-Json -Compress)"
    }

    $mvcCallbackMd = @'
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following program registers the timing filter with MVC and resolves the configured options to report the filter count.

```csharp
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder();
builder.Services.AddControllers(options => { options.Filters.AddServerTiming(); });
await using var app = builder.Build();
var mvcOptions = app.Services.GetRequiredService<IOptions<MvcOptions>>().Value;
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
```
'@
    Write-Utf8File $stfPage $mvcCallbackMd
    $callbackArgs = @('--operation', 'repair-csrun', '--build-api-model', '--validate-samples')
    $unrelatedPage = "$repo/.docfx/api/types/Demo.Unrelated.BrokenUnrelated.md"
    $unrelatedMd = [IO.File]::ReadAllText($unrelatedPage)
    try {
        foreach ($unrelatedChanged in $false, $true) {
            if ($unrelatedChanged) {
                $editedMd = $unrelatedMd.Replace('using Demo.Unrelated;', "using System;`nusing Demo.Unrelated;")
                Write-Utf8File $unrelatedPage ($editedMd.Replace('THIS_DOES_NOT_COMPILE(b.Tag);', 'Console.WriteLine(b.Tag);'))
            }
            foreach ($scope in 'uid', 'repository') {
                $validationArgs = $callbackArgs + @('--init-behavioral-ledger', (Join-Path $ledgerDir "mvc-callback-$scope.json"))
                if ($scope -eq 'uid') { $validationArgs += @('--uid', $stfUid) }
                $callback = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs $validationArgs
                $scenario = "$scope scope (unrelated example edited: $unrelatedChanged)"
                $eligible = ($callback.Report.consumerApiCandidates | Where-Object uid -eq $stfUid).candidates | Where-Object {
                    $_.declaringType -eq 'Demo.Extensions.AspNetCore.Mvc.Filters.FilterCollectionExtensions' -and
                    $_.methodName -eq 'AddServerTiming' -and $_.indirectUsageEligible
                }
                if (@($eligible).Count -ne 1) {
                    throw "MVC callback fixture did not discover the eligible filter registration candidate in $scenario."
                }
                $targetErrors = @($callback.Report.errors | Where-Object {
                    $_.PSObject.Properties['path'] -and $_.path -eq ".docfx/api/types/$stfUid.md" -and
                    $_.code -ne 'BEHAVIORAL_REVIEW_INCOMPLETE'
                })
                if ($callback.Report.scope.scopeKind -ne $scope -or $targetErrors.Count -gt 0 -or $callback.Report.summary.samplesCompiled -lt 1) {
                    throw "MVC callback fixture failed in $scenario`: $($targetErrors | ConvertTo-Json -Compress)"
                }
            }
        }
    } finally {
        Write-Utf8File $unrelatedPage $unrelatedMd
    }

    $controllerRegistration = 'builder.Services.AddControllers(options => { options.Filters.AddServerTiming(); });'
    $noopRegistration = @'
builder.Services.AddControllers();
AddControllers(builder.Services, options => { options.Filters.AddServerTiming(); });
'@
    $noopCallbackMd = $mvcCallbackMd.Replace($controllerRegistration, $noopRegistration).Replace('Console.WriteLine($"Filters={mvcOptions.Filters.Count}");', @'
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");

static void AddControllers(IServiceCollection services, Action<MvcOptions> configure) { }
'@)
    Write-Utf8File $stfPage $noopCallbackMd
    $noopCallback = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid)
    Assert-CodePresent $noopCallback.Report 'EXAMPLE_TARGET_NOT_USED' 'for a same-name method that ignores its callback'

    $unreachableCallbacks = [ordered]@{
        'registration in a dead branch' = "builder.Services.AddControllers();`nif (false) { $controllerRegistration }"
        'registration after an early return' = "return;`n$controllerRegistration"
        'filter invocation after an early return' = $controllerRegistration.Replace('options.Filters.AddServerTiming();', 'return; options.Filters.AddServerTiming();')
    }
    foreach ($unreachable in $unreachableCallbacks.GetEnumerator()) {
        Write-Utf8File $stfPage ($mvcCallbackMd.Replace($controllerRegistration, $unreachable.Value))
        $deadCallback = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid)
        Assert-CodePresent $deadCallback.Report 'EXAMPLE_TARGET_NOT_USED' "for MVC callback with $($unreachable.Key)"
    }

    # Companion package OUTSIDE docfx.json also passes & compiles!
    $outsideCompanionMd = @'
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following standalone program registers the timing filter through the companion extension package outside docfx metadata inputs and prints the filter count.

```csharp
// Program.cs
using System;
using Demo.CompanionOutsideDocfx;
using Microsoft.AspNetCore.Mvc;

var mvcOptions = new MvcOptions();
mvcOptions.Filters.AddCompanionTiming();
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
```
'@
    Write-Utf8File $stfPage $outsideCompanionMd
    $stfOutside = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid, '--validate-samples')
    Assert-CodeAbsent $stfOutside.Report 'EXAMPLE_TARGET_NOT_USED' 'for companion package outside docfx.json'
    Assert-CodeAbsent $stfOutside.Report 'SAMPLE_COMPILE_FAILED' 'for companion package outside docfx.json'
    if ($stfOutside.ExitCode -ne 0 -or $stfOutside.Report.summary.samplesCompiled -ne 1) {
        throw "Companion-outside-docfx indirect example failed: $($stfOutside.Report.errors | ConvertTo-Json -Compress)"
    }

    # Negative indirect-usage cases on ServerTimingFilter (all MUST emit EXAMPLE_TARGET_NOT_USED!)
    $negativeStfCases = @(
        @{
            Name = 'related-only ServiceCollectionExtensions.AddServerTiming with setup lambda'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Diagnostics;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddServerTiming(options => { options.UseTimeMeasureProfiler = true; });
Console.WriteLine($"Count={services.Count}");
'@
        },
        @{
            Name = 'related-only ServiceCollectionExtensions.AddServerTiming 0-arg with Filters namespace imported'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Diagnostics;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddServerTiming();
Console.WriteLine($"Count={services.Count}");
'@
        },
        @{
            Name = 'unrelated same-name method in Demo.Unrelated'
            Code = @'
// Program.cs
using System;
using Demo.Unrelated;

var builder = new FakeBuilder().AddServerTiming();
Console.WriteLine($"Steps={builder.Steps.Count}");
'@
        },
        @{
            Name = 'colliding symbol identity in Demo.Unrelated'
            Code = @'
// Program.cs
using System;
using Demo.Unrelated;

var builder = new FakeBuilder().AddCollidingFilter();
Console.WriteLine($"Steps={builder.Steps.Count}");
'@
        },
        @{
            Name = 'locally declared fake AddServerTiming method'
            Code = @'
// Program.cs
using System;

AddServerTiming();
Console.WriteLine("done");
static void AddServerTiming() => Console.WriteLine("fake");
'@
        },
        @{
            Name = 'comment, string, and nameof mention only'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;

// options.Filters.AddServerTiming();
var label = nameof(FilterCollectionExtensions.AddServerTiming);
Console.WriteLine($"Method={label} options.Filters.AddServerTiming()");
'@
        },
        @{
            Name = 'uncalled local helper function in Program.cs'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Filters;

Console.WriteLine("never called");
static void DeadHelper(FilterCollection filters) => filters.AddServerTiming();
'@
        },
        @{
            Name = 'dead if(false) branch'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc;

var mvcOptions = new MvcOptions();
if (false)
{
    mvcOptions.Filters.AddServerTiming();
}
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
'@
        },
        @{
            Name = 'dead while(false) loop'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc;

var mvcOptions = new MvcOptions();
while (false)
{
    mvcOptions.Filters.AddServerTiming();
}
Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
'@
        },
        @{
            Name = 'unresolved external receiver with competing non-eligible AddServerTiming in scope'
            Code = @'
// Program.cs
using System;
using Demo.Extensions.AspNetCore.Diagnostics;
using Demo.Extensions.AspNetCore.Mvc.Filters;

ExternalUnknownBuilder builder = default!;
builder.AddServerTiming();
Console.WriteLine("done");
'@
        },
        @{
            Name = 'unresolved external receiver WITHOUT importing companion namespace'
            Code = @'
// Program.cs
using System;

ExternalUnknownBuilder builder = default!;
builder.AddCompanionTiming();
Console.WriteLine("done");
'@
        },
        @{
            Name = 'unresolved external receiver with wrong arity'
            Code = @'
// Program.cs
using System;
using Demo.CompanionOutsideDocfx;

ExternalUnknownBuilder builder = default!;
builder.AddCompanionTiming(1, 2, 3);
Console.WriteLine("done");
'@
        }
    )
    foreach ($neg in $negativeStfCases) {
        Write-Utf8File $stfPage @"
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following standalone program tests negative rejection for $($neg.Name) and prints output.

``````csharp
$($neg.Code)
``````
"@
        $negRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid)
        Assert-CodePresent $negRes.Report 'EXAMPLE_TARGET_NOT_USED' "for negative case: $($neg.Name)"
    }

    # Positive reachability & strict unresolved-receiver fallback checks on ServerTimingFilter
    $positiveStfCases = @(
        @{
            Name = 'called helper method reachable from Main'
            Code = @'
using System;
using Demo.Extensions.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc;
namespace Samples;
public static class Program
{
    public static void Main()
    {
        var mvcOptions = new MvcOptions();
        ConfigureFilters(mvcOptions);
        Console.WriteLine($"Filters={mvcOptions.Filters.Count}");
    }
    private static void ConfigureFilters(MvcOptions options) => options.Filters.AddServerTiming();
}
'@
        },
        @{
            Name = 'unresolved external receiver with unambiguously imported companion extension'
            Code = @'
// Program.cs
using System;
using Demo.CompanionOutsideDocfx;

ExternalUnknownBuilder builder = default!;
builder.AddCompanionTiming();
Console.WriteLine("configured");
'@
        }
    )
    foreach ($pos in $positiveStfCases) {
        Write-Utf8File $stfPage @"
---
uid: Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter
example:
- *content
---
The following example tests positive indirect recognition for $($pos.Name) and prints output.

``````csharp
$($pos.Code)
``````
"@
        $posRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $stfUid)
        Assert-CodeAbsent $posRes.Report 'EXAMPLE_TARGET_NOT_USED' "for positive case: $($pos.Name)"
    }

    # -------------------------------------------------------------------------
    # 1C. Direct registration variants + negative method filtering (AuditFilter)
    # -------------------------------------------------------------------------
    $auditUid = 'Demo.AspNetCore.Mvc.Filters.AuditFilter'
    $auditRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $auditUid, '--validate-samples')
    Assert-CodeAbsent $auditRes.Report 'EXAMPLE_TARGET_NOT_USED' 'for delegated direct registration AddAuditDelegated'
    Assert-CodeAbsent $auditRes.Report 'SAMPLE_COMPILE_FAILED' 'for AuditFilter delegated registration'
    if ($auditRes.ExitCode -ne 0 -or $auditRes.Report.summary.samplesCompiled -ne 1) {
        throw "AuditFilter delegated registration failed: $($auditRes.Report.errors | ConvertTo-Json -Compress)"
    }
    $auditCandIds = @((@($auditRes.Report.consumerApiCandidates | Where-Object uid -eq $auditUid)[0]).candidates | ForEach-Object methodName)
    foreach ($expectedMethod in @('AddAuditFilter', 'AddAuditByTypeOf', 'AddAuditByDescriptor', 'AddAuditByNew', 'AddAuditDelegated')) {
        if ($auditCandIds -notcontains $expectedMethod) {
            throw "Expected AuditFilter candidate '$expectedMethod' missing. Found: $($auditCandIds -join ', ')"
        }
    }
    foreach ($excludedMethod in @('MetadataOnlyTypeOf', 'ThrowOnlyFactory', 'DefaultNullFactory', 'LogHelper')) {
        if ($auditCandIds -contains $excludedMethod) {
            throw "Negative control method '$excludedMethod' must NOT be discovered as AuditFilter candidate."
        }
    }

    # -------------------------------------------------------------------------
    # 2. Public factories/builders, unused factory call rejection, and
    #    preserved placeholder / metadata / scaffold rejection (Widget)
    # -------------------------------------------------------------------------
    $widgetUid = 'Demo.AspNetCore.Mvc.Widgets.Widget'
    $widgetOk = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid, '--validate-samples')
    Assert-CodeAbsent $widgetOk.Report 'EXAMPLE_TARGET_NOT_USED' 'for public factory WidgetFactory.Create'
    Assert-CodeAbsent $widgetOk.Report 'SAMPLE_COMPILE_FAILED' 'for Widget factory example'
    $widgetCandNames = @((@($widgetOk.Report.consumerApiCandidates | Where-Object uid -eq $widgetUid)[0]).candidates | ForEach-Object methodName)
    foreach ($exp in @('Create', 'CreateViaInternal', 'CreateAsync', 'Build')) {
        if ($widgetCandNames -notcontains $exp) { throw "Expected Widget candidate '$exp' missing: $($widgetCandNames -join ', ')" }
    }
    foreach ($forb in @('Normalize', 'CreateCore', 'AsBaseWidget')) {
        if ($widgetCandNames -contains $forb) {
            throw "Method '$forb' must NOT be discovered as a Widget consumer API candidate: $($widgetCandNames -join ', ')"
        }
    }

    # Throw-site new WidgetException(...) must NOT be classified as a consumer API factory, and enums must yield zero candidates.
    $exDisc = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', 'Demo.AspNetCore.Mvc.Widgets.WidgetException')
    $exCands = @(if ($null -ne $exDisc.Report.PSObject.Properties['consumerApiCandidates']) { $exDisc.Report.consumerApiCandidates | Where-Object uid -eq 'Demo.AspNetCore.Mvc.Widgets.WidgetException' })
    if ($exCands.Count -ne 0) {
        throw "throw new WidgetException(...) was falsely classified as a consumer API candidate: $($exCands | ConvertTo-Json -Depth 5 -Compress)"
    }
    $enumDisc = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', 'Demo.AspNetCore.Mvc.Widgets.WidgetKind')
    $enumCands = @(if ($null -ne $enumDisc.Report.PSObject.Properties['consumerApiCandidates']) { $enumDisc.Report.consumerApiCandidates | Where-Object uid -eq 'Demo.AspNetCore.Mvc.Widgets.WidgetKind' })
    if ($enumCands.Count -ne 0) {
        throw "Enum WidgetKind unexpectedly produced consumer API candidates: $($enumCands | ConvertTo-Json -Depth 5 -Compress)"
    }

    # Generic-arity family anchor (Pipeline`1) using indirect PipelineFactory.Create<T>() must pass AnchorHasValidExample and skip Pipeline`2.
    $pipeRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', 'Demo.AspNetCore.Mvc.Widgets.Pipeline`1', '--validate-samples')
    Assert-CodeAbsent $pipeRes.Report 'FAMILY_ANCHOR_EXAMPLE_MISSING' 'for generic-arity anchor exercising indirect PipelineFactory.Create'
    Assert-CodeAbsent $pipeRes.Report 'EXAMPLE_TARGET_NOT_USED' 'for generic-arity anchor exercising indirect PipelineFactory.Create'
    Assert-CodeAbsent $pipeRes.Report 'SAMPLE_COMPILE_FAILED' 'for Pipeline`1 indirect factory example'
    if ($pipeRes.ExitCode -ne 0 -or $pipeRes.Report.summary.samplesCompiled -ne 1) {
        throw "Generic-arity family anchor indirect usage failed: $($pipeRes.Report.errors | ConvertTo-Json -Compress)"
    }

    # using static + async Task<Widget> factory positive cases
    Write-Utf8File $widgetPage @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following standalone program creates a widget asynchronously via a static import of `WidgetFactory` and prints its name.

```csharp
// Program.cs
using System;
using static Demo.AspNetCore.Mvc.Widgets.WidgetFactory;

var item = await CreateAsync("beta");
Console.WriteLine($"Name={item.Name}");
```
'@
    $asyncWidgetRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid, '--validate-samples')
    Assert-CodeAbsent $asyncWidgetRes.Report 'EXAMPLE_TARGET_NOT_USED' 'for using static + await CreateAsync'
    if ($asyncWidgetRes.ExitCode -ne 0 -or $asyncWidgetRes.Report.summary.samplesCompiled -ne 1) {
        throw "using static await CreateAsync example failed: $($asyncWidgetRes.Report.errors | ConvertTo-Json -Compress)"
    }

    $unusedWidgetCases = @(
        @{ Name = 'bare statement factory call'; Code = "// Program.cs`nusing System;`nusing Demo.AspNetCore.Mvc.Widgets;`nWidgetFactory.Create(`"alpha`");`nConsole.WriteLine(`"done`");" },
        @{ Name = 'discarded factory call'; Code = "// Program.cs`nusing System;`nusing Demo.AspNetCore.Mvc.Widgets;`n_ = WidgetFactory.Create(`"alpha`");`nConsole.WriteLine(`"done`");" },
        @{ Name = 'discarded awaited async factory call'; Code = "// Program.cs`nusing System;`nusing Demo.AspNetCore.Mvc.Widgets;`n_ = await WidgetFactory.CreateAsync(`"alpha`");`nConsole.WriteLine(`"done`");" },
        @{ Name = 'assigned to unreferenced local'; Code = "// Program.cs`nusing System;`nusing Demo.AspNetCore.Mvc.Widgets;`nvar unused = WidgetFactory.Create(`"alpha`");`nConsole.WriteLine(`"other`");" },
        @{ Name = 'uncalled private helper in library snippet'; Code = "using System;`nusing Demo.AspNetCore.Mvc.Widgets;`nnamespace Samples;`npublic sealed class Demo { public void Run() => Console.WriteLine(`"ok`"); private static void Hidden() { var w = WidgetFactory.Create(`"x`"); Console.WriteLine(w.Name); } }" },
        @{ Name = 'typeof/nameof metadata-only'; Code = "// Program.cs`nusing System;`nusing Demo.AspNetCore.Mvc.Widgets;`nConsole.WriteLine(typeof(Widget).Name + nameof(Widget));" },
        @{
            Name = 'expression-bodied MVC callback that discards a factory result'
            Code = @'
// Program.cs
using System;
using Demo.AspNetCore.Mvc.Widgets;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var services = new ServiceCollection();
services.AddControllers(_ => WidgetFactory.Create("alpha"));
using var provider = services.BuildServiceProvider();
Console.WriteLine(provider.GetRequiredService<IOptions<MvcOptions>>().Value.Filters.Count);
'@
        }
    )
    foreach ($uc in $unusedWidgetCases) {
        Write-Utf8File $widgetPage @"
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following example tests unused/metadata rejection for $($uc.Name) and prints output.

``````csharp
$($uc.Code)
``````
"@
        $uRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid)
        Assert-CodePresent $uRes.Report 'EXAMPLE_TARGET_NOT_USED' "for $($uc.Name)"
    }

    # Preserved placeholder, reflection, default-holder, runtime-type-name, and forwarding rejections
    Write-Utf8File $widgetPage @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following standalone program inspects the runtime type name of a widget created via the factory.

```csharp
// Program.cs
using System;
using Demo.AspNetCore.Mvc.Widgets;

var item = WidgetFactory.Create("alpha");
Console.WriteLine(item.GetType().Name);
```
'@
    Assert-CodePresent (Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid)).Report 'EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME' 'must remain rejected even with indirect factory call'

    Write-Utf8File $widgetPage @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following example demonstrates the documented type via reflection lookup.

```csharp
// Program.cs
using System;
var t = Type.GetType("Demo.AspNetCore.Mvc.Widgets.Widget");
Console.WriteLine(t);
```
'@
    Assert-CodePresent (Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid)).Report 'EXAMPLE_PLACEHOLDER' 'placeholder prose must remain rejected'

    Write-Utf8File $widgetPage @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following standalone program loads a widget type by reflection metadata lookup.

```csharp
// Program.cs
using System;
var t = Type.GetType("Demo.AspNetCore.Mvc.Widgets.Widget");
Console.WriteLine(t is not null);
```
'@
    Assert-CodePresent (Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid)).Report 'EXAMPLE_REFLECTION_ONLY' 'reflection lookup must remain rejected'

    Write-Utf8File $widgetPage @'
---
uid: Demo.AspNetCore.Mvc.Widgets.Widget
example:
- *content
---
The following class parks a widget in a default holder property.

```csharp
using Demo.AspNetCore.Mvc.Widgets;
namespace Samples;
public sealed class HolderSample
{
    public Widget Current { get; } = default!;
    public string DescribeName() => Current.Name;
}
```
'@
    Assert-CodePresent (Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--uid', $widgetUid)).Report 'EXAMPLE_DEFAULT_PLACEHOLDER' 'default! holder must remain rejected'

    Write-Utf8File $widgetPage $goodWidgetMd

    # -------------------------------------------------------------------------
    # 3. Behavioral ledger candidate assessment & intentional lower-level rationale
    # -------------------------------------------------------------------------
    Write-Utf8File $stfPage $manualStfMd
    $stfLedger = Join-Path $ledgerDir 'stf-ledger.json'
    $evidenceLog = Join-Path $ledgerDir 'stf-evidence.log'
    Write-Utf8File $evidenceLog "Filters=1`n"

    $initRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--init-behavioral-ledger', $stfLedger)
    Assert-CodePresent $initRes.Report 'BEHAVIORAL_REVIEW_INCOMPLETE' 'for freshly initialized ledger'
    if ($initRes.Report.summary.examplesInScope -ne 1) {
        throw "Scoped repair expanded behavioral obligations: examplesInScope=$($initRes.Report.summary.examplesInScope)"
    }
    $ledgerDoc = Get-Content -LiteralPath $stfLedger -Raw | ConvertFrom-Json
    if (@($ledgerDoc.examples).Count -ne 1 -or @($ledgerDoc.examples[0].consumerApiCandidates).Count -lt 5 -or [string]::IsNullOrWhiteSpace($ledgerDoc.examples[0].consumerApiCandidatesSha256)) {
        throw "Initialized ledger missing consumerApiCandidates or hash: $($ledgerDoc | ConvertTo-Json -Depth 6 -Compress)"
    }

    # 3a. Completing review of manual lower-level example WITHOUT assessing candidates -> MUST FAIL BEHAVIORAL_EVIDENCE_MISSING!
    $noAssessPath = Join-Path $ledgerDir 'stf-no-assess.json'
    $noAssess = Get-Content -LiteralPath $stfLedger -Raw | ConvertFrom-Json
    $ex = $noAssess.examples[0]
    $ex.documentedOperation = 'ServerTimingFilter MVC registration'
    $ex.consumerScenario = 'Registers ServerTimingFilter in MvcOptions and verifies filter registration.'
    $ex.authoritativeEvidence = 'src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs'
    $ex.expectedObservation = 'Prints Filters=1 after adding ServerTimingFilter.'
    $ex.actualObservation = 'Observed stdout line Filters=1 matching expectation.'
    $ex.observationEvidencePath = $evidenceLog
    $ex.executionCommand = 'dotnet run --file Program.cs'
    $ex.disposition = 'verified-behavior'
    Save-LedgerJson $noAssessPath $noAssess
    $noAssessRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $noAssessPath)
    Assert-CodePresent $noAssessRes.Report 'BEHAVIORAL_EVIDENCE_MISSING' 'when discovered consumer API candidates were not assessed'

    # 3b. Pasting bare candidate name with no rationale -> MUST STILL FAIL BEHAVIORAL_EVIDENCE_MISSING!
    $thinAssessPath = Join-Path $ledgerDir 'stf-thin-assess.json'
    $thinAssess = Get-Content -LiteralPath $noAssessPath -Raw | ConvertFrom-Json
    $thinAssess.examples[0].authoritativeEvidence = 'src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs; FilterCollectionExtensions.AddServerTiming; ServiceCollectionExtensions.AddServerTiming'
    Save-LedgerJson $thinAssessPath $thinAssess
    $thinAssessRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $thinAssessPath)
    Assert-CodePresent $thinAssessRes.Report 'BEHAVIORAL_EVIDENCE_MISSING' 'when candidate names are pasted without rationale'

    # 3c. Intentional lower-level composition WITH substantive rationale in authoritativeEvidence -> MUST PASS!
    $intentionalAuthPath = Join-Path $ledgerDir 'stf-intentional-auth.json'
    $intentionalAuth = Get-Content -LiteralPath $noAssessPath -Raw | ConvertFrom-Json
    $intentionalAuth.examples[0].authoritativeEvidence = 'src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs; assessed FilterCollectionExtensions.AddServerTiming and ServiceCollectionExtensions.AddServerTiming and intentionally retained lower-level Add<ServerTimingFilter>() and AddScoped<IServerTiming, ServerTiming>() to demonstrate container-independent manual composition without companion packages.'
    Save-LedgerJson $intentionalAuthPath $intentionalAuth
    $intentionalAuthRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $intentionalAuthPath)
    Assert-CodeAbsent $intentionalAuthRes.Report 'BEHAVIORAL_EVIDENCE_MISSING' 'when intentional lower-level rationale is recorded in authoritativeEvidence'
    if ($intentionalAuthRes.ExitCode -ne 0 -or $intentionalAuthRes.Report.summary.canClaimCompletion -or $intentionalAuthRes.Report.summary.examplesBehaviorVerified -ne 1) {
        throw "Intentional lower-level composition with rationale failed unexpectedly: $($intentionalAuthRes.Report.errors | ConvertTo-Json -Compress)"
    }

    # 3d. Intentional lower-level composition WITH substantive rationale in resolved/inapplicable findings[] -> MUST PASS!
    $intentionalFindingPath = Join-Path $ledgerDir 'stf-intentional-finding.json'
    $intentionalFinding = Get-Content -LiteralPath $noAssessPath -Raw | ConvertFrom-Json
    $intentionalFinding.examples[0].findings = @(
        [pscustomobject]@{
            id = 'consumer-api-direct'
            status = 'inapplicable'
            summary = 'Reviewed FilterCollectionExtensions.AddServerTiming; kept lower-level Filters.Add<ServerTimingFilter>() intentionally to show direct registration without extension packages.'
        },
        [pscustomobject]@{
            id = 'consumer-api-related'
            status = 'inapplicable'
            summary = 'Reviewed ServiceCollectionExtensions.AddServerTiming; kept explicit AddScoped<IServerTiming, ServerTiming>() intentionally to show low-level DI wiring.'
        }
    )
    Save-LedgerJson $intentionalFindingPath $intentionalFinding
    $intentionalFindingRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $intentionalFindingPath)
    if ($intentionalFindingRes.ExitCode -ne 0 -or $intentionalFindingRes.Report.summary.examplesBehaviorVerified -ne 1) {
        throw "Intentional lower-level composition via findings failed: $($intentionalFindingRes.Report.errors | ConvertTo-Json -Compress)"
    }

    # 3d2. Open/unresolved finding mentioning candidates MUST still fail; optional consumerApiAssessment + filename match PASSES;
    #      and partial invocation (direct invoked, related unassessed) MUST fail BEHAVIORAL_EVIDENCE_MISSING!
    $openFindingPath = Join-Path $ledgerDir 'stf-open-finding.json'
    $openFinding = Get-Content -LiteralPath $noAssessPath -Raw | ConvertFrom-Json
    $openFinding.examples[0].findings = @(
        [pscustomobject]@{
            id = 'open-consumer-api'
            status = 'open'
            summary = 'Still evaluating FilterCollectionExtensions.AddServerTiming and ServiceCollectionExtensions.AddServerTiming for adoption.'
        }
    )
    Save-LedgerJson $openFindingPath $openFinding
    $openFindingRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $openFindingPath)
    Assert-CodePresent $openFindingRes.Report 'BEHAVIORAL_EVIDENCE_MISSING' 'because unresolved open findings must not satisfy candidate assessment'

    $fieldAssessPath = Join-Path $ledgerDir 'stf-field-assess.json'
    $fieldAssess = Get-Content -LiteralPath $noAssessPath -Raw | ConvertFrom-Json
    $fieldAssess.examples[0] | Add-Member -NotePropertyName 'consumerApiAssessment' -NotePropertyValue 'Inspected FilterCollectionExtensions.cs and ServiceCollectionExtensions.cs and intentionally retained lower-level manual registration to demonstrate host-free setup.'
    Save-LedgerJson $fieldAssessPath $fieldAssess
    $fieldAssessRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $fieldAssessPath)
    if ($fieldAssessRes.ExitCode -ne 0 -or $fieldAssessRes.Report.summary.examplesBehaviorVerified -ne 1) {
        throw "consumerApiAssessment field with source filename rationale failed: $($fieldAssessRes.Report.errors | ConvertTo-Json -Compress)"
    }

    # Partial invocation: direct AddServerTiming invoked, related DI extension omitted AND unassessed -> MUST FAIL!
    Write-Utf8File $stfPage $outsideCompanionMd
    $partialLedger = Join-Path $ledgerDir 'stf-partial-ledger.json'
    $null = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--init-behavioral-ledger', $partialLedger)
    $partialDoc = Get-Content -LiteralPath $partialLedger -Raw | ConvertFrom-Json
    $px = $partialDoc.examples[0]
    $px.documentedOperation = 'ServerTimingFilter MVC registration via companion extension'
    $px.consumerScenario = 'Registers ServerTimingFilter in MvcOptions via AddCompanionTiming.'
    $px.authoritativeEvidence = 'src/Demo.CompanionOutsideDocfx/CompanionMvcExtensions.cs:9'
    $px.expectedObservation = 'Prints Filters=1 confirming filter registration.'
    $px.actualObservation = 'Observed stdout line Filters=1 matching expected count.'
    $px.observationEvidencePath = $evidenceLog
    $px.executionCommand = 'dotnet run --file Program.cs'
    $px.disposition = 'verified-behavior'
    Save-LedgerJson $partialLedger $partialDoc
    $partialRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $partialLedger)
    Assert-CodePresent $partialRes.Report 'BEHAVIORAL_EVIDENCE_MISSING' 'when direct candidate is invoked but related candidates are neither invoked nor assessed'

    # 3e. Idiomatic example invoking BOTH direct & related consumer APIs -> PASSES cleanly (full scoped gate)!
    Write-Utf8File $stfPage $idiomaticStfMd
    $idiomaticLedger = Join-Path $ledgerDir 'stf-idiomatic-ledger.json'
    $null = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--init-behavioral-ledger', $idiomaticLedger)
    $idiomaticDoc = Get-Content -LiteralPath $idiomaticLedger -Raw | ConvertFrom-Json
    $ix = $idiomaticDoc.examples[0]
    $ix.documentedOperation = 'ServerTimingFilter global MVC registration via AddServerTiming'
    $ix.consumerScenario = 'Registers ServerTiming services and MVC filter using established AddServerTiming extensions.'
    $ix.authoritativeEvidence = 'src/Demo.Extensions.AspNetCore.Mvc/Filters/FilterCollectionExtensions.cs:10 and src/Demo.Extensions.AspNetCore/Diagnostics/ServiceCollectionExtensions.cs:12'
    $ix.expectedObservation = 'Prints Filters=1 confirming ServerTimingFilter registration.'
    $ix.actualObservation = 'Observed stdout line Filters=1 matching the expected filter count.'
    $ix.observationEvidencePath = $evidenceLog
    $ix.executionCommand = 'dotnet run --file Program.cs'
    $ix.disposition = 'verified-behavior'
    $ix.findings = @(
        [pscustomobject]@{
            id = 'adopted-extensions'
            status = 'repaired'
            summary = 'Replaced manual Add<ServerTimingFilter>() with established AddServerTiming extensions.'
        }
    )
    Save-LedgerJson $idiomaticLedger $idiomaticDoc
    # Re-initializing with unchanged candidates preserves reviewed disposition and consumerApiCandidates.
    $null = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--init-behavioral-ledger', $idiomaticLedger)
    $preservedDoc = Get-Content -LiteralPath $idiomaticLedger -Raw | ConvertFrom-Json
    if ($preservedDoc.examples[0].disposition -ne 'verified-behavior' -or [string]::IsNullOrWhiteSpace($preservedDoc.examples[0].consumerApiCandidatesSha256)) {
        throw "Re-init with matching consumerApiCandidatesSha256 dropped reviewed entry: $($preservedDoc.examples[0] | ConvertTo-Json -Compress)"
    }
    $finalArgs = @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $idiomaticLedger, '--build-api-model', '--validate-samples')
    if ($hasDocfxCli) { $finalArgs += '--verify-docfx-build' }
    $idiomaticFinal = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs $finalArgs
    if ($idiomaticFinal.ExitCode -ne 0 -or $idiomaticFinal.Report.errors.Count -ne 0 -or $idiomaticFinal.Report.summary.canClaimCompletion -or $idiomaticFinal.Report.summary.samplesCompiled -ne 1) {
        throw "Idiomatic AddServerTiming final scoped repair failed: $($idiomaticFinal.Report.errors | ConvertTo-Json -Compress)"
    }
    if ($hasDocfxCli -and $idiomaticFinal.Report.summary.completionState -ne 'scoped-passed') {
        throw "Expected scoped-passed for idiomatic UID-scoped repair, got '$($idiomaticFinal.Report.summary.completionState)'."
    }

    # 3f. Stale consumerApiCandidatesSha256 invalidates review when a new consumer API is added,
    #     and re-init resets disposition while preserving findings[]!
    $extraExtFile = "$repo/src/Demo.Extensions.AspNetCore.Mvc/Filters/ExtraFilterExtensions.cs"
    try {
        Write-Utf8File $extraExtFile @'
using Demo.AspNetCore.Mvc.Filters.Diagnostics;
using Microsoft.AspNetCore.Mvc.Filters;
namespace Demo.Extensions.AspNetCore.Mvc.Filters;
/// <summary>Additional extension.</summary>
public static class ExtraFilterExtensions
{
    /// <summary>Adds ServerTimingFilter with custom entry point.</summary>
    public static IFilterMetadata AddServerTimingCustom(this FilterCollection filters) => filters.Add<ServerTimingFilter>();
}
'@
        $staleCandRes = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--behavioral-ledger', $idiomaticLedger)
        Assert-CodePresent $staleCandRes.Report 'BEHAVIORAL_EVIDENCE_STALE' 'when new consumer API candidate changes consumerApiCandidatesSha256'
        $reinitLedger = Join-Path $ledgerDir 'stf-reinit-stale.json'
        Copy-Item -LiteralPath $idiomaticLedger -Destination $reinitLedger -Force
        $null = Invoke-DocfxValidator -RepoRoot $repo -ExtraArgs @('--operation', 'repair', '--uid', $stfUid, '--init-behavioral-ledger', $reinitLedger)
        $reinitDoc = Get-Content -LiteralPath $reinitLedger -Raw | ConvertFrom-Json
        if ($reinitDoc.examples[0].disposition -ne 'unreviewed' -or @($reinitDoc.examples[0].findings).Count -ne 1) {
            throw "Re-init after candidate drift should reset disposition to unreviewed while preserving findings: $($reinitDoc.examples[0] | ConvertTo-Json -Compress)"
        }
    } finally {
        Remove-Item -LiteralPath $extraExtFile -Force -ErrorAction SilentlyContinue
    }

    # =========================================================================
    # PART 4: Conditional IsPackable & MSBuild project metadata evaluation
    # =========================================================================
    $metaRepo = Join-Path $workRoot 'conditional-ispackable-repo'
    New-Item -ItemType Directory -Path "$metaRepo/docs" -Force | Out-Null

    # Cuemon-style root Directory.Build.props with conditional IsPackable=false blocks for test/benchmark/tooling projects!
    Write-Utf8File "$metaRepo/Directory.Build.props" @'
<Project>
  <PropertyGroup>
    <IsTestProject>$(MSBuildProjectName.EndsWith('Tests'))</IsTestProject>
    <IsBenchmarkProject>$(MSBuildProjectName.EndsWith('Benchmarks'))</IsBenchmarkProject>
    <IsSourceProject>$(MSBuildProjectDirectory.ToLower().StartsWith('$(MSBuildThisFileDirectory.ToLower())src'))</IsSourceProject>
    <IsToolingProject>$(MSBuildProjectDirectory.ToLower().StartsWith('$(MSBuildThisFileDirectory.ToLower())tooling'))</IsToolingProject>
  </PropertyGroup>
  <PropertyGroup Condition="'$(IsSourceProject)' == 'true'">
    <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
  </PropertyGroup>
  <PropertyGroup Condition="'$(IsTestProject)' == 'true'">
    <TargetFrameworks>net10.0;net48</TargetFrameworks>
    <IsPackable>false</IsPackable>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <PropertyGroup Condition="'$(IsBenchmarkProject)' == 'true'">
    <TargetFrameworks>net10.0</TargetFrameworks>
    <IsPackable>false</IsPackable>
    <Version>99.0.0</Version>
  </PropertyGroup>
  <PropertyGroup Condition="'$(IsToolingProject)' == 'true'">
    <IsPackable>false</IsPackable>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/Directory.Packages.props" @'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="MinVer" Version="6.0.0" />
    <PackageVersion Include="Shared.Utility" Version="3.2.1" />
  </ItemGroup>
</Project>
'@

    # 4a. Library using MinVer with NO <IsPackable> or <Version> in .csproj -> MUST evaluate IsPackable=true, Version=null, TFMs=[net10.0, netstandard2.0]
    #     Includes a conditional <IsTestProject> block to verify ReadProject honors conditions on the fast path too.
    Write-Utf8File "$metaRepo/src/Pkg.Library/Pkg.Library.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup Condition="'$(Configuration)' == 'NeverMatches'">
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MinVer" PrivateAssets="all" />
    <PackageReference Include="Shared.Utility" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.Library/Clock.cs" @'
namespace Pkg.Library;
public sealed class Clock { public string Now => "ok"; }
'@

    # 4b. Explicit <Version>1.0.0</Version> must stay "1.0.0"
    Write-Utf8File "$metaRepo/src/Pkg.ExplicitOneZero/Pkg.ExplicitOneZero.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.ExplicitOneZero/OneZero.cs" 'namespace Pkg.ExplicitOneZero; public sealed class OneZero {}'

    # 4c. Custom PackageId + explicit Version 2.4.0
    Write-Utf8File "$metaRepo/src/Pkg.Versioned/Pkg.Versioned.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <PackageId>Pkg.CustomId</PackageId>
    <Version>2.4.0</Version>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.Versioned/CustomType.cs" 'namespace Pkg.Versioned; public sealed class CustomType {}'

    # 4d. Truly unpublished project (<IsPackable>false</IsPackable> unconditional)
    Write-Utf8File "$metaRepo/src/Pkg.Unpublished/Pkg.Unpublished.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.Unpublished/InternalHelper.cs" 'namespace Pkg.Unpublished; public sealed class InternalHelper {}'

    # 4e. Executable app (OutputType=Exe, PackAsTool not true) -> IsPackable=false
    Write-Utf8File "$metaRepo/src/Pkg.CliApp/Pkg.CliApp.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.CliApp/CliEntry.cs" 'namespace Pkg.CliApp; public sealed class CliEntry {}'

    # 4f. Packable .NET tool (OutputType=Exe + PackAsTool=true) -> IsPackable=true
    Write-Utf8File "$metaRepo/src/Pkg.DotnetTool/Pkg.DotnetTool.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <PackAsTool>true</PackAsTool>
    <Version>1.5.0</Version>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.DotnetTool/ToolEntry.cs" 'namespace Pkg.DotnetTool; public sealed class ToolEntry {}'

    # 4g. Conditional IsPackable=true when IsSourceProject==true + reversed multi-TFM order (netstandard2.0;net10.0) + conditional FrameworkReference
    Write-Utf8File "$metaRepo/src/Pkg.WebLib/Pkg.WebLib.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
    <IsPackable Condition="'$(IsSourceProject)' == 'true'">true</IsPackable>
    <Version>3.0.0</Version>
  </PropertyGroup>
  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.WebLib/WebService.cs" 'namespace Pkg.WebLib; public sealed class WebService {}'

    # 4h. Explicit IsPackable=true on an Exe (without PackAsTool) -> exercises HasExplicitPackableTrue
    Write-Utf8File "$metaRepo/src/Pkg.ExplicitPackableExe/Pkg.ExplicitPackableExe.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <IsPackable>true</IsPackable>
    <Version>2.0.0</Version>
  </PropertyGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.ExplicitPackableExe/PackableExeEntry.cs" 'namespace Pkg.ExplicitPackableExe; public sealed class PackableExeEntry {}'

    # 4i. Unloadable MSBuild import alongside valid projects -> exercises ContinueOnError + condition-aware XML fallback!
    Write-Utf8File "$metaRepo/src/Pkg.FallbackXml/Pkg.FallbackXml.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="missing-for-xml-fallback-test.props" />
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Version>4.2.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Shared.Utility" />
  </ItemGroup>
</Project>
'@
    Write-Utf8File "$metaRepo/src/Pkg.FallbackXml/FallbackService.cs" 'namespace Pkg.FallbackXml; public sealed class FallbackService {}'

    Write-Utf8File "$metaRepo/docs/Clock.md" @'
---
uid: Pkg.Library.Clock
---
Clock sample.

```csharp
using System;
using Pkg.Library;
using Shared.Utility;

Console.WriteLine(new Clock().Now);
```
'@
    Write-Utf8File "$metaRepo/docs/InternalHelper.md" @'
---
uid: Pkg.Unpublished.InternalHelper
---
Unpublished sample.

```csharp
using System;
using Pkg.Unpublished;

Console.WriteLine(new InternalHelper());
```
'@
    Write-Utf8File "$metaRepo/docfx.json" @'
{
  "metadata": [
    {
      "src": [
        {
          "files": [
            "src/Pkg.Library/Pkg.Library.csproj",
            "src/Pkg.ExplicitOneZero/Pkg.ExplicitOneZero.csproj",
            "src/Pkg.Versioned/Pkg.Versioned.csproj",
            "src/Pkg.Unpublished/Pkg.Unpublished.csproj",
            "src/Pkg.CliApp/Pkg.CliApp.csproj",
            "src/Pkg.DotnetTool/Pkg.DotnetTool.csproj",
            "src/Pkg.WebLib/Pkg.WebLib.csproj",
            "src/Pkg.ExplicitPackableExe/Pkg.ExplicitPackableExe.csproj",
            "src/Pkg.FallbackXml/Pkg.FallbackXml.csproj"
          ]
        }
      ],
      "dest": "api"
    }
  ],
  "build": {
    "content": [{ "files": ["docs/*.md"] }],
    "template": ["default", "modern"],
    "dest": "_site"
  }
}
'@

    $invRes = Invoke-RunActionInventory -RepoRoot $metaRepo
    if ($invRes.ExitCode -ne 0) {
        throw "Run-action inventory failed on conditional IsPackable repo (exit=$($invRes.ExitCode))."
    }
    $projByPkg = @{}
    foreach ($p in @($invRes.Inventory.projects)) {
        $projByPkg[$p.packageId] = $p
    }

    $libP = $projByPkg['Pkg.Library']
    $libHasVersion = $null -ne $libP.PSObject.Properties['version'] -and $null -ne $libP.version
    if (-not $libP.isPackable -or $libHasVersion -or (@($libP.targetFrameworks) -join ';') -ne 'net10.0;netstandard2.0') {
        throw "Pkg.Library evaluated metadata incorrect (conditional IsPackable/TFM/MinVer regression): $($libP | ConvertTo-Json -Compress)"
    }
    $oneZeroP = $projByPkg['Pkg.ExplicitOneZero']
    if (-not $oneZeroP.isPackable -or $oneZeroP.version -ne '1.0.0') {
        throw "Pkg.ExplicitOneZero lost explicit 1.0.0 version: $($oneZeroP | ConvertTo-Json -Compress)"
    }
    $verP = $projByPkg['Pkg.CustomId']
    if ($null -eq $verP -or -not $verP.isPackable -or $verP.version -ne '2.4.0' -or $verP.assemblyName -ne 'Pkg.Versioned') {
        throw "Pkg.Versioned PackageId/Version resolution failed: $($verP | ConvertTo-Json -Compress)"
    }
    if ($projByPkg['Pkg.Unpublished'].isPackable) {
        throw 'Unconditionally non-packable Pkg.Unpublished was misclassified as packable.'
    }
    if ($projByPkg['Pkg.CliApp'].isPackable) {
        throw 'Non-tool Exe Pkg.CliApp was misclassified as packable.'
    }
    if (-not $projByPkg['Pkg.DotnetTool'].isPackable -or $projByPkg['Pkg.DotnetTool'].version -ne '1.5.0') {
        throw "PackAsTool Exe Pkg.DotnetTool was misclassified: $($projByPkg['Pkg.DotnetTool'] | ConvertTo-Json -Compress)"
    }
    if (-not $projByPkg['Pkg.WebLib'].isPackable -or $projByPkg['Pkg.WebLib'].sdk -ne 'Microsoft.NET.Sdk.Web' -or $projByPkg['Pkg.WebLib'].version -ne '3.0.0') {
        throw "Conditional IsPackable/WebLib evaluation failed: $($projByPkg['Pkg.WebLib'] | ConvertTo-Json -Compress)"
    }
    if (-not $projByPkg['Pkg.ExplicitPackableExe'].isPackable -or $projByPkg['Pkg.ExplicitPackableExe'].version -ne '2.0.0') {
        throw "Explicit IsPackable=true Exe was misclassified: $($projByPkg['Pkg.ExplicitPackableExe'] | ConvertTo-Json -Compress)"
    }
    if (-not $projByPkg['Pkg.FallbackXml'].isPackable -or $projByPkg['Pkg.FallbackXml'].version -ne '4.2.0') {
        throw "Condition-aware XML fallback for unloadable project failed: $($projByPkg['Pkg.FallbackXml'] | ConvertTo-Json -Compress)"
    }

    # Verify --framework net10.0 preferred framework evaluation works identically
    $fwInvRes = Invoke-RunActionInventory -RepoRoot $metaRepo -ExtraArgs @('--framework', 'net10.0')
    if ($fwInvRes.ExitCode -ne 0) {
        throw "Run-action inventory with --framework net10.0 failed (exit=$($fwInvRes.ExitCode))."
    }
    $fwWebP = @($fwInvRes.Inventory.projects | Where-Object packageId -eq 'Pkg.WebLib')[0]
    if ($null -eq $fwWebP -or $fwWebP.sdk -ne 'Microsoft.NET.Sdk.Web') {
        throw "Preferred --framework evaluation missed Microsoft.NET.Sdk.Web on Pkg.WebLib: $($fwWebP | ConvertTo-Json -Compress)"
    }

    # Verify dependency resolution on Pkg.Library.Clock resolves Pkg.Library as packable + Shared.Utility@3.2.1 (NO unpublished-project error!)
    $clockEx = @($invRes.Inventory.examples | Where-Object uid -eq 'Pkg.Library.Clock')[0]
    if (@($clockEx.dependencies.missingPackages).Count -ne 0 -or
        ($clockEx.dependencies.dependsOn -notcontains 'Pkg.Library') -or
        ($clockEx.dependencies.dependsOn -notcontains 'Shared.Utility@3.2.1')) {
        throw "Pkg.Library.Clock dependency resolution failed: $($clockEx.dependencies | ConvertTo-Json -Compress)"
    }
    # Verify Pkg.Unpublished.InternalHelper STILL fails with unpublished-project!
    $unpubEx = @($invRes.Inventory.examples | Where-Object uid -eq 'Pkg.Unpublished.InternalHelper')[0]
    if ($unpubEx.dependencies.preflightPassed -or @($unpubEx.dependencies.missingPackages | Where-Object reason -eq 'unpublished-project').Count -eq 0) {
        throw "Pkg.Unpublished must still report unpublished-project: $($unpubEx.dependencies | ConvertTo-Json -Compress)"
    }

    # Verify fast no-build ResolveProjectTargetFrameworks also skips conditional IsTestProject TFM (net48)!
    Write-Utf8File "$metaRepo/AGENTS.md" "<!-- dotnet-docfx-digest:start -->`nManaged`n<!-- dotnet-docfx-digest:end -->`n"
    $fastMeta = Invoke-DocfxValidator -RepoRoot $metaRepo -ExtraArgs @('--uid', 'Pkg.Library.Clock')
    if ($fastMeta.Report.summary.processes.dotnet -ne 0 -or $fastMeta.Report.summary.processes.msbuild -ne 0) {
        throw "Fast path must not launch dotnet/msbuild: $($fastMeta.Report.summary.processes | ConvertTo-Json -Compress)"
    }
    if ($fastMeta.Report.summary.discoveredFrameworks -contains 'net48') {
        throw "No-build fallback leaked conditional IsTestProject TFM net48 into library frameworks: $($fastMeta.Report.summary.discoveredFrameworks | ConvertTo-Json -Compress)"
    }

    Write-Host 'All consumer API discovery, indirect target usage, behavioral candidate assessment, and conditional IsPackable regressions passed.'
} finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit 0
