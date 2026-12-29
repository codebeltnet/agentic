using System.Text;
using System.Text.Json.Nodes;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Thin non-interactive wrapper around <c>git</c> and <c>gh</c> API calls for <c>git-remote-protect</c> and <c>git-remote-deliver</c>.
/// Reuses <see cref="Git"/> process ownership and <see cref="ScratchLocation"/> isolation rules.
/// </summary>
internal sealed class ProtectGitHubClient(string directory, CancellationToken token)
{
    public string WorkingDirectory => directory;

    public async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TryAsync("git", ["-c", "core.fsmonitor=false", .. arguments]);
        return result.Code == 0 ? result.Output : throw Failure("git", arguments[0], result);
    }

    public Task<Git.Result> TryGitAsync(params string[] arguments) => TryAsync("git", ["-c", "core.fsmonitor=false", .. arguments]);

    public async Task<string> GhAsync(string? stdin = null, params string[] arguments)
    {
        var result = await TryAsync("gh", arguments, stdin);
        return result.Code == 0 ? result.Output : throw Failure("gh", arguments[0], result);
    }

    public Task<Git.Result> TryGhAsync(string? stdin = null, params string[] arguments) => TryAsync("gh", arguments, stdin);

    public async Task<ApiResult<JsonNode>> TryGetJsonAsync(string endpoint)
    {
        var result = await TryGhAsync(null, "api", endpoint);
        if (result.Code != 0)
        {
            return ApiResult<JsonNode>.Fail(ClassifyHttpStatus(result), FormatError(result));
        }

        if (string.IsNullOrWhiteSpace(result.Output))
        {
            return ApiResult<JsonNode>.Ok(new JsonObject());
        }

        return ApiResult<JsonNode>.Ok(JsonNode.Parse(result.Output) ?? new JsonObject());
    }

    public async Task<ApiResult<JsonObject[]>> TryGetPagesAsync(string endpoint)
    {
        var result = await TryGhAsync(null, "api", "--paginate", "--slurp", endpoint);
        if (result.Code != 0)
        {
            return ApiResult<JsonObject[]>.Fail(ClassifyHttpStatus(result), FormatError(result));
        }

        if (string.IsNullOrWhiteSpace(result.Output))
        {
            return ApiResult<JsonObject[]>.Ok([]);
        }

        var parsed = JsonNode.Parse(result.Output);
        if (parsed is JsonArray outer)
        {
            var items = new List<JsonObject>();
            foreach (var page in outer)
            {
                if (page is JsonArray pageArray)
                {
                    items.AddRange(pageArray.OfType<JsonObject>());
                }
                else if (page is JsonObject pageObject)
                {
                    items.Add(pageObject);
                }
            }

            return ApiResult<JsonObject[]>.Ok([.. items]);
        }

        return ApiResult<JsonObject[]>.Ok([]);
    }

    /// <summary>Follows every page of an endpoint that wraps its items in <paramref name="property"/> and returns them as one array.</summary>
    public async Task<ApiResult<JsonNode>> TryGetPagedItemsAsync(string endpoint, string property)
    {
        var pages = await TryGetPagesAsync(endpoint);
        if (!pages.Succeeded)
        {
            return ApiResult<JsonNode>.Fail(pages.HttpStatus, pages.Error);
        }

        var items = new JsonArray();
        foreach (var page in pages.Value!)
        {
            foreach (var item in page[property] as JsonArray ?? [])
            {
                items.Add(item?.DeepClone());
            }
        }

        return ApiResult<JsonNode>.Ok(items);
    }

    public async Task<JsonNode?> SendJsonAsync(string method, string endpoint, JsonObject? payload)
    {
        var body = payload?.ToJsonString(ProtectRules.Compact);
        string[] args = payload is null
            ? ["api", "--method", method, endpoint]
            : ["api", "--method", method, "-H", "Content-Type: application/json", "--input", "-", endpoint];
        var output = await GhAsync(body, args);
        return string.IsNullOrWhiteSpace(output) ? null : JsonNode.Parse(output);
    }

    public async Task<string?> TryGetRepositoryRootAsync()
    {
        var check = await TryGitAsync("rev-parse", "--is-inside-work-tree", "--show-toplevel");
        if (check.Code != 0)
        {
            return null;
        }

        var lines = check.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length >= 2 && lines[0] == "true" ? lines[1] : null;
    }

    public async Task<string> EnsureScratchPathAsync(string path, string? repositoryRoot)
    {
        var target = Path.GetFullPath(path, directory);
        if (string.IsNullOrWhiteSpace(repositoryRoot))
        {
            return target;
        }

        var verdict = await ScratchLocation.CheckAsync(repositoryRoot, target, token);
        return verdict switch
        {
            ScratchVerdict.Allowed => target,
            ScratchVerdict.OutsideBot => throw new InvalidOperationException("Protection scratch output must stay outside the repository or beneath ignored .bot/."),
            ScratchVerdict.NotIgnored => throw new InvalidOperationException(".bot/ is not ignored by Git; choose an operating-system temporary directory."),
            _ => throw new InvalidOperationException("Scratch path validation failed."),
        };
    }

    private async Task<Git.Result> TryAsync(string name, string[] arguments, string? stdin = null)
    {
        System.Diagnostics.ProcessStartInfo startInfo;
        try
        {
            startInfo = Git.CreateStartInfo(name, directory, arguments);
        }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException($"Required command '{name}' is unavailable. Install it and retry.");
        }

        startInfo.StandardOutputEncoding = Encoding.UTF8;
        Git.ClearRepositoryContext(startInfo);
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        return await Git.RunProcessAsync(startInfo, token, stdin);
    }

    private static int ClassifyHttpStatus(Git.Result result)
    {
        var combined = result.Error + "\n" + result.Output;
        foreach (var status in new[] { 401, 403, 404, 422, 500, 502, 503 })
        {
            if (combined.Contains($"HTTP {status}", StringComparison.OrdinalIgnoreCase)
                || combined.Contains($"\"status\":\"{status}\"", StringComparison.OrdinalIgnoreCase)
                || combined.Contains($"\"status\": \"{status}\"", StringComparison.OrdinalIgnoreCase))
            {
                return status;
            }
        }

        return 0;
    }

    private static string FormatError(Git.Result result) =>
        string.Join('\n', new[] { result.Output.Trim(), result.Error.Trim() }.Where(text => text.Length > 0));

    private static InvalidOperationException Failure(string name, string argument, Git.Result result) =>
        new($"{name} {argument} failed (exit {result.Code}): {FormatError(result)}");
}

internal sealed record ApiResult<T>(bool Succeeded, T? Value, int HttpStatus, string Error)
{
    public static ApiResult<T> Ok(T value) => new(true, value, 200, string.Empty);

    public static ApiResult<T> Fail(int status, string error) => new(false, default, status, error);
}
