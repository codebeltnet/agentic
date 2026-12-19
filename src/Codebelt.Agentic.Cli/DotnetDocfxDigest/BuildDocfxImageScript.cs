using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

/// <summary>
/// Wires BuildRunActions.ps1 into an existing BuildDocfxImage.ps1: the materializer runs before the Docker
/// build and the generated run-actions directory is removed afterwards. Standard shapes are rewritten by
/// pattern; anything else is edited through the PowerShell AST and left untouched unless the result parses.
/// </summary>
internal static class DocfxBuildDocfxImageScript
{
    private const string Invoke = "& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')";
    private const string CleanupTest = "if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {";
    private const string CleanupRemove = "Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force";

    private static readonly Regex StandardFlat = new(
        @"(?i)\A\s*(?<version>\$version\s*=\s*minver[^\r\n]*)(?:\r?\n[ \t]*)+(?<metadata>docfx\s+metadata[^\r\n]*)(?:\r?\n[ \t]*)+(?:&\s*\(Join-Path\s+\$PSScriptRoot\s+['""]BuildRunActions\.ps1['""]\)(?:\r?\n[ \t]*)+)?(?<docker>docker\s+buildx\s+build[^\r\n]*)(?:\r?\n[ \t]*)+(?<cleanup>get-childitem\b[^\r\n]*\|\s*remove-item[^\r\n]*)\s*\z",
        RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex StandardTry = new(
        @"(?i)\A\s*(?<version>\$version\s*=\s*minver[^\r\n]*)(?:\r?\n[ \t]*)+(?<metadata>docfx\s+metadata[^\r\n]*)(?:\r?\n[ \t]*)+(?:&\s*\(Join-Path\s+\$PSScriptRoot\s+['""]BuildRunActions\.ps1['""]\)(?:\r?\n[ \t]*)+)?try\s*\{(?:\r?\n[ \t]*)+(?<docker>docker\s+buildx\s+build[^\r\n]*)(?:\r?\n[ \t]*)+\}(?:\r?\n[ \t]*)+finally\s*\{(?:\r?\n[ \t]*)+(?<cleanup>get-childitem\b[^\r\n]*\|\s*remove-item[^\r\n]*)(?:(?:\r?\n[ \t]*)+if\s*\(\s*Test-Path\s+-LiteralPath\s+\(Join-Path\s+\$PSScriptRoot\s+['""]run-actions['""]\)\s*\)\s*\{(?:\r?\n[ \t]*)+Remove-Item\s+-LiteralPath\s+\(Join-Path\s+\$PSScriptRoot\s+['""]run-actions['""]\)\s+-Recurse\s+-Force(?:\r?\n[ \t]*)+\})?(?:\r?\n[ \t]*)+\}\s*\z",
        RegexOptions.None, TimeSpan.FromSeconds(5));

    /// <summary>True when <paramref name="script"/> parses as PowerShell; <paramref name="errors"/> lists the parse errors.</summary>
    public static bool Parses(string script, out string errors)
    {
        Parser.ParseInput(script, out _, out var parseErrors);
        errors = string.Join(" ", parseErrors.Select(error => error.ToString()));
        return parseErrors.Length == 0;
    }

    public static string Update(string original)
    {
        var nl = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var trailingNewline = Regex.IsMatch(original, @"\r?\n\z", RegexOptions.None, TimeSpan.FromSeconds(5)) ? nl : string.Empty;
        var match = StandardFlat.Match(original);
        if (!match.Success) match = StandardTry.Match(original);
        if (match.Success)
        {
            return string.Join(nl,
                match.Groups["version"].Value.Trim(),
                match.Groups["metadata"].Value.Trim(),
                Invoke,
                "try {",
                "    " + match.Groups["docker"].Value.Trim(),
                "}",
                "finally {",
                "    " + match.Groups["cleanup"].Value.Trim(),
                "    " + CleanupTest,
                "        " + CleanupRemove,
                "    }",
                "}") + trailingNewline;
        }

        var ast = Parser.ParseInput(original, out _, out var parseErrors);
        if (parseErrors.Length > 0)
        {
            return original;
        }

        var hasInvoke = ast.Find(IsMaterializerInvocation, searchNestedScriptBlocks: true) is not null;
        var hasCleanup = Regex.IsMatch(original, @"(?i)['""]run-actions['""]", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (hasInvoke && hasCleanup)
        {
            return original;
        }

        var dockerCommands = ast.FindAll(node => node is CommandAst command && IsDockerBuild(command), searchNestedScriptBlocks: true).ToList();
        if (dockerCommands.Count == 0)
        {
            return original;
        }

        var enclosingTries = new List<TryStatementAst?>();
        var directStatements = new List<StatementAst?>();
        foreach (var command in dockerCommands)
        {
            TryStatementAst? tryNode = null;
            StatementAst? statement = null;
            for (var current = command; current is not null; current = current.Parent)
            {
                if (statement is null && current is StatementAst candidate && current.Parent is StatementBlockAst or NamedBlockAst)
                {
                    statement = candidate;
                }

                if (current.Parent is TryStatementAst parentTry && ReferenceEquals(current, parentTry.Body))
                {
                    tryNode = parentTry;
                    break;
                }
            }

            enclosingTries.Add(tryNode);
            directStatements.Add(statement);
        }

        var edits = new List<(int Offset, int Length, string Text)>();
        var allInSameTry = enclosingTries[0] is not null && enclosingTries.All(tryNode => ReferenceEquals(tryNode, enclosingTries[0]));
        if (allInSameTry)
        {
            var tryAst = enclosingTries[0]!;
            var tryIndent = LineIndent(original, tryAst.Extent.StartOffset);
            if (tryIndent is null)
            {
                return original;
            }

            if (!hasInvoke)
            {
                edits.Add((tryAst.Extent.StartOffset, 0, Invoke + nl + tryIndent));
            }

            if (!hasCleanup)
            {
                if (tryAst.Finally is { } finallyBlock)
                {
                    var bodyIndent = tryIndent + "    ";
                    if (finallyBlock.Statements.Count > 0 && LineIndent(original, finallyBlock.Statements[^1].Extent.StartOffset) is { } lastIndent)
                    {
                        bodyIndent = lastIndent;
                    }

                    var cleanupLines = string.Join(nl, bodyIndent + CleanupTest, bodyIndent + "    " + CleanupRemove, bodyIndent + "}");
                    var closeOffset = finallyBlock.Extent.EndOffset - 1;
                    var closeIndent = LineIndent(original, closeOffset);
                    edits.Add(closeIndent is not null
                        ? (closeOffset - closeIndent.Length, 0, cleanupLines + nl)
                        : (closeOffset, 0, nl + cleanupLines + nl + tryIndent));
                }
                else
                {
                    var finallyText = string.Join(nl,
                        tryIndent + "finally {",
                        tryIndent + "    " + CleanupTest,
                        tryIndent + "        " + CleanupRemove,
                        tryIndent + "    }",
                        tryIndent + "}");
                    edits.Add((tryAst.Extent.EndOffset, 0, nl + finallyText));
                }
            }
        }
        else
        {
            var parentBlock = directStatements[0]?.Parent;
            if (parentBlock is null || directStatements.Any(statement => statement is null || !ReferenceEquals(statement.Parent, parentBlock)))
            {
                return original;
            }

            var ordered = directStatements.Select(statement => statement!).DistinctBy(statement => statement.Extent.StartOffset)
                .OrderBy(statement => statement.Extent.StartOffset).ToList();
            var first = ordered[0];
            var last = ordered[^1];
            var indent = LineIndent(original, first.Extent.StartOffset);
            if (indent is null)
            {
                return original;
            }

            if (hasCleanup)
            {
                if (!hasInvoke)
                {
                    edits.Add((first.Extent.StartOffset, 0, Invoke + nl + indent));
                }
            }
            else
            {
                var dockerSlice = original.Substring(first.Extent.StartOffset, last.Extent.EndOffset - first.Extent.StartOffset);
                var indentedDocker = string.Join(nl, Regex.Split(dockerSlice, @"\r?\n", RegexOptions.None, TimeSpan.FromSeconds(5)).Select(line =>
                {
                    if (Regex.IsMatch(line, @"^[ \t]*$", RegexOptions.None, TimeSpan.FromSeconds(5)))
                    {
                        return string.Empty;
                    }

                    if (indent.Length > 0 && line.StartsWith(indent, StringComparison.Ordinal))
                    {
                        return indent + "    " + line[indent.Length..];
                    }

                    return indent + "    " + line;
                }));
                var replaceEnd = last.Extent.EndOffset;
                var cleanupBody = new List<string>();
                var statements = parentBlock switch
                {
                    StatementBlockAst block => block.Statements.ToList(),
                    NamedBlockAst named => named.Statements.ToList(),
                    _ => []
                };
                var lastIndex = statements.FindIndex(statement => ReferenceEquals(statement, last));
                if (lastIndex >= 0 && lastIndex + 1 < statements.Count)
                {
                    var next = statements[lastIndex + 1];
                    var gap = original.Substring(last.Extent.EndOffset, next.Extent.StartOffset - last.Extent.EndOffset);
                    if (Regex.IsMatch(gap, @"^\s*$", RegexOptions.None, TimeSpan.FromSeconds(5)) && IsApiCleanupPipeline(next))
                    {
                        cleanupBody.Add(indent + "    " + next.Extent.Text.Trim());
                        replaceEnd = next.Extent.EndOffset;
                    }
                }

                cleanupBody.Add(indent + "    " + CleanupTest);
                cleanupBody.Add(indent + "        " + CleanupRemove);
                cleanupBody.Add(indent + "    }");
                var replacement = new List<string>();
                if (!hasInvoke)
                {
                    replacement.Add(Invoke);
                    replacement.Add(indent + "try {");
                }
                else
                {
                    replacement.Add("try {");
                }

                replacement.Add(indentedDocker);
                replacement.Add(indent + "}");
                replacement.Add(indent + "finally {");
                replacement.AddRange(cleanupBody);
                replacement.Add(indent + "}");
                edits.Add((first.Extent.StartOffset, replaceEnd - first.Extent.StartOffset, string.Join(nl, replacement)));
            }
        }

        if (edits.Count == 0)
        {
            return original;
        }

        var updated = original;
        foreach (var edit in edits.OrderByDescending(edit => edit.Offset).ThenByDescending(edit => edit.Length))
        {
            updated = updated.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
        }

        return Parses(updated, out _) ? updated : original;
    }

    private static bool IsMaterializerInvocation(Ast node)
    {
        if (node is not CommandAst command)
        {
            return false;
        }

        if (Regex.IsMatch(command.GetCommandName() ?? string.Empty, @"(^|[\\/])BuildRunActions\.ps1$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (command.InvocationOperator is not (TokenKind.Ampersand or TokenKind.Dot))
        {
            return false;
        }

        var target = command.CommandElements[0];
        if (target is ParenExpressionAst paren &&
            paren.Pipeline is PipelineAst pipeline &&
            pipeline.PipelineElements.Count == 1 &&
            pipeline.PipelineElements[0] is CommandAst join &&
            string.Equals(join.GetCommandName(), "Join-Path", StringComparison.OrdinalIgnoreCase))
        {
            return join.CommandElements.Any(element =>
                element is StringConstantExpressionAst constant && string.Equals(constant.Value, "BuildRunActions.ps1", StringComparison.OrdinalIgnoreCase));
        }

        return Regex.IsMatch(target.Extent.Text, @"\A""\$(?:PSScriptRoot|\{PSScriptRoot\})[\\/]BuildRunActions\.ps1""\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    }

    private static bool IsDockerBuild(CommandAst command)
    {
        if (command.CommandElements.Count < 2)
        {
            return false;
        }

        var name = command.GetCommandName();
        if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name, @"(^|[\\/])docker(\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        var first = command.CommandElements[1].Extent.Text.Trim('\'', '"');
        if (string.Equals(first, "build", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(first, "buildx", StringComparison.OrdinalIgnoreCase) && command.CommandElements.Count >= 3 &&
               string.Equals(command.CommandElements[2].Extent.Text.Trim('\'', '"'), "build", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApiCleanupPipeline(StatementAst statement)
    {
        if (statement is not PipelineAst pipeline || pipeline.PipelineElements.Count != 2 ||
            pipeline.PipelineElements[0] is not CommandAst first || pipeline.PipelineElements[1] is not CommandAst second)
        {
            return false;
        }

        var firstName = first.GetCommandName();
        var secondName = second.GetCommandName();
        return (string.Equals(firstName, "Get-ChildItem", StringComparison.OrdinalIgnoreCase) || string.Equals(firstName, "gci", StringComparison.OrdinalIgnoreCase)) &&
               (string.Equals(secondName, "Remove-Item", StringComparison.OrdinalIgnoreCase) || string.Equals(secondName, "ri", StringComparison.OrdinalIgnoreCase)) &&
               Regex.IsMatch(pipeline.Extent.Text, @"(?i)\bapi\b", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    private static string? LineIndent(string text, int offset)
    {
        if (offset == 0)
        {
            return string.Empty;
        }

        var lineStart = text.LastIndexOf('\n', offset - 1);
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        var prefix = text[lineStart..offset];
        return Regex.IsMatch(prefix, @"^[ \t]*$", RegexOptions.None, TimeSpan.FromSeconds(5)) ? prefix : null;
    }
}
