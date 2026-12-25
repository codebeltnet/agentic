# SDK launcher

Replace the leading `dnx` of each CLI command this skill documents with the SDK launcher, which finds the newest SDK inside that same call: Bash `dotnet exec "$(dotnet --list-sdks | sed -nE '$s/^([^ ]+) \[(.*)\][[:space:]]*$/\2\/\1/p')/dotnet.dll" dnx` or PowerShell `dotnet exec "$(@(dotnet --list-sdks)[-1] -replace '^(\S+) \[(.+)\]$','$2/$1')/dotnet.dll" dnx`. Keep native `dnx` only where it already succeeded in this shell, outside Windows. Keep the working directory and arguments, and never retry a failed call unchanged.

## What this runs

`dnx` runs the NuGet package `Codebelt.Agentic.Cli` with the user's own permissions and may first download its newest stable version. `--yes` accepts only that download, because nobody can answer a prompt there. It approves nothing else: writes, commits, pushes and publishing still need the authorization this skill asks for.

The NuGet configuration, source mapping and tool manifest that apply to the working directory decide where the package comes from. In a repository that the user works in, those are the user's own choices: keep the working directory and follow them. Never add a source or loosen a restriction to get the CLI running.

A repository that is only there to be read, reviewed or assessed must not choose the program that inspects it. Its `nuget.config`, `global.json`, tool manifest or shipped package folder can supply a different CLI, which later runs elsewhere may then reuse from the shared cache. For such a repository, never start the CLI inside it, not even once. In the same shell call, change to the user's home directory, then run the launcher and name the repository after the separator: `dnx Codebelt.Agentic.Cli --yes -- --directory <absolute-repository-path> <command>`. The command then works as if started in the repository. Do the same for a refresh and for `--version`. `--source` and `--configfile` do not replace this.

## When the CLI is older than this skill

The CLI is updated separately from this skill. It is too old only when all of this holds:

- It exited with an error, and its own first message rejects the command line: `Unknown command`, `Unknown option`, `Unknown argument` or `Unexpected positional argument` with a word you passed, or nothing but a usage or `capabilities:` list without that word.
- You passed that word exactly as this skill documents it.
- Nothing shows that work began: no `[START]` line, no result besides the error, no timeout or cancellation, and no error from a program the CLI runs. `git`, `gh` and `dotnet` also report unknown options, but not ones you passed.

Then recover before you follow any instruction to report a blocker, skip the step or check by hand because the CLI cannot run:

1. Tell the user in one short progress message that the installed CLI lacks this command and that you are getting the newest stable version from the configured NuGet sources. Do not wait for a reply. Then run the same command once more with `--no-http-cache` before `--yes`. The CLI rejected it before doing any work, so nothing happens twice. This downloads the newest stable version from the configured NuGet sources, and later calls use that version without the option.
2. If the CLI now accepts the command, continue. Whatever it returns, including a failure, is its ordinary result. Never run it again to recover. The notice is progress, so keep it out of a result with a fixed form, such as a bare subject line or JSON; without a separate progress channel, the visible command is the notice. Say that the version changed only if you compared `--version` before and after.
3. If the CLI rejects it the same way or the download fails, stop using that command. Run `dnx Codebelt.Agentic.Cli --yes -- --version`, then report the operation that failed, the version, the capability it lacks, what you tried, the cause below, the exact command that fixes it, and that the user can then repeat the request.

| Evidence | Cause and fix |
| --- | --- |
| `.config/dotnet-tools.json` or `dotnet-tools.json` here or in a parent directory lists `codebelt.agentic.cli` | The repository pins that version on purpose. Do not bypass or edit the pin. The user moves it with `dotnet tool update Codebelt.Agentic.Cli`. |
| The download failed | Quote the error without credentials or source addresses. The user restores access or signs in to the source, then runs `dnx Codebelt.Agentic.Cli --no-http-cache --yes -- --version`. |
| The download worked and the version still lacks it | The configured sources have no version that is new enough. Do not guess which version has it. |
| `dotnet` is missing, or `dotnet --list-sdks` shows nothing from 10 on | The user installs the .NET 10 SDK or newer. |

Any other failure is not a version problem: rejected input, a failed check, missing authorization, a partial result, a timeout, an error from another program, or an outcome you cannot classify. Never repeat the command to recover from one, because it may already have changed something; handle it as this skill says. Never install or update a tool, edit a manifest or NuGet configuration, or clear a cache on your own.
