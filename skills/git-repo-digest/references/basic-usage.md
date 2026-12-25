# Basic usage

Rules for the `## Basic usage` section of package pages. The generated package prompt may allow more examples or test methods than stated here.

## Every example

**Shape.** The validator runs each C# block as one test in a temporary project:

- It has explicit `using` statements, including `using Codebelt.Extensions.Xunit;` and `using Xunit;`, never `using Xunit.Abstractions;`, and a file-scoped consumer namespace such as `namespace MyProject.Tests;`.
- A public test class inherits from `Test`, or from a Codebelt test base class that the evidence shows derives from `Test`. Its constructor accepts `ITestOutputHelper output` and passes it to the base constructor.
- It has exactly one `[Fact]` or `[Theory]` method, named with three PascalCase parts as `MethodName_Scenario_ExpectedBehavior`, for example `ResolveOptions_MissingName_ThrowsOptionsException`. There are no top-level statements.
- That method contains at least one assertion or observable result, and describes the scenario or result with `TestOutput.Write`, `TestOutput.WriteLine` or `TestOutput.WriteLines`.
- It is compact but complete enough to copy, paste and understand: no hidden files, helpers, services or setup, and no placeholder comments, ellipses, TODOs or magic helper calls.

**Grounding.** Every namespace, type, constructor, method, extension method, override, generic constraint and property must exist in current source evidence, or on the framework type that the snippet's static type shows. Before you finish, go through each code block: for every `foo.Bar`, identify what `foo` is, its static type and where `Bar` is declared. If you cannot find the declaration, revise the example. This holds for fixtures, base classes, builder, options, context, client, service and factory results too, and for code taken from external usage. Never build an example from a plausible framework pattern.

**Scenario.**

- Prefer representative external usage when it exists, is valid against current source and is clearer than owned tests.
- For collector, logger, store, sink, recorder, fixture, factory, host and provider APIs, observe indirectly where feasible: a producer, handler, service or lifecycle hook creates the artifact and the test asserts it afterward. Do not write to a package-owned helper and read the same helper back when the evidence supports a richer scenario.
- A foundational package may combine central validation, configuration, decorator, option or lifecycle patterns when that shows its value better.

**Avoid.**

- Fake services, middleware, controllers, repositories, options, validators, domain types or helper methods that neither the snippet defines nor the evidence contains.
- Toy names and literal-only assertions such as `Greeting`, `MessageService`, `Hello World`, `OK`, `Foo`, `Bar`, `Sample` or `Dummy`, unless the evidence proves that the term is real and central.
- Lifecycle or cleanup overrides that do not clean up a real resource of the example, or only call the base implementation.
- External files, network resources, databases, environment variables and machine-specific resources.
- In ASP.NET Core, `UseMiddleware<T>` when `T` is neither in the evidence nor in the snippet; prefer inline `app.Run(...)` or `app.Use(...)`.
- In hosting examples, manual fixture or service-provider wiring that outweighs the package API, unless the evidence proves that this wiring is the intended basic usage.

## Normal packages

- Write exactly one C# block. The two sentences that explain it describe only what the example demonstrates.
- Show a realistic consumer task in which the package changes how the code is written, not a smoke test that calls one method with a literal value, when source or tests support more.
- When the package supports DI, pipelines, handlers, factories, lifecycle hooks, loggers, collectors, stores, recorders, fixtures, providers or test hosts, show a system under test that works through its API.

## Convenience, aggregate, metadata-only and no-assembly packages

- Write one C# block per referenced code package, each under a third-level heading that names the package, for example `### Codebelt.Extensions.Xunit`.
- Validate each example against the source evidence of the referenced package; the aggregate's own evidence is empty or metadata only.
- Keep these examples shorter and oriented to one use case. They complement the individual package pages and never repeat their examples verbatim.
- Do not present a referenced API as implemented by the convenience package. End the section with a paragraph which explains that this package provides the single package reference and that the APIs come from the referenced packages.

## Check the section

A page has exactly one top-level `## Basic usage` heading and at least one complete fenced C# block in that section. A heading inside a code fence is not a section boundary. Search the section with:

```console
rg -n "Greeting|MessageService|Hello World|Hello, World|Hello from DI|\\bOK\\b|GenerateReport|CreateService|BuildHost|FormatInvoice|CreateClient|SampleMiddleware|MyService|IMyService|MyRepository|FakeRepository|MyController|SampleController|\\bFoo\\b|\\bBar\\b|\\bDummy\\b" <workspace>/result
rg -n "base\\.OnDispose|dispose managed resources here|test-data\\.bin|File\\.Open|Environment\\.GetEnvironmentVariable|localhost|127\\.0\\.0\\.1" <workspace>/result
rg -n "UseMiddleware<|file class|file record|file struct" <workspace>/result
```
