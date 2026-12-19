using System.Globalization;
using Agentic.Tooling.Diagnostics;

namespace Agentic.Tooling.CommandLine;

/// <summary>A mistake in how a command was called. Tools report it with their usage text and exit code 2.</summary>
internal sealed class UsageException(string message) : ArgumentException(message);

/// <summary>
/// The command-line grammar of the skill tools, vendored into every tool that accepts it. An argument that starts with a
/// dash names an option, and the name ignores case and the dashes between its words, so <c>--repo-root</c>,
/// <c>-RepoRoot</c> and <c>--reporoot</c> are one option, <c>reporoot</c>; the PowerShell-style spelling keeps the
/// former script interfaces working. A value option takes the next argument as its value, or the text after <c>=</c> in
/// <c>--name=value</c>. Every other argument, including a lone dash, is positional, which a tool accepts only when it
/// says so.
/// </summary>
internal sealed class CommandArguments
{
    /// <summary>The value options every reporting tool accepts: <c>--heartbeat-seconds</c> and <c>--progress-file</c>.</summary>
    public static readonly string[] ObservabilityValues = ["heartbeatseconds", "progressfile"];

    /// <summary>The switches every reporting tool accepts: <c>--quiet</c> and <c>--no-heartbeat</c>.</summary>
    public static readonly string[] ObservabilitySwitches = ["quiet", "noheartbeat"];

    private readonly Dictionary<string, List<string>> values;
    private readonly HashSet<string> switches;

    private CommandArguments(Dictionary<string, List<string>> values, HashSet<string> switches, List<string> positional)
    {
        this.values = values;
        this.switches = switches;
        Positional = positional;
    }

    /// <summary>The arguments that name no option, in order.</summary>
    public IReadOnlyList<string> Positional { get; }

    public bool Quiet => Has("quiet");

    public bool NoHeartbeat => Has("noheartbeat");

    /// <summary><c>--heartbeat-seconds</c>, from 1 to 3600, 10 by default.</summary>
    public TimeSpan HeartbeatInterval => TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));

    /// <summary>
    /// The checked full path of <c>--progress-file</c>, or <see langword="null"/> when none was requested. A path that
    /// overlaps one of <paramref name="guards"/> or someone's file is a usage error; see
    /// <see cref="ProgressFile.CheckTarget"/>.
    /// </summary>
    public string? ProgressTarget(params IEnumerable<ProgressGuardPath> guards)
    {
        if (!values.ContainsKey("progressfile"))
        {
            return null;
        }

        try
        {
            return ProgressFile.CheckTarget(Single("progressfile")!, guards);
        }
        catch (ArgumentException exception) when (exception is not UsageException)
        {
            throw new UsageException(exception.Message);
        }
    }

    /// <summary>
    /// Parses <paramref name="arguments"/>. An unknown option, a value option without a value, an option given twice
    /// that is not <paramref name="repeatable"/>, and a positional argument the tool does not accept are usage errors.
    /// </summary>
    /// <param name="aliases">Other normalized names for an option, such as the former script's <c>timeoutsec</c>.</param>
    public static CommandArguments Parse(
        IReadOnlyList<string> arguments,
        IEnumerable<string> valueOptions,
        IEnumerable<string> switchOptions,
        bool positional = false,
        IEnumerable<string>? repeatable = null,
        IReadOnlyDictionary<string, string>? aliases = null)
    {
        var valueSet = valueOptions.ToHashSet(StringComparer.Ordinal);
        var switchSet = switchOptions.ToHashSet(StringComparer.Ordinal);
        var repeatableSet = (repeatable ?? []).ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var loose = new List<string>();
        var index = 0;
        while (index < arguments.Count)
        {
            var argument = arguments[index];
            if (!argument.StartsWith('-') || argument.Length == 1)
            {
                loose.Add(positional ? argument : throw new UsageException($"Unexpected positional argument '{argument}'."));
                index++;
                continue;
            }

            var equals = argument.StartsWith("--", StringComparison.Ordinal) ? argument.IndexOf('=', StringComparison.Ordinal) : -1;
            var spelled = equals > 0 ? argument[..equals] : argument;
            var name = spelled.TrimStart('-').Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            name = aliases?.GetValueOrDefault(name, name) ?? name;
            if (switchSet.Contains(name) && equals < 0)
            {
                flags.Add(name);
                index++;
            }
            else if (valueSet.Contains(name))
            {
                if (equals < 0 && index + 1 >= arguments.Count)
                {
                    throw new UsageException($"{argument} needs a value.");
                }

                if (!found.TryGetValue(name, out var list))
                {
                    found[name] = list = [];
                }
                else if (!repeatableSet.Contains(name))
                {
                    throw new UsageException($"--{name} was given more than once.");
                }

                if (equals > 0)
                {
                    list.Add(argument[(equals + 1)..]);
                    index++;
                }
                else
                {
                    list.Add(arguments[index + 1]);
                    index += 2;
                }
            }
            else
            {
                throw new UsageException($"Unknown option '{argument}'.");
            }
        }

        return new CommandArguments(found, flags, loose);
    }

    public bool Has(string name) => switches.Contains(name);

    /// <summary>The value of an option given at most once, or <see langword="null"/>.</summary>
    public string? Single(string name) => values.TryGetValue(name, out var list) ? list[^1] : null;

    /// <summary>Every value of a repeatable option, in order.</summary>
    public IReadOnlyList<string> All(string name) => values.TryGetValue(name, out var list) ? list : [];

    /// <summary>The value of an option that must be given and not empty.</summary>
    public string Required(string name) => Single(name) is { Length: > 0 } value ? value : throw new UsageException($"Missing --{name}.");

    /// <summary>A whole number from <paramref name="minimum"/> to <paramref name="maximum"/>, or <paramref name="fallback"/> when absent.</summary>
    public int Number(string name, int fallback, int minimum, int maximum)
    {
        var text = Single(name);
        if (text is null)
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
            ? number
            : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
    }
}
