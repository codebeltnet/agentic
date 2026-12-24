using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Docfx.Tests.ConsumerApiScenario;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// The Cuemon-shaped multi-project repository of the consumer API scenarios. Every scenario class owns one, so they can run in parallel.
/// </summary>
internal sealed class ConsumerApiScenario : IDisposable
{
    public const string stfUid = "Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter";
    public const string auditUid = "Demo.AspNetCore.Mvc.Filters.AuditFilter";
    public const string widgetUid = "Demo.AspNetCore.Mvc.Widgets.Widget";
    public const string pipelineUid = "Demo.AspNetCore.Mvc.Widgets.Pipeline`1";

    public const string brokenUnrelatedMd = """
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
        """;

    public const string idiomaticStfMd = """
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
        """;

    public const string mvcCallbackMd = """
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
        """;

    public const string outsideCompanionMd = """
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
        """;

    private readonly TempDirectory repoDir = new();

    internal TempDirectory Ledgers { get; } = new();

    public string Root => repoDir.Path;

    public string ServerTimingPage { get; private set; } = string.Empty;

    public string WidgetPage { get; private set; } = string.Empty;

    public string UnrelatedPage { get; private set; } = string.Empty;

    public string Combine(params string[] segments) => repoDir.Combine(segments);

    public static async Task<ConsumerApiScenario> CreateAsync(CancellationToken ct)
    {
        DocfxEnvironment.RequireDocfxCli();
        var repository = new ConsumerApiScenario();
        try
        {
            repository.WriteSources();
            await DocfxEnvironment.RunAgentsAsync(repository.Root, ct);
            await DocfxEnvironment.InitGitRepoAsync(repository.Root, ct);
            return repository;
        }
        catch
        {
            repository.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        repoDir.Dispose();
        Ledgers.Dispose();
    }

    private void WriteSources()
    {
        repoDir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);

        // Project 1: Demo.AspNetCore
        repoDir.Write("src/Demo.AspNetCore/Demo.AspNetCore.csproj", """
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
            """);
        repoDir.Write("src/Demo.AspNetCore/Diagnostics/ServerTiming.cs", """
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
            """);

        // Project 2: Demo.AspNetCore.Mvc
        repoDir.Write("src/Demo.AspNetCore.Mvc/Demo.AspNetCore.Mvc.csproj", """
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
            """);
        repoDir.Write("src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs", """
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
            """);
        repoDir.Write("src/Demo.AspNetCore.Mvc/Filters/AuditFilter.cs", """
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

                // Negative controls
                /// <summary>Metadata-only inspection of AuditFilter.</summary>
                public static string MetadataOnlyTypeOf() => typeof(AuditFilter).Name;
                /// <summary>Throw-only stub.</summary>
                public static AuditFilter ThrowOnlyFactory() => throw new NotImplementedException();
                /// <summary>Default-null stub.</summary>
                public static AuditFilter DefaultNullFactory() => default!;
                /// <summary>Logger helper.</summary>
                public static ILogger LogHelper(ILoggerFactory factory) => factory.CreateLogger<AuditFilter>();
            }
            """);
        repoDir.Write("src/Demo.AspNetCore.Mvc/Widgets/Widget.cs", """
            using System;
            using System.Threading.Tasks;

            namespace Demo.AspNetCore.Mvc.Widgets;

            /// <summary>Widget kind enum.</summary>
            public enum WidgetKind { Standard, Premium }

            /// <summary>Represents a configurable widget.</summary>
            public class Widget
            {
                /// <summary>Initializes a widget.</summary>
                public Widget(string name) => Name = name;
                /// <summary>Gets the widget name.</summary>
                public string Name { get; }
            }

            /// <summary>Subclass whose fluent method returns base Widget.</summary>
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

            /// <summary>Guard helper throwing WidgetException.</summary>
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
                /// <summary>Creates a named widget through an internal helper.</summary>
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

            /// <summary>Instance-receiver extensions on Widget.</summary>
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

            /// <summary>Two-type-parameter pipeline sibling.</summary>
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
            """);

        // Non-packable sibling reverse-dependent project under src/
        repoDir.Write("src/Demo.InternalApp/Demo.InternalApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Demo.AspNetCore.Mvc\Demo.AspNetCore.Mvc.csproj" />
              </ItemGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.InternalApp/InternalExtensions.cs", """
            using Demo.AspNetCore.Mvc.Filters.Diagnostics;
            using Microsoft.AspNetCore.Mvc.Filters;
            namespace Demo.InternalApp;
            public static class InternalExtensions
            {
                public static IFilterMetadata AddInternalOnlyTiming(this FilterCollection filters) => filters.Add<ServerTimingFilter>();
            }
            """);

        // Project 3: Demo.Extensions.AspNetCore
        repoDir.Write("src/Demo.Extensions.AspNetCore/Demo.Extensions.AspNetCore.csproj", """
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
            """);
        repoDir.Write("src/Demo.Extensions.AspNetCore/Diagnostics/ServiceCollectionExtensions.cs", """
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

            /// <summary>Application builder extensions for ServerTimingMiddleware.</summary>
            public static class ApplicationBuilderExtensions
            {
                /// <summary>Registers ServerTimingMiddleware.</summary>
                public static IApplicationBuilder UseServerTiming(this IApplicationBuilder app)
                    => app.UseMiddleware<ServerTimingMiddleware>();
            }
            """);

        // Project 4: Demo.Extensions.AspNetCore.Mvc
        repoDir.Write("src/Demo.Extensions.AspNetCore.Mvc/Demo.Extensions.AspNetCore.Mvc.csproj", """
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
            """);
        repoDir.Write("src/Demo.Extensions.AspNetCore.Mvc/Filters/FilterCollectionExtensions.cs", """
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
            """);

        // Project 5: Demo.CompanionOutsideDocfx (NOT in docfx.json)
        repoDir.Write("src/Demo.CompanionOutsideDocfx/Demo.CompanionOutsideDocfx.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Version>1.0.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Demo.AspNetCore.Mvc\Demo.AspNetCore.Mvc.csproj" />
              </ItemGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.CompanionOutsideDocfx/CompanionMvcExtensions.cs", """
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
            """);

        // Project 6: Demo.Unrelated
        repoDir.Write("src/Demo.Unrelated/Demo.Unrelated.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.Unrelated/UnrelatedTypes.cs", """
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

                /// <summary>Registers the colliding Demo.Unrelated.ServerTimingFilter.</summary>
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
            """);

        repoDir.Write(".docfx/docfx.json", """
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
            """);
        repoDir.Write(".docfx/includes/availability.md", "Available on .NET 10.0.\n");
        repoDir.Write(".docfx/api/namespaces/Demo.AspNetCore.Mvc.Filters.Diagnostics.md", """
            ---
            uid: Demo.AspNetCore.Mvc.Filters.Diagnostics
            summary: *content
            ---
            The `Demo.AspNetCore.Mvc.Filters.Diagnostics` namespace profiles MVC action execution and emits `Server-Timing` headers. Start with `ServerTimingFilter`.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        repoDir.Write(".docfx/api/namespaces/Demo.AspNetCore.Mvc.Filters.md", """
            ---
            uid: Demo.AspNetCore.Mvc.Filters
            summary: *content
            ---
            The `Demo.AspNetCore.Mvc.Filters` namespace registers audit filters in a pipeline. Start with `AuditFilter` or `AuditFilterExtensions`.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        repoDir.Write(".docfx/api/namespaces/Demo.AspNetCore.Mvc.Widgets.md", """
            ---
            uid: Demo.AspNetCore.Mvc.Widgets
            summary: *content
            ---
            The `Demo.AspNetCore.Mvc.Widgets` namespace creates and configures widgets and typed pipelines. Start with `WidgetFactory` or `Pipeline` (`Pipeline<T>`), and choose among the generic `Pipeline` arity overloads depending on how many stage values your workflow carries.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        repoDir.Write(".docfx/api/types/Demo.AspNetCore.Mvc.Widgets.Pipeline`1.md", """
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
            """);

        const string manualStfMd = """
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
            """;
        ServerTimingPage = repoDir.Write(".docfx/api/types/Demo.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter.md", manualStfMd);

        repoDir.Write(".docfx/api/types/Demo.AspNetCore.Mvc.Filters.AuditFilter.md", """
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
            """);

        const string goodWidgetMd = """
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
            """;
        WidgetPage = repoDir.Write(".docfx/api/types/Demo.AspNetCore.Mvc.Widgets.Widget.md", goodWidgetMd);

        UnrelatedPage = repoDir.Write(".docfx/api/types/Demo.Unrelated.BrokenUnrelated.md", brokenUnrelatedMd);
    }
}

/// <summary>Scoped consumer API discovery, and recognition of direct and callback-based target usage.</summary>
public sealed partial class ConsumerApiReachableUsageTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"^src/Demo\.Extensions\.AspNetCore\.Mvc/Filters/FilterCollectionExtensions\.cs:\d+$")]
    private static partial Regex FilterExtLocationRegex();

    [GeneratedRegex(@"^1 target\(s\), (\d+) project\(s\), (\d+) file\(s\) parsed")]
    private static partial Regex DiscoveryDetailRegex();

    [Fact]
    public async Task DiscoveryAndCallbacks_ShouldRecognizeReachableConsumerUsageAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repository = await ConsumerApiScenario.CreateAsync(ct);
        var repo = repository.Root;
        var ledgerDir = repository.Ledgers;
        var stfPage = repository.ServerTimingPage;
        var unrelatedPage = repository.UnrelatedPage;

        // 1A. Scoped discovery on ServerTimingFilter (fast path: dotnet=0, msbuild=0)
        var stfQueue = ledgerDir.Combine("stf-queue.md");
        var stfFast = DocfxInProcess.Run(repo, "--uid", stfUid, "--assessment-queue", stfQueue);
        Assert.Equal(0, stfFast.ExitCode);
        Assert.Equal(0, DocfxReportAssert.Summary(stfFast.Report)["processes"]!["dotnet"]!.GetValue<int>());
        Assert.Equal(0, DocfxReportAssert.Summary(stfFast.Report)["processes"]!["msbuild"]!.GetValue<int>());
        Assert.Equal(["src/Demo.AspNetCore.Mvc/Demo.AspNetCore.Mvc.csproj"],
            stfFast.Report["scope"]!["selectedProjects"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var stfCandEntry = stfFast.Report["consumerApiCandidates"]!.AsArray().Single(c => c!["uid"]!.GetValue<string>() == stfUid)!.AsObject();
        var cands = stfCandEntry["candidates"]!.AsArray().Select(c => c!.AsObject()).ToList();
        var candIds = cands.Select(c => c["methodIdentity"]!.GetValue<string>()).ToArray();

        var filterExtCand = cands.Single(c => c["methodIdentity"]!.GetValue<string>().Contains("FilterCollectionExtensions.AddServerTiming(", StringComparison.Ordinal) &&
                                              c["methodIdentity"]!.GetValue<string>().Contains("FilterCollection)", StringComparison.Ordinal));
        Assert.Equal("direct", filterExtCand["relationshipScope"]!.GetValue<string>());
        Assert.True(filterExtCand["indirectUsageEligible"]!.GetValue<bool>());
        Assert.Equal("Demo.Extensions.AspNetCore.Mvc", filterExtCand["owningPackage"]!.GetValue<string>());
        Assert.Matches(FilterExtLocationRegex(), filterExtCand["sourceLocation"]!.GetValue<string>());

        var attrCand = cands.Single(c => c["methodIdentity"]!.GetValue<string>().Contains("ServerTimingAttribute.CreateInstance(", StringComparison.Ordinal));
        Assert.Equal("direct", attrCand["relationshipScope"]!.GetValue<string>());
        Assert.Equal("constructs", attrCand["relationshipKind"]!.GetValue<string>());
        Assert.True(attrCand["indirectUsageEligible"]!.GetValue<bool>());

        var outsideCand = cands.Single(c => c["methodIdentity"]!.GetValue<string>().Contains("CompanionMvcExtensions.AddCompanionTiming(", StringComparison.Ordinal));
        Assert.Equal("direct", outsideCand["relationshipScope"]!.GetValue<string>());
        Assert.True(outsideCand["indirectUsageEligible"]!.GetValue<bool>());
        Assert.Equal("Demo.CompanionOutsideDocfx", outsideCand["owningPackage"]!.GetValue<string>());

        var svcExtCands = cands.Where(c => c["declaringType"]!.GetValue<string>() == "Demo.Extensions.AspNetCore.Diagnostics.ServiceCollectionExtensions").ToList();
        Assert.True(svcExtCands.Count >= 3);
        Assert.All(svcExtCands, c =>
        {
            Assert.Equal("related", c["relationshipScope"]!.GetValue<string>());
            Assert.False(c["indirectUsageEligible"]!.GetValue<bool>());
        });

        foreach (var forbidden in new[] { "ServerTiming.AddServerTiming", "ApplicationBuilderExtensions.UseServerTiming", "Demo.Unrelated", "AddCollidingFilter", "AddInternalOnlyTiming" })
        {
            Assert.DoesNotContain(candIds, id => id.Contains(forbidden, StringComparison.Ordinal));
        }

        var discoveryPhase = DocfxReportAssert.Summary(stfFast.Report)["phases"]!.AsArray()
            .Single(p => p!["name"]!.GetValue<string>() == "consumer api discovery")!.AsObject();
        var phaseMatch = DiscoveryDetailRegex().Match(discoveryPhase["detail"]!.GetValue<string>());
        Assert.True(phaseMatch.Success, $"Unexpected phase detail: {discoveryPhase.ToJsonString()}");
        Assert.True(int.Parse(phaseMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) <= 5);
        Assert.True(int.Parse(phaseMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) <= 6);

        var stfQueueText = await File.ReadAllTextAsync(stfQueue, ct);
        Assert.Contains("## Related Consumer API Candidates", stfQueueText, StringComparison.Ordinal);
        Assert.Contains("FilterCollectionExtensions.AddServerTiming", stfQueueText, StringComparison.Ordinal);

        // 1B. Indirect target usage: valid companion calls, MVC callback, outside companion, negative & positive cases
        await File.WriteAllTextAsync(stfPage, idiomaticStfMd, new UTF8Encoding(false), ct);
        // Build the 6-project API model once and compile all four representative consumer examples in a single batch.
        var batchRes = DocfxInProcess.Run(
            repo,
            "--uid", stfUid,
            "--uid", auditUid,
            "--uid", widgetUid,
            "--uid", pipelineUid,
            "--build-api-model",
            "--validate-samples");
        DocfxReportAssert.NoError(batchRes.Report, "FAMILY_ANCHOR_EXAMPLE_MISSING");
        DocfxReportAssert.NoError(batchRes.Report, "EXAMPLE_TARGET_NOT_USED");
        DocfxReportAssert.NoError(batchRes.Report, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(0, batchRes.ExitCode);
        Assert.Equal(4, DocfxReportAssert.Summary(batchRes.Report)["samplesCompiled"]!.GetValue<int>());
        var auditCandNames = batchRes.Report["consumerApiCandidates"]!.AsArray()
            .Single(c => c!["uid"]!.GetValue<string>() == auditUid)!["candidates"]!.AsArray()
            .Select(c => c!["methodName"]!.GetValue<string>()).ToArray();
        foreach (var expected in new[] { "AddAuditFilter", "AddAuditByTypeOf", "AddAuditByDescriptor", "AddAuditByNew", "AddAuditDelegated" })
        {
            Assert.Contains(expected, auditCandNames);
        }
        foreach (var excluded in new[] { "MetadataOnlyTypeOf", "ThrowOnlyFactory", "DefaultNullFactory", "LogHelper" })
        {
            Assert.DoesNotContain(excluded, auditCandNames);
        }
        var widgetCandNames = batchRes.Report["consumerApiCandidates"]!.AsArray()
            .Single(c => c!["uid"]!.GetValue<string>() == widgetUid)!["candidates"]!.AsArray()
            .Select(c => c!["methodName"]!.GetValue<string>()).ToArray();
        foreach (var exp in new[] { "Create", "CreateViaInternal", "CreateAsync", "Build" })
        {
            Assert.Contains(exp, widgetCandNames);
        }
        foreach (var forb in new[] { "Normalize", "CreateCore", "AsBaseWidget" })
        {
            Assert.DoesNotContain(forb, widgetCandNames);
        }

        await File.WriteAllTextAsync(stfPage, mvcCallbackMd, new UTF8Encoding(false), ct);
        try
        {
            foreach (var unrelatedChanged in new[] { false, true })
            {
                if (unrelatedChanged)
                {
                    var edited = brokenUnrelatedMd
                        .Replace("using Demo.Unrelated;", "using System;\nusing Demo.Unrelated;", StringComparison.Ordinal)
                        .Replace("THIS_DOES_NOT_COMPILE(b.Tag);", "Console.WriteLine(b.Tag);", StringComparison.Ordinal);
                    await File.WriteAllTextAsync(unrelatedPage, edited, new UTF8Encoding(false), ct);
                }

                foreach (var scopeKind in new[] { "uid", "repository" })
                {
                    // Reuse the already-built API model DLLs; compile samples on the two distinct boundaries
                    // (uid-scoped while unrelated page is broken; repository-wide once unrelated page is repaired).
                    var compileThisCell = (!unrelatedChanged && scopeKind == "uid") || (unrelatedChanged && scopeKind == "repository");
                    var args = new List<string> { "--operation", "repair-csrun", "--init-behavioral-ledger", ledgerDir.Combine($"mvc-callback-{scopeKind}.json") };
                    if (compileThisCell)
                    {
                        args.Add("--validate-samples");
                    }
                    if (scopeKind == "uid")
                    {
                        args.Add("--uid");
                        args.Add(stfUid);
                    }

                    var cb = DocfxInProcess.Run(repo, args.ToArray()).Report;
                    var eligible = cb["consumerApiCandidates"]!.AsArray()
                        .Single(c => c!["uid"]!.GetValue<string>() == stfUid)!["candidates"]!.AsArray()
                        .Count(c =>
                            c!["declaringType"]!.GetValue<string>() == "Demo.Extensions.AspNetCore.Mvc.Filters.FilterCollectionExtensions" &&
                            c["methodName"]!.GetValue<string>() == "AddServerTiming" &&
                            c["indirectUsageEligible"]!.GetValue<bool>());
                    Assert.Equal(1, eligible);
                    Assert.Equal(scopeKind, cb["scope"]!["scopeKind"]!.GetValue<string>());
                    if (compileThisCell)
                    {
                        Assert.True(DocfxReportAssert.Summary(cb)["samplesCompiled"]!.GetValue<int>() >= 1);
                    }
                    var targetErrors = DocfxReportAssert.ErrorObjects(cb)
                        .Where(e => e["path"]?.GetValue<string>() == $".docfx/api/types/{stfUid}.md" && e["code"]?.GetValue<string>() != "BEHAVIORAL_REVIEW_INCOMPLETE")
                        .ToList();
                    Assert.Empty(targetErrors);
                }
            }
        }
        finally
        {
            await File.WriteAllTextAsync(unrelatedPage, brokenUnrelatedMd, new UTF8Encoding(false), ct);
        }

        const string controllerReg = "builder.Services.AddControllers(options => { options.Filters.AddServerTiming(); });";
        var noopMd = mvcCallbackMd
            .Replace(controllerReg, "builder.Services.AddControllers();\nAddControllers(builder.Services, options => { options.Filters.AddServerTiming(); });", StringComparison.Ordinal)
            .Replace("Console.WriteLine($\"Filters={mvcOptions.Filters.Count}\");", "Console.WriteLine($\"Filters={mvcOptions.Filters.Count}\");\n\nstatic void AddControllers(IServiceCollection services, Action<MvcOptions> configure) { }", StringComparison.Ordinal);
        await File.WriteAllTextAsync(stfPage, noopMd, new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", stfUid).Report, "EXAMPLE_TARGET_NOT_USED", "noop callback");

        (string Name, string Replacement)[] unreachableCallbacks =
        [
            ("registration in dead branch", $"builder.Services.AddControllers();\nif (false) {{ {controllerReg} }}"),
            ("registration after early return", $"return;\n{controllerReg}"),
            ("filter invocation after early return", controllerReg.Replace("options.Filters.AddServerTiming();", "return; options.Filters.AddServerTiming();", StringComparison.Ordinal)),
        ];
        foreach (var (name, replacement) in unreachableCallbacks)
        {
            await File.WriteAllTextAsync(stfPage, mvcCallbackMd.Replace(controllerReg, replacement, StringComparison.Ordinal), new UTF8Encoding(false), ct);
            DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", stfUid).Report, "EXAMPLE_TARGET_NOT_USED", name);
        }
    }
}

/// <summary>Indirect target usage through companion packages, with the rejected and accepted usage shapes.</summary>
public sealed class ConsumerApiIndirectUsageTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task IndirectUsage_ShouldAcceptOnlyReachableCompanionCallsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repository = await ConsumerApiScenario.CreateAsync(ct);
        var repo = repository.Root;
        var stfPage = repository.ServerTimingPage;

        await File.WriteAllTextAsync(stfPage, outsideCompanionMd, new UTF8Encoding(false), ct);
        var stfOutside = DocfxInProcess.Run(repo, "--uid", stfUid, "--build-api-model", "--validate-samples");
        DocfxReportAssert.NoError(stfOutside.Report, "EXAMPLE_TARGET_NOT_USED");
        DocfxReportAssert.NoError(stfOutside.Report, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(0, stfOutside.ExitCode);
        Assert.Equal(1, DocfxReportAssert.Summary(stfOutside.Report)["samplesCompiled"]!.GetValue<int>());

        (string Name, string Code)[] negativeStfCases =
        [
            ("related-only setup lambda", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Diagnostics;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.Extensions.DependencyInjection;\nvar services = new ServiceCollection();\nservices.AddServerTiming(options => { options.UseTimeMeasureProfiler = true; });\nConsole.WriteLine($\"Count={services.Count}\");"),
            ("related-only 0-arg with Filters imported", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Diagnostics;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.Extensions.DependencyInjection;\nvar services = new ServiceCollection();\nservices.AddServerTiming();\nConsole.WriteLine($\"Count={services.Count}\");"),
            ("unrelated same-name method", "// Program.cs\nusing System;\nusing Demo.Unrelated;\nvar builder = new FakeBuilder().AddServerTiming();\nConsole.WriteLine($\"Steps={builder.Steps.Count}\");"),
            ("colliding symbol identity", "// Program.cs\nusing System;\nusing Demo.Unrelated;\nvar builder = new FakeBuilder().AddCollidingFilter();\nConsole.WriteLine($\"Steps={builder.Steps.Count}\");"),
            ("locally declared fake AddServerTiming", "// Program.cs\nusing System;\nAddServerTiming();\nConsole.WriteLine(\"done\");\nstatic void AddServerTiming() => Console.WriteLine(\"fake\");"),
            ("comment string and nameof only", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\n// options.Filters.AddServerTiming();\nvar label = nameof(FilterCollectionExtensions.AddServerTiming);\nConsole.WriteLine($\"Method={label} options.Filters.AddServerTiming()\");"),
            ("uncalled local helper", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.AspNetCore.Mvc.Filters;\nConsole.WriteLine(\"never called\");\nstatic void DeadHelper(FilterCollection filters) => filters.AddServerTiming();"),
            ("dead if(false)", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.AspNetCore.Mvc;\nvar mvcOptions = new MvcOptions();\nif (false) { mvcOptions.Filters.AddServerTiming(); }\nConsole.WriteLine($\"Filters={mvcOptions.Filters.Count}\");"),
            ("dead while(false)", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.AspNetCore.Mvc;\nvar mvcOptions = new MvcOptions();\nwhile (false) { mvcOptions.Filters.AddServerTiming(); }\nConsole.WriteLine($\"Filters={mvcOptions.Filters.Count}\");"),
            ("unresolved external receiver competing AddServerTiming", "// Program.cs\nusing System;\nusing Demo.Extensions.AspNetCore.Diagnostics;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nExternalUnknownBuilder builder = default!;\nbuilder.AddServerTiming();\nConsole.WriteLine(\"done\");"),
            ("unresolved external receiver without import", "// Program.cs\nusing System;\nExternalUnknownBuilder builder = default!;\nbuilder.AddCompanionTiming();\nConsole.WriteLine(\"done\");"),
            ("unresolved external receiver wrong arity", "// Program.cs\nusing System;\nusing Demo.CompanionOutsideDocfx;\nExternalUnknownBuilder builder = default!;\nbuilder.AddCompanionTiming(1, 2, 3);\nConsole.WriteLine(\"done\");"),
        ];
        foreach (var (name, code) in negativeStfCases)
        {
            await File.WriteAllTextAsync(stfPage, $"---\nuid: {stfUid}\nexample:\n- *content\n---\nThe following standalone program tests negative rejection for {name} and prints output.\n\n```csharp\n{code}\n```\n", new UTF8Encoding(false), ct);
            DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", stfUid).Report, "EXAMPLE_TARGET_NOT_USED", name);
        }

        (string Name, string Code)[] positiveStfCases =
        [
            ("called helper reachable from Main", "using System;\nusing Demo.Extensions.AspNetCore.Mvc.Filters;\nusing Microsoft.AspNetCore.Mvc;\nnamespace Samples;\npublic static class Program\n{\n    public static void Main()\n    {\n        var mvcOptions = new MvcOptions();\n        ConfigureFilters(mvcOptions);\n        Console.WriteLine($\"Filters={mvcOptions.Filters.Count}\");\n    }\n    private static void ConfigureFilters(MvcOptions options) => options.Filters.AddServerTiming();\n}"),
            ("unresolved external receiver with unambiguous companion import", "// Program.cs\nusing System;\nusing Demo.CompanionOutsideDocfx;\nExternalUnknownBuilder builder = default!;\nbuilder.AddCompanionTiming();\nConsole.WriteLine(\"configured\");"),
        ];
        foreach (var (name, code) in positiveStfCases)
        {
            await File.WriteAllTextAsync(stfPage, $"---\nuid: {stfUid}\nexample:\n- *content\n---\nThe following example tests positive indirect recognition for {name} and prints output.\n\n```csharp\n{code}\n```\n", new UTF8Encoding(false), ct);
            DocfxReportAssert.NoError(DocfxInProcess.Run(repo, "--uid", stfUid).Report, "EXAMPLE_TARGET_NOT_USED", name);
        }
    }
}

/// <summary>Factory and builder usage of a documented type, non-candidate exclusions and preserved placeholder rejections.</summary>
public sealed class ConsumerApiFactoryUsageTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task FactoryUsage_ShouldRequireAConsumedResultAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repository = await ConsumerApiScenario.CreateAsync(ct);
        var repo = repository.Root;
        var widgetPage = repository.WidgetPage;

        // 2. Non-candidate exclusions (exception & enum) and async static-import factory call
        var exDisc = DocfxInProcess.Run(repo, "--uid", "Demo.AspNetCore.Mvc.Widgets.WidgetException").Report;
        Assert.DoesNotContain(exDisc["consumerApiCandidates"]?.AsArray() ?? [], c => c!["uid"]!.GetValue<string>() == "Demo.AspNetCore.Mvc.Widgets.WidgetException");
        var enumDisc = DocfxInProcess.Run(repo, "--uid", "Demo.AspNetCore.Mvc.Widgets.WidgetKind").Report;
        Assert.DoesNotContain(enumDisc["consumerApiCandidates"]?.AsArray() ?? [], c => c!["uid"]!.GetValue<string>() == "Demo.AspNetCore.Mvc.Widgets.WidgetKind");

        await File.WriteAllTextAsync(widgetPage, """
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
            """, new UTF8Encoding(false), ct);
        var asyncWidgetRes = DocfxInProcess.Run(repo, "--uid", widgetUid, "--build-api-model", "--validate-samples");
        DocfxReportAssert.NoError(asyncWidgetRes.Report, "EXAMPLE_TARGET_NOT_USED");
        Assert.Equal(0, asyncWidgetRes.ExitCode);
        Assert.Equal(1, DocfxReportAssert.Summary(asyncWidgetRes.Report)["samplesCompiled"]!.GetValue<int>());

        (string Name, string Code)[] unusedWidgetCases =
        [
            ("bare statement factory call", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\nWidgetFactory.Create(\"alpha\");\nConsole.WriteLine(\"done\");"),
            ("discarded factory call", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\n_ = WidgetFactory.Create(\"alpha\");\nConsole.WriteLine(\"done\");"),
            ("discarded awaited async factory call", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\n_ = await WidgetFactory.CreateAsync(\"alpha\");\nConsole.WriteLine(\"done\");"),
            ("assigned to unreferenced local", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\nvar unused = WidgetFactory.Create(\"alpha\");\nConsole.WriteLine(\"other\");"),
            ("uncalled private helper", "using System;\nusing Demo.AspNetCore.Mvc.Widgets;\nnamespace Samples;\npublic sealed class Demo { public void Run() => Console.WriteLine(\"ok\"); private static void Hidden() { var w = WidgetFactory.Create(\"x\"); Console.WriteLine(w.Name); } }"),
            ("typeof/nameof metadata-only", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\nConsole.WriteLine(typeof(Widget).Name + nameof(Widget));"),
            ("expression-bodied MVC callback discarding factory result", "// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\nusing Microsoft.AspNetCore.Mvc;\nusing Microsoft.Extensions.DependencyInjection;\nusing Microsoft.Extensions.Options;\nvar services = new ServiceCollection();\nservices.AddControllers(_ => WidgetFactory.Create(\"alpha\"));\nusing var provider = services.BuildServiceProvider();\nConsole.WriteLine(provider.GetRequiredService<IOptions<MvcOptions>>().Value.Filters.Count);"),
        ];
        foreach (var (name, code) in unusedWidgetCases)
        {
            await File.WriteAllTextAsync(widgetPage, $"---\nuid: {widgetUid}\nexample:\n- *content\n---\nThe following example tests unused/metadata rejection for {name} and prints output.\n\n```csharp\n{code}\n```\n", new UTF8Encoding(false), ct);
            DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", widgetUid).Report, "EXAMPLE_TARGET_NOT_USED", name);
        }

        await File.WriteAllTextAsync(widgetPage, "---\nuid: Demo.AspNetCore.Mvc.Widgets.Widget\nexample:\n- *content\n---\nThe following standalone program inspects the runtime type name of a widget created via the factory.\n\n```csharp\n// Program.cs\nusing System;\nusing Demo.AspNetCore.Mvc.Widgets;\nvar item = WidgetFactory.Create(\"alpha\");\nConsole.WriteLine(item.GetType().Name);\n```\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", widgetUid).Report, "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME");

        await File.WriteAllTextAsync(widgetPage, "---\nuid: Demo.AspNetCore.Mvc.Widgets.Widget\nexample:\n- *content\n---\nThe following example demonstrates the documented type via reflection lookup.\n\n```csharp\n// Program.cs\nusing System;\nvar t = Type.GetType(\"Demo.AspNetCore.Mvc.Widgets.Widget\");\nConsole.WriteLine(t);\n```\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", widgetUid).Report, "EXAMPLE_PLACEHOLDER");

        await File.WriteAllTextAsync(widgetPage, "---\nuid: Demo.AspNetCore.Mvc.Widgets.Widget\nexample:\n- *content\n---\nThe following standalone program loads a widget type by reflection metadata lookup.\n\n```csharp\n// Program.cs\nusing System;\nvar t = Type.GetType(\"Demo.AspNetCore.Mvc.Widgets.Widget\");\nConsole.WriteLine(t is not null);\n```\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", widgetUid).Report, "EXAMPLE_REFLECTION_ONLY");

        await File.WriteAllTextAsync(widgetPage, "---\nuid: Demo.AspNetCore.Mvc.Widgets.Widget\nexample:\n- *content\n---\nThe following class parks a widget in a default holder property.\n\n```csharp\nusing Demo.AspNetCore.Mvc.Widgets;\nnamespace Samples;\npublic sealed class HolderSample\n{\n    public Widget Current { get; } = default!;\n    public string DescribeName() => Current.Name;\n}\n```\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--uid", widgetUid).Report, "EXAMPLE_DEFAULT_PLACEHOLDER");
    }
}

/// <summary>Behavioral ledger assessment of consumer API candidates.</summary>
public sealed class ConsumerApiLedgerAssessmentTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task LedgerAssessment_ShouldRequireACandidateRationaleAndRejectStaleEvidenceAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repository = await ConsumerApiScenario.CreateAsync(ct);
        var repo = repository.Root;
        var ledgerDir = repository.Ledgers;
        var stfPage = repository.ServerTimingPage;

        var stfLedger = ledgerDir.Combine("stf-ledger.json");
        var evidenceLog = ledgerDir.Write("stf-evidence.log", "Filters=1\n");

        var initRes = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--init-behavioral-ledger", stfLedger).Report;
        DocfxReportAssert.HasError(initRes, "BEHAVIORAL_REVIEW_INCOMPLETE");
        Assert.Equal(1, DocfxReportAssert.Summary(initRes)["examplesInScope"]!.GetValue<int>());
        var ledgerDoc = BehavioralTestSupport.CloneLedger(stfLedger);
        Assert.Single(ledgerDoc["examples"]!.AsArray());
        Assert.True(ledgerDoc["examples"]![0]!["consumerApiCandidates"]!.AsArray().Count >= 5);
        Assert.False(string.IsNullOrWhiteSpace(ledgerDoc["examples"]![0]!["consumerApiCandidatesSha256"]?.GetValue<string>()));

        // 3a. Without assessing candidates -> BEHAVIORAL_EVIDENCE_MISSING
        var noAssessPath = ledgerDir.Combine("stf-no-assess.json");
        var noAssess = BehavioralTestSupport.CloneLedger(stfLedger);
        var ex0 = noAssess["examples"]![0]!.AsObject();
        ex0["documentedOperation"] = "ServerTimingFilter MVC registration";
        ex0["consumerScenario"] = "Registers ServerTimingFilter in MvcOptions and verifies filter registration.";
        ex0["authoritativeEvidence"] = "src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs";
        ex0["expectedObservation"] = "Prints Filters=1 after adding ServerTimingFilter.";
        ex0["actualObservation"] = "Observed stdout line Filters=1 matching expectation.";
        ex0["observationEvidencePath"] = evidenceLog;
        ex0["executionCommand"] = "dotnet run --file Program.cs";
        ex0["disposition"] = "verified-behavior";
        BehavioralTestSupport.SaveLedger(noAssessPath, noAssess);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", noAssessPath).Report, "BEHAVIORAL_EVIDENCE_MISSING");

        // 3b. Bare candidate names without rationale -> still fails
        var thinAssessPath = ledgerDir.Combine("stf-thin-assess.json");
        var thinAssess = BehavioralTestSupport.CloneLedger(noAssessPath);
        thinAssess["examples"]![0]!["authoritativeEvidence"] = "src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs; FilterCollectionExtensions.AddServerTiming; ServiceCollectionExtensions.AddServerTiming";
        BehavioralTestSupport.SaveLedger(thinAssessPath, thinAssess);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", thinAssessPath).Report, "BEHAVIORAL_EVIDENCE_MISSING");

        // 3c. Substantive rationale in authoritativeEvidence -> passes
        var intAuthPath = ledgerDir.Combine("stf-intentional-auth.json");
        var intAuth = BehavioralTestSupport.CloneLedger(noAssessPath);
        intAuth["examples"]![0]!["authoritativeEvidence"] = "src/Demo.AspNetCore.Mvc/Filters/Diagnostics/ServerTimingFilter.cs; assessed FilterCollectionExtensions.AddServerTiming and ServiceCollectionExtensions.AddServerTiming and intentionally retained lower-level Add<ServerTimingFilter>() and AddScoped<IServerTiming, ServerTiming>() to demonstrate container-independent manual composition without companion packages.";
        BehavioralTestSupport.SaveLedger(intAuthPath, intAuth);
        var intAuthRes = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", intAuthPath);
        DocfxReportAssert.NoError(intAuthRes.Report, "BEHAVIORAL_EVIDENCE_MISSING");
        Assert.Equal(0, intAuthRes.ExitCode);
        Assert.False(DocfxReportAssert.Summary(intAuthRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(1, DocfxReportAssert.Summary(intAuthRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());

        // 3d. Substantive rationale in resolved/inapplicable findings[] -> passes
        var intFindingPath = ledgerDir.Combine("stf-intentional-finding.json");
        var intFinding = BehavioralTestSupport.CloneLedger(noAssessPath);
        intFinding["examples"]![0]!["findings"] = new JsonArray(
            new JsonObject { ["id"] = "consumer-api-direct", ["status"] = "inapplicable", ["summary"] = "Reviewed FilterCollectionExtensions.AddServerTiming; kept lower-level Filters.Add<ServerTimingFilter>() intentionally to show direct registration without extension packages." },
            new JsonObject { ["id"] = "consumer-api-related", ["status"] = "inapplicable", ["summary"] = "Reviewed ServiceCollectionExtensions.AddServerTiming; kept explicit AddScoped<IServerTiming, ServerTiming>() intentionally to show low-level DI wiring." });
        BehavioralTestSupport.SaveLedger(intFindingPath, intFinding);
        var intFindingRes = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", intFindingPath);
        Assert.Equal(0, intFindingRes.ExitCode);
        Assert.Equal(1, DocfxReportAssert.Summary(intFindingRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());

        // 3d2. Open finding fails; consumerApiAssessment with source filenames passes; partial invocation fails
        var openFindingPath = ledgerDir.Combine("stf-open-finding.json");
        var openFinding = BehavioralTestSupport.CloneLedger(noAssessPath);
        openFinding["examples"]![0]!["findings"] = new JsonArray(
            new JsonObject { ["id"] = "open-consumer-api", ["status"] = "open", ["summary"] = "Still evaluating FilterCollectionExtensions.AddServerTiming and ServiceCollectionExtensions.AddServerTiming for adoption." });
        BehavioralTestSupport.SaveLedger(openFindingPath, openFinding);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", openFindingPath).Report, "BEHAVIORAL_EVIDENCE_MISSING");

        var fieldAssessPath = ledgerDir.Combine("stf-field-assess.json");
        var fieldAssess = BehavioralTestSupport.CloneLedger(noAssessPath);
        fieldAssess["examples"]![0]!["consumerApiAssessment"] = "Inspected FilterCollectionExtensions.cs and ServiceCollectionExtensions.cs and intentionally retained lower-level manual registration to demonstrate host-free setup.";
        BehavioralTestSupport.SaveLedger(fieldAssessPath, fieldAssess);
        var fieldAssessRes = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", fieldAssessPath);
        Assert.Equal(0, fieldAssessRes.ExitCode);
        Assert.Equal(1, DocfxReportAssert.Summary(fieldAssessRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());

        await File.WriteAllTextAsync(stfPage, outsideCompanionMd, new UTF8Encoding(false), ct);
        var partialLedgerPath = ledgerDir.Combine("stf-partial-ledger.json");
        _ = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--init-behavioral-ledger", partialLedgerPath);
        var partialDoc = BehavioralTestSupport.CloneLedger(partialLedgerPath);
        var px = partialDoc["examples"]![0]!.AsObject();
        px["documentedOperation"] = "ServerTimingFilter MVC registration via companion extension";
        px["consumerScenario"] = "Registers ServerTimingFilter in MvcOptions via AddCompanionTiming.";
        px["authoritativeEvidence"] = "src/Demo.CompanionOutsideDocfx/CompanionMvcExtensions.cs:9";
        px["expectedObservation"] = "Prints Filters=1 confirming filter registration.";
        px["actualObservation"] = "Observed stdout line Filters=1 matching expected count.";
        px["observationEvidencePath"] = evidenceLog;
        px["executionCommand"] = "dotnet run --file Program.cs";
        px["disposition"] = "verified-behavior";
        BehavioralTestSupport.SaveLedger(partialLedgerPath, partialDoc);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", partialLedgerPath).Report, "BEHAVIORAL_EVIDENCE_MISSING");

        // 3e. Idiomatic example invoking both direct & related passes cleanly + re-init preserves disposition
        await File.WriteAllTextAsync(stfPage, idiomaticStfMd, new UTF8Encoding(false), ct);
        var idiomaticLedgerPath = ledgerDir.Combine("stf-idiomatic-ledger.json");
        _ = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--init-behavioral-ledger", idiomaticLedgerPath);
        var idiomaticDoc = BehavioralTestSupport.CloneLedger(idiomaticLedgerPath);
        var ix = idiomaticDoc["examples"]![0]!.AsObject();
        ix["documentedOperation"] = "ServerTimingFilter global MVC registration via AddServerTiming";
        ix["consumerScenario"] = "Registers ServerTiming services and MVC filter using established AddServerTiming extensions.";
        ix["authoritativeEvidence"] = "src/Demo.Extensions.AspNetCore.Mvc/Filters/FilterCollectionExtensions.cs:10 and src/Demo.Extensions.AspNetCore/Diagnostics/ServiceCollectionExtensions.cs:12";
        ix["expectedObservation"] = "Prints Filters=1 confirming ServerTimingFilter registration.";
        ix["actualObservation"] = "Observed stdout line Filters=1 matching the expected filter count.";
        ix["observationEvidencePath"] = evidenceLog;
        ix["executionCommand"] = "dotnet run --file Program.cs";
        ix["disposition"] = "verified-behavior";
        ix["findings"] = new JsonArray(new JsonObject { ["id"] = "adopted-extensions", ["status"] = "repaired", ["summary"] = "Replaced manual Add<ServerTimingFilter>() with established AddServerTiming extensions." });
        BehavioralTestSupport.SaveLedger(idiomaticLedgerPath, idiomaticDoc);

        _ = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--init-behavioral-ledger", idiomaticLedgerPath);
        var preservedDoc = BehavioralTestSupport.CloneLedger(idiomaticLedgerPath);
        Assert.Equal("verified-behavior", preservedDoc["examples"]![0]!["disposition"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(preservedDoc["examples"]![0]!["consumerApiCandidatesSha256"]?.GetValue<string>()));

        string[] finalArgs = ["--operation", "repair", "--uid", stfUid, "--behavioral-ledger", idiomaticLedgerPath, "--build-api-model", "--validate-samples", "--verify-docfx-build"];
        var idiomaticFinal = DocfxInProcess.Run(repo, finalArgs);
        Assert.Equal(0, idiomaticFinal.ExitCode);
        Assert.Empty(DocfxReportAssert.Errors(idiomaticFinal.Report));
        Assert.False(DocfxReportAssert.Summary(idiomaticFinal.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(1, DocfxReportAssert.Summary(idiomaticFinal.Report)["samplesCompiled"]!.GetValue<int>());
        Assert.Equal("scoped-passed", DocfxReportAssert.Summary(idiomaticFinal.Report)["completionState"]!.GetValue<string>());

        // 3f. Stale consumerApiCandidatesSha256 invalidates review and re-init resets disposition while preserving findings
        var extraExtFile = repository.Combine("src", "Demo.Extensions.AspNetCore.Mvc", "Filters", "ExtraFilterExtensions.cs");
        try
        {
            await File.WriteAllTextAsync(extraExtFile, """
                using Demo.AspNetCore.Mvc.Filters.Diagnostics;
                using Microsoft.AspNetCore.Mvc.Filters;
                namespace Demo.Extensions.AspNetCore.Mvc.Filters;
                /// <summary>Additional extension.</summary>
                public static class ExtraFilterExtensions
                {
                    /// <summary>Adds ServerTimingFilter with custom entry point.</summary>
                    public static IFilterMetadata AddServerTimingCustom(this FilterCollection filters) => filters.Add<ServerTimingFilter>();
                }
                """, new UTF8Encoding(false), ct);

            DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--behavioral-ledger", idiomaticLedgerPath).Report, "BEHAVIORAL_EVIDENCE_STALE");
            var reinitLedger = ledgerDir.Combine("stf-reinit-stale.json");
            File.Copy(idiomaticLedgerPath, reinitLedger, overwrite: true);
            _ = DocfxInProcess.Run(repo, "--operation", "repair", "--uid", stfUid, "--init-behavioral-ledger", reinitLedger);
            var reinitDoc = BehavioralTestSupport.CloneLedger(reinitLedger);
            Assert.Equal("unreviewed", reinitDoc["examples"]![0]!["disposition"]!.GetValue<string>());
            Assert.Single(reinitDoc["examples"]![0]!["findings"]!.AsArray());
        }
        finally
        {
            if (File.Exists(extraExtFile))
            {
                File.Delete(extraExtFile);
            }
        }
    }
}

/// <summary>
/// Part 4: Conditional <c>IsPackable</c>, MinVer version inference, <c>PackAsTool</c>, explicit packable Exe,
/// conditional <c>FrameworkReference</c>, condition-aware XML fallback, <c>--framework</c> inventory evaluation,
/// and no-build fast-path TFM isolation.
/// </summary>
public sealed class ConditionalIsPackableEvaluationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void ConditionalIsPackableAndMsBuildEvaluation_ShouldClassifyAllProjectVariantsAccurately()
    {
        using var dir = new TempDirectory();
        dir.Write("Directory.Build.props", """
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
            """);
        dir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="MinVer" Version="6.0.0" />
                <PackageVersion Include="Shared.Utility" Version="3.2.1" />
              </ItemGroup>
            </Project>
            """);

        dir.Write("src/Pkg.Library/Pkg.Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup Condition="'$(Configuration)' == 'NeverMatches'">
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="MinVer" PrivateAssets="all" />
                <PackageReference Include="Shared.Utility" />
              </ItemGroup>
            </Project>
            """);
        dir.Write("src/Pkg.Library/Clock.cs", "namespace Pkg.Library;\npublic sealed class Clock { public string Now => \"ok\"; }");

        dir.Write("src/Pkg.ExplicitOneZero/Pkg.ExplicitOneZero.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>1.0.0</Version></PropertyGroup></Project>");
        dir.Write("src/Pkg.ExplicitOneZero/OneZero.cs", "namespace Pkg.ExplicitOneZero; public sealed class OneZero {}");

        dir.Write("src/Pkg.Versioned/Pkg.Versioned.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><PackageId>Pkg.CustomId</PackageId><Version>2.4.0</Version></PropertyGroup></Project>");
        dir.Write("src/Pkg.Versioned/CustomType.cs", "namespace Pkg.Versioned; public sealed class CustomType {}");

        dir.Write("src/Pkg.Unpublished/Pkg.Unpublished.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup></Project>");
        dir.Write("src/Pkg.Unpublished/InternalHelper.cs", "namespace Pkg.Unpublished; public sealed class InternalHelper {}");

        dir.Write("src/Pkg.CliApp/Pkg.CliApp.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>");
        dir.Write("src/Pkg.CliApp/CliEntry.cs", "namespace Pkg.CliApp; public sealed class CliEntry {}");

        dir.Write("src/Pkg.DotnetTool/Pkg.DotnetTool.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><PackAsTool>true</PackAsTool><Version>1.5.0</Version></PropertyGroup></Project>");
        dir.Write("src/Pkg.DotnetTool/ToolEntry.cs", "namespace Pkg.DotnetTool; public sealed class ToolEntry {}");

        dir.Write("src/Pkg.WebLib/Pkg.WebLib.csproj", """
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
            """);
        dir.Write("src/Pkg.WebLib/WebService.cs", "namespace Pkg.WebLib; public sealed class WebService {}");

        dir.Write("src/Pkg.ExplicitPackableExe/Pkg.ExplicitPackableExe.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><IsPackable>true</IsPackable><Version>2.0.0</Version></PropertyGroup></Project>");
        dir.Write("src/Pkg.ExplicitPackableExe/PackableExeEntry.cs", "namespace Pkg.ExplicitPackableExe; public sealed class PackableExeEntry {}");

        dir.Write("src/Pkg.FallbackXml/Pkg.FallbackXml.csproj", """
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
            """);
        dir.Write("src/Pkg.FallbackXml/FallbackService.cs", "namespace Pkg.FallbackXml; public sealed class FallbackService {}");

        dir.Write("docs/Clock.md", """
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
            """);
        dir.Write("docs/InternalHelper.md", """
            ---
            uid: Pkg.Unpublished.InternalHelper
            ---
            Unpublished sample.

            ```csharp
            using System;
            using Pkg.Unpublished;

            Console.WriteLine(new InternalHelper());
            ```
            """);
        dir.Write("docfx.json", """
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
            """);

        var invRes = DocfxInProcess.RunInventory(dir.Path);
        Assert.Equal(0, invRes.ExitCode);
        var projByPkg = invRes.Report["projects"]!.AsArray()
            .ToDictionary(p => p!["packageId"]!.GetValue<string>(), p => p!.AsObject(), StringComparer.Ordinal);

        var libP = projByPkg["Pkg.Library"];
        Assert.True(libP["isPackable"]!.GetValue<bool>());
        Assert.Null(libP["version"]);
        Assert.Equal(["net10.0", "netstandard2.0"], libP["targetFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        Assert.True(projByPkg["Pkg.ExplicitOneZero"]["isPackable"]!.GetValue<bool>());
        Assert.Equal("1.0.0", projByPkg["Pkg.ExplicitOneZero"]["version"]!.GetValue<string>());

        var verP = projByPkg["Pkg.CustomId"];
        Assert.True(verP["isPackable"]!.GetValue<bool>());
        Assert.Equal("2.4.0", verP["version"]!.GetValue<string>());
        Assert.Equal("Pkg.Versioned", verP["assemblyName"]!.GetValue<string>());

        Assert.False(projByPkg["Pkg.Unpublished"]["isPackable"]!.GetValue<bool>());
        Assert.False(projByPkg["Pkg.CliApp"]["isPackable"]!.GetValue<bool>());

        Assert.True(projByPkg["Pkg.DotnetTool"]["isPackable"]!.GetValue<bool>());
        Assert.Equal("1.5.0", projByPkg["Pkg.DotnetTool"]["version"]!.GetValue<string>());

        Assert.True(projByPkg["Pkg.WebLib"]["isPackable"]!.GetValue<bool>());
        Assert.Equal("Microsoft.NET.Sdk.Web", projByPkg["Pkg.WebLib"]["sdk"]!.GetValue<string>());
        Assert.Equal("3.0.0", projByPkg["Pkg.WebLib"]["version"]!.GetValue<string>());

        Assert.True(projByPkg["Pkg.ExplicitPackableExe"]["isPackable"]!.GetValue<bool>());
        Assert.Equal("2.0.0", projByPkg["Pkg.ExplicitPackableExe"]["version"]!.GetValue<string>());

        Assert.True(projByPkg["Pkg.FallbackXml"]["isPackable"]!.GetValue<bool>());
        Assert.Equal("4.2.0", projByPkg["Pkg.FallbackXml"]["version"]!.GetValue<string>());

        var fwInvRes = DocfxInProcess.RunInventory(dir.Path, "--framework", "net10.0");
        Assert.Equal(0, fwInvRes.ExitCode);
        var fwWebP = fwInvRes.Report["projects"]!.AsArray().Single(p => p!["packageId"]!.GetValue<string>() == "Pkg.WebLib")!.AsObject();
        Assert.Equal("Microsoft.NET.Sdk.Web", fwWebP["sdk"]!.GetValue<string>());

        var clockEx = invRes.Report["examples"]!.AsArray().Single(e => e!["uid"]!.GetValue<string>() == "Pkg.Library.Clock")!.AsObject();
        Assert.Empty(clockEx["dependencies"]!["missingPackages"]!.AsArray());
        var clockDeps = clockEx["dependencies"]!["dependsOn"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("Pkg.Library", clockDeps);
        Assert.Contains("Shared.Utility@3.2.1", clockDeps);

        var unpubEx = invRes.Report["examples"]!.AsArray().Single(e => e!["uid"]!.GetValue<string>() == "Pkg.Unpublished.InternalHelper")!.AsObject();
        Assert.False(unpubEx["dependencies"]!["preflightPassed"]!.GetValue<bool>());
        Assert.Contains(unpubEx["dependencies"]!["missingPackages"]!.AsArray(), m => m!["reason"]!.GetValue<string>() == "unpublished-project");

        dir.Write("AGENTS.md", "<!-- dotnet-docfx-digest:start -->\nManaged\n<!-- dotnet-docfx-digest:end -->\n");
        var fastMeta = DocfxInProcess.Run(dir.Path, "--uid", "Pkg.Library.Clock").Report;
        Assert.Equal(0, DocfxReportAssert.Summary(fastMeta)["processes"]!["dotnet"]!.GetValue<int>());
        Assert.Equal(0, DocfxReportAssert.Summary(fastMeta)["processes"]!["msbuild"]!.GetValue<int>());
        Assert.DoesNotContain("net48", DocfxReportAssert.Summary(fastMeta)["discoveredFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()));
    }
}
