using System.Runtime.InteropServices;

namespace Codebelt.Agentic.Cli.Installation;

/// <summary><c>agentic version</c>: the running version for people. <c>agentic --version</c> prints the bare value for scripts.</summary>
internal static class VersionCommand
{
    private const string Usage = """
        version
        Prints the running version, where it runs from and the .NET runtime. Uses no network.
        Scripts read the bare version from: agentic --version
        Exit codes: 0 done, 2 usage error.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is not [])
        {
            var help = args is ["--help"];
            await Console.Error.WriteLineAsync(help ? Usage : $"Unexpected argument '{args[0]}'.\n{Usage}");
            return help ? 0 : 2;
        }

        var installation = ToolInstallation.Current;
        await Console.Out.WriteLineAsync($"""
            Codebelt Agentic CLI {installation.Version}
            Runs from: {installation.Description}
            Runtime:   {RuntimeInformation.FrameworkDescription} on {RuntimeInformation.RuntimeIdentifier}

            Check for updates: {installation.Invocation} update --check
            """);
        return 0;
    }
}
