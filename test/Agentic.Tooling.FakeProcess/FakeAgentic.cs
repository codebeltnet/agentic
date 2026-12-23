/// <summary>
/// Stands in for the published Codebelt.Agentic.Cli 0.16.0, whose <c>validate-commit</c> has no <c>summary</c>. Messages and
/// exit codes are those of the real package. <see cref="Marker"/> holds the version it reports.
/// </summary>
internal static class FakeAgentic
{
    public static string Marker { get; } = Path.Combine(AppContext.BaseDirectory, "fake-agentic-version.txt");

    public static int Run(string[] args)
    {
        switch (args)
        {
            case ["--version"]:
                Console.Out.WriteLine(File.ReadAllText(Marker));
                return 0;
            case ["validate-commit", "subject", ..]:
                Console.Out.WriteLine("{ \"Valid\": true }");
                return 0;
            case ["validate-commit", var command, ..]:
                Console.Error.WriteLine($"Unknown command '{command}'.\nvalidate-commit subject --subject <subject> [--prefix-mode Forbidden|Required]\nvalidate-commit trailers --message <message> [--allow-verified-co-authors]");
                return 1;
            default:
                Console.Error.WriteLine("usage: agentic <capability> [arguments]\n       agentic --version\ncapabilities: validate-commit");
                return 2;
        }
    }
}
