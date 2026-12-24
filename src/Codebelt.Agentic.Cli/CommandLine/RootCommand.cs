using System.Globalization;
using System.Security;
using System.Text;
using Codebelt.Agentic.Cli.Installation;

namespace Codebelt.Agentic.Cli.CommandLine;

/// <summary>
/// The root command line, <c>agentic &lt;command&gt; [options]</c>: dispatch, help and root usage errors. Requested root
/// help is the result and goes to stdout; usage errors go to stderr with exit code 2.
/// </summary>
internal static class RootCommand
{
    private const string Documentation = "https://github.com/codebeltnet/agentic";
    private const string Dnx = ToolInstallation.DnxInvocation;

    /// <summary>
    /// Runs the command in another directory. <c>dnx</c> reads its feeds, package folder and tool manifest from the directory it
    /// starts in, so a repository that is only inspected is named here instead of deciding which package runs.
    /// </summary>
    public const string DirectoryOption = "--directory";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is [DirectoryOption, ..])
        {
            if (args is not [_, var directory, ..] || !TryEnter(directory))
            {
                await Console.Error.WriteLineAsync($"{DirectoryOption} needs an accessible, existing directory before the command: agentic {DirectoryOption} <path> <command>");
                return 2;
            }

            args = args[2..];
        }

        switch (args)
        {
            case [] or ["help" or "--help" or "-h"] or ["help", "help" or "--help" or "-h"]:
                await Console.Out.WriteLineAsync(Help(ToolInstallation.Current.Version, ToolInstallation.Current.Invocation));
                return 0;
            case ["--version"]:
                await Console.Out.WriteLineAsync(ToolInstallation.Current.Version);
                return 0;
            case ["help", var name] when CommandCatalog.Find(name) is { } described:
                return await DescribeAsync(described);
            case ["help", var name, ..]:
                return await UnknownAsync(name);
        }

        if (CommandCatalog.Find(args[0]) is not { } command)
        {
            return await UnknownAsync(args[0]);
        }

        // "<command> --help" and "<command> <subcommand> --help" describe the whole command and run nothing.
        if (args is [_, "--help" or "-h"] || (args is [_, var subcommand, "--help" or "-h"] && !subcommand.StartsWith('-')))
        {
            return await DescribeAsync(command);
        }

        try
        {
            return await command.Run(args[1..]);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"agentic {command.Name} stopped unexpectedly: {exception.Message} ({exception.GetType().Name})\nPlease report it at {Documentation}/issues with the command and version {ToolInstallation.Current.Version}.");
            return 1;
        }
    }

    /// <summary>
    /// Enters the directory. Asking first whether it exists would not do: it can disappear in between, or refuse this account.
    /// </summary>
    private static bool TryEnter(string directory)
    {
        try
        {
            Directory.SetCurrentDirectory(directory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Purpose, the command's own usage text on the stream it has always used, then examples.</summary>
    private static async Task<int> DescribeAsync(CliCommand command)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        await Console.Error.WriteLineAsync($"agentic {command.Name}: {command.Summary}\n");
        var exitCode = await command.Run(["--help"]);
        await Console.Error.WriteLineAsync($"\nExamples:\n{string.Join('\n', command.Examples.Select(example => $"  {ToolInstallation.Current.Invocation} {example}"))}");
        return exitCode;
    }

    private static async Task<int> UnknownAsync(string name)
    {
        var installation = ToolInstallation.Current;
        string explanation;
        if (name is "--yes" or "-y" or "--no-http-cache" or "--source" or "--prerelease")
        {
            explanation = $"'{name}' is an option of dnx, not of agentic. Put it before the '--' separator: dnx {ToolInstallation.PackageId} {name} -- <command>";
        }
        else if (CommandCatalog.Closest(name) is { } closest)
        {
            explanation = $"Did you mean '{closest.Name}'?";
        }
        else
        {
            explanation = $"This is version {installation.Version}. If a skill or guide names this {(name.StartsWith('-') ? "option" : "command")}, it may need a newer version: {installation.Invocation} update --check";
        }

        // The capabilities line is read by agents and older skills to see what this version can do.
        await Console.Error.WriteLineAsync($"""
            Unknown {(name.StartsWith('-') ? "option" : "command")} '{name}'.
            {explanation}
            For the list of commands, run: {installation.Invocation} --help
            capabilities: {string.Join(", ", CommandCatalog.All.Where(command => command.IsCapability).Select(command => command.Name).Order(StringComparer.Ordinal))}
            """);
        return 2;
    }

    internal static string Help(string version, string invocation)
    {
        var width = CommandCatalog.All.Max(command => command.Name.Length) + 2;
        var help = new StringBuilder();
        help.Append(CultureInfo.InvariantCulture, $"""
            Codebelt Agentic CLI {version}
            Developer tooling for agent-assisted software engineering.

            Usage:
              agentic <command> [options]
              agentic help <command>

            """);
        foreach (var group in CommandCatalog.All.GroupBy(command => command.Group))
        {
            help.Append(CultureInfo.InvariantCulture, $"\n{group.Key}:\n");
            foreach (var command in group) help.Append(CultureInfo.InvariantCulture, $"  {command.Name.PadRight(width)}{command.Summary}\n");
        }

        help.Append(CultureInfo.InvariantCulture, $"""

            Options:
              -h, --help          Show help, also after a command
              --version           Print only the running version
              --directory <path>  Before a command: run it in that directory

            Run it without installing anything (.NET 10 SDK or newer):
              {Dnx} --help
              {Dnx} validate-commit --help

              Options before '--' belong to dnx, options after it to agentic. '--yes' lets
              dnx download the package without asking, which scripts and agents need.

            Choose a version:
              Newest stable:  dnx {ToolInstallation.PackageId} --no-http-cache --yes -- version
              Exactly one:    dnx {ToolInstallation.PackageId}@<version> --yes -- version

              Otherwise dnx may keep running a version it already downloaded. A version pinned
              in .config/dotnet-tools.json wins unless you name one. 'latest' is not a version.

            Install it as a global tool instead (separate from what dnx runs):
              dotnet tool install --global {ToolInstallation.PackageId}

            Check for updates: {invocation} update --check
            Diagnose problems: {invocation} doctor
            Documentation:     {Documentation}
            """);
        return help.ToString().ReplaceLineEndings();
    }
}
