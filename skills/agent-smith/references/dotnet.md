# .NET

Load **only when .NET or C# is relevant.** Never impose this guidance on non-.NET work.

Follow the repository's own conventions first (target frameworks, analyzers, nullable settings, test framework, naming). This reference supplements those; it does not override them.

When the user explicitly requests EditorConfig, code-style, informational IDE, named diagnostic, or formatter-supported analyzer conformance work, also load `dotnet-editorconfig-conformance.md`. A clean `dotnet build` does not prove that enabled informational diagnostics conform to repository policy.

## API and language

- Follow established .NET API design conventions (naming, `Try`-patterns, `Async` suffixes, argument validation, `IDisposable`/`IAsyncDisposable` where ownership transfers).
- Enable and honour **nullable reference types**; do not annotate to silence warnings without meaning it.
- Prefer **immutable state** where practical; use records/`readonly` where they express intent.
- Use **parameter objects** when a method accumulates too many parameters or boolean flags.
- Use **extension methods** to enrich a type's usage, not to hide missing design.
- Apply **dependency injection at composition boundaries**, not as a reflex around every collaborator.

## Async, cancellation, disposal

- **Async correctness:** do not block on async (`.Result`, `.Wait()`); flow `async`/`await` end to end.
- **Cancellation:** accept and honour `CancellationToken` on I/O and long-running operations.
- **Disposal:** dispose what you own; use `using`/`await using`; do not dispose what you do not own.
- DO NOT add fake asynchronous implementations (e.g. `Task.FromResult` wrappers over synchronous work) without justification.

## Correctness and behaviour

- Preserve **public API compatibility**; evaluate source, binary, and behavioural impact (see `api-design-and-compatibility.md`).
- Respect **exception semantics**: throw the right type, preserve stack traces (`throw;`), and do not use exceptions for control flow.
- DO NOT catch exceptions without recovery, translation, a policy, or added meaningful context.
- **Design captured expressions as messages.** A guard that uses `CallerArgumentExpression` puts the source text of its argument into the exception, so that text should state the constraint the caller must meet. AVOID extracting a simple condition into a helper solely to remove duplication when the helper's name replaces the useful part:

  ```csharp
  // Diagnostic: "!IsValid(PartitionLifetime)" - which values are valid?
  Validator.ThrowIfInvalidState(!IsValid(PartitionLifetime));

  // Diagnostic: "PartitionLifetime is not (PartitionerLifetime.Transient or PartitionerLifetime.Scoped)"
  Validator.ThrowIfInvalidState(PartitionLifetime is not (PartitionerLifetime.Transient or PartitionerLifetime.Scoped));
  ```

  Extraction itself is not the problem: a helper that contains the whole guard call keeps the captured text, and one that already reports the constraint needs no inlining. Complex validation, shared business invariants, and predicates with a meaning of their own justify a dedicated method. Where the captured text then says too little, pass an explicit message that names the conditions or permitted values, not only that the check failed.
- Be explicit about **thread safety**: state it, and back it up; avoid shared mutable state without synchronization.

## Standard streams and exit codes

Apply to console applications, CLI tools, console-hosted services and code that starts child processes. Libraries, web applications and GUI applications do not own the process streams: they return values, throw or log, and leave the console to the host.

What a process writes to each stream and the code it exits with are its public contract. Scripts and other programs depend on it as they do on an API.

| Stream | Responsibility | .NET API |
| --- | --- | --- |
| stdin | Input and piped data | `Console.In` |
| stdout | The intended output or result of the command | `Console.Out` |
| stderr | Diagnostics, warnings, errors and operational progress | `Console.Error` |

- **Respect the existing contract first.** Moving a message between streams, changing a format or renumbering an exit code can break callers; treat it as a compatibility change (see `api-design-and-compatibility.md`). Human-readable output that the user asked for, such as a table or help text, is a result and belongs on stdout. DO NOT rewrite every `Console.WriteLine`: ask of each write whether it is the result, and move only what is not. `Console.WriteLine` and `Console.Out.WriteLine` are the same call.
- **Keep stdout composable.** A structured mode such as `--json` writes the complete document and nothing else: no banner, startup warning, progress, log line or ANSI sequence. Keep its order and culture-dependent formatting deterministic. Warnings still go to stderr, not into silence, unless the contract offers a quiet option.
- **Choose exit codes deliberately.** Return `0` for success and a documented nonzero code for failure through `return` from `Main` or `Environment.ExitCode`. Text on stderr does not mean failure, and text on stdout does not mean success, so neither a caller nor a test infers the outcome from a stream. When a command fails, write the reason to stderr. AVOID `Environment.Exit` below the entry point: it skips `finally` blocks and disposal in the running code.
- **Read stdin as a stream that ends.** `Console.In.ReadLineAsync` returns `null` at end of input, which is not an empty line; an endless loop or a `NullReferenceException` on closed input is a defect. Check `Console.IsInputRedirected` before you prompt. Without a terminal, fail with a message that names the missing option instead of waiting. Write prompts to stderr when stdout carries a result.
- **Do not rely on cancellation to interrupt a console read.** A pending read may not observe its `CancellationToken`, so Ctrl+C handling and shutdown must work while it is still blocked. Say so when a command that reads stdin supports cancellation.
- **Treat progress and color as terminal features.** Decide per stream with `Console.IsOutputRedirected` and `Console.IsErrorRedirected`, and use plain, append-only lines when that stream is redirected.
- **Name by meaning in C#.** Write stdin, stdout and stderr in prose and documentation. Use the framework's words in identifiers, such as `standardOutput`, `standardError` and `exitCode`, unless the repository has settled on another form.

