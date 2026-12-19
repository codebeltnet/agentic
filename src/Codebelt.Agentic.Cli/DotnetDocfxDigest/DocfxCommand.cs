using System.Globalization;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxCommand
{
    public static int Run(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        return args.Contains(DocfxRunActionGenerator.ModeFlag)
            ? DocfxRunActionGenerator.Run(args)
            : DocfxValidator.Run(args);
    }
}