### Logging and the Generic Host

The console logger writes every level to stdout by default, and `Host.CreateApplicationBuilder` registers it, so lifetime messages such as "Application started" surround the result of a command. When stdout is a result surface, send the logger to stderr:

```csharp
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
```

- `Trace` covers all levels; `Error` would leave warnings and information on stdout. Keep the levels, filters, categories, scopes and message templates (`logger.LogWarning("Cache {CacheName} is cold", name)`): changing the stream is no reason to replace `ILogger` with `Console.Error`, to interpolate messages or to disable logging.
- A command's result is not a log entry. Write it to `Console.Out`, never through `ILogger`.
- A service whose log collector reads stdout, as is usual in containers, has the log as its output. Leave that configuration alone.
- Up to .NET 10, a `BackgroundService` that throws stops the host while `RunAsync` completes normally and the process exits with `0`. Record the failure and return a nonzero code. From .NET 11, `RunAsync` throws.
- Dispose the host or logger factory before exit, because the console logger writes from a background queue.

### Child processes

- Set `UseShellExecute = false`, pass arguments through `ArgumentList`, and redirect only what you consume. A redirected stdin that is never closed can leave the child waiting for input.
- **Start draining stdout and stderr before you wait, and drain both concurrently.** Reading one to its end before the other, or waiting for exit first, deadlocks once a pipe buffer is full. A small test output hides this.
- Keep the two texts apart. Parse stdout, and decide by the exit code as that tool documents it; some tools use nonzero codes for ordinary answers.
- **Do not read stderr only to drop it.** Log it or return it to the caller also when the child succeeds, because that is where its warnings are. If the logger is not visible to you, add one as a parameter or return the text; a comment that asks somebody to log it is not enough.
- Canceling `WaitForExitAsync` ends the wait, not the process. On cancellation or timeout, call `Kill(entireProcessTree: true)`, wait for the exit, finish or abandon the reads with a bound, dispose the process, and report cancellation or timeout as such, never as a success or an ordinary exit code.
- Set `StandardOutputEncoding` and `StandardErrorEncoding` when the child's encoding is known, because the default follows the console on Windows.

```csharp
using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start '{startInfo.FileName}'.");
var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
try
{
    await Task.WhenAll(standardOutput, standardError, process.WaitForExitAsync(cancellationToken));
}
catch
{
    process.Kill(entireProcessTree: true);
    await process.WaitForExitAsync(CancellationToken.None);
    throw;
}

return new CommandResult(process.ExitCode, await standardOutput, await standardError);
```

Prefer the process runner the repository already has. Where only .NET 11 or later is targeted, `Process.RunAndCaptureTextAsync` covers the simple case.

### Verifying the contract

Every change or proposal that touches streams, exit codes or child processes includes these tests. When you cannot run them, name each one that applies and say that it has not run. Start the built program as a process, because in-process tests with `Console.SetOut` miss host logging, exit codes and pipe behavior. Capture stdout, stderr and the exit code separately and assert:

- structured stdout parses as a whole, also in a run that writes warnings to stderr and exits with `0`;
- a failing run exits with its documented code, explains itself on stderr, where you look for the message itself because host messages come before it, and leaves no partial result on stdout that a consumer would accept;
- piped input, empty input and a closed stdin handle end without a prompt or a hang, and canceling while a read is pending ends the process;
- a child that writes more than a pipe buffer, such as 1 MB, to stdout and to stderr completes, and a canceled run leaves no process behind.

Sources: [console logging options](https://learn.microsoft.com/dotnet/api/microsoft.extensions.logging.console.consoleloggeroptions.logtostandarderrorthreshold), [redirected output and deadlocks](https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.redirectstandardoutput), [`BackgroundService` failures in .NET 11](https://learn.microsoft.com/dotnet/core/compatibility/extensions/11/ihost-runasync-stopasync-throw-backgroundservice-failure), [Command Line Interface Guidelines](https://clig.dev/).

## Performance-adjacent

- Be aware of **allocation behaviour** on hot paths (boxing, closures, LINQ in tight loops, needless string concatenation), but do not micro-optimize without measurement (see `performance.md`).

## Documentation and examples

- Write **XML documentation** for public members: purpose, parameters, returns, exceptions, and defaults - not a restatement of the signature.
- Examples must use **real APIs** and compile where technically feasible. DO NOT invent members to make an example look nicer.

## Testing

- Prefer **xUnit** where the repository has not established another framework.
- Use the **Microsoft Testing Platform** where it aligns with repository policy.
- DO NOT wrap every dependency behind an interface solely to enable mocking; test real collaborations where practical (see `testing.md`).
