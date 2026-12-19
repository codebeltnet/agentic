using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Browser checks of the run-action toolbar (<c>assets/run-actions.js</c>, exception X2) against a DocFX site rendered
/// by <see cref="RunActionsCoreDeliveryTest"/>: aligned controls, complete clipboard payloads, keyboard and touch,
/// preview and feedback, no navigation or downloads, fresh copies of regenerated scripts, Context7 startup and the
/// no-JavaScript fallback. Optionally also checks a representative built xUnit site
/// (<c>DOCFX_ACTIONS_REPRESENTATIVE_SITE</c>) and captures its toolbar (<c>DOCFX_ACTIONS_SCREENSHOT</c>).
/// </summary>
internal static partial class RunActionsBrowserChecks
{
    private const string Marker = "ShouldBootstrapMinimalWorkerProgram";
    private const string Explanation = "The test runs the displayed method and checks the correlation identifier returned from the DI container.";
    private static readonly string[] Permissions = ["clipboard-read", "clipboard-write"];
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static bool _installed;

    private const string ClipboardSpy = """
        () => {
          const clipboard = navigator.clipboard;
          const writeText = clipboard.writeText.bind(clipboard);
          clipboard.writeText = text => {
            window.copiedText = Promise.resolve(text);
            return writeText(text);
          };
          const write = clipboard.write.bind(clipboard);
          clipboard.write = items => {
            window.copiedText = items[0].getType('text/plain').then(blob => blob.text()).catch(() => null);
            return write(items);
          };
        }
        """;

    private const string CheckmarkAppearance = """
        async node => {
          await Promise.all(node.parentElement.getAnimations().map(animation => animation.finished));
          const glyph = getComputedStyle(node, '::before');
          const { width, height, x, y } = node.getBoundingClientRect();
          const control = node.parentElement.getBoundingClientRect();
          return JSON.stringify({
            content: glyph.content, font: glyph.fontFamily, size: glyph.fontSize, color: glyph.color,
            width, height, x: Math.round(x - control.x), y: Math.round(y - control.y),
          });
        }
        """;

    [GeneratedRegex(@"\A& \{\r?\n#requires -Version 7\.0\r?\n[\s\S]*\r?\n\}\r?\n?\z")]
    private static partial Regex ExecutionScript();

    [GeneratedRegex("RequirePassingTests|ManifestStdin")]
    private static partial Regex RetiredParameters();

    [GeneratedRegex("View (Native|Docker) Script")]
    private static partial Regex ViewScriptLink();

    [GeneratedRegex(@"\r?\n\}\r?\n?\z")]
    private static partial Regex ClosingBrace();

    [GeneratedRegex(@"\A& \{\r?\n")]
    private static partial Regex OpeningBlock();

    /// <summary>Installs the pinned Chromium build once per test process; a no-op when it is already present.</summary>
    private static async Task EnsureChromiumAsync(CancellationToken ct)
    {
        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_installed)
            {
                var exitCode = await Task.Run(() => Microsoft.Playwright.Program.Main(["install", "chromium"]), ct).ConfigureAwait(false);
                Assert.True(exitCode == 0, $"Playwright could not install Chromium (exit {exitCode}).");
                _installed = true;
            }
        }
        finally
        {
            InstallGate.Release();
        }
    }

    public static async Task RunAsync(string site, Action<string> log, CancellationToken ct)
    {
        await EnsureChromiumAsync(ct).ConfigureAwait(false);
        var representative = Environment.GetEnvironmentVariable("DOCFX_ACTIONS_REPRESENTATIVE_SITE");
        await using var server = StaticSiteServer.Start(Path.GetFullPath(site), string.IsNullOrEmpty(representative) ? null : Path.GetFullPath(representative));
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        // The full Chromium build in new headless mode supports the asynchronous clipboard API.
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true, Channel = "chromium" }).ConfigureAwait(false);
        var context = await browser.NewContextAsync(new() { Permissions = Permissions, ViewportSize = new() { Width = 1280, Height = 900 } }).ConfigureAwait(false);

        var harnessUrl = server.BaseUrl + "/docs/packages.html";
        var harness = await OpenExampleAsync(context, harnessUrl, "class CorrelationStore").ConfigureAwait(false);
        Assert.True(await harness.Page.GetByText(Explanation, new() { Exact = true }).IsVisibleAsync(), "The recipe explanation must remain visible after the toolbar is attached.");
        await harness.Page.CloseAsync().ConfigureAwait(false);

        var desktop = await OpenExampleAsync(context, server.BaseUrl + "/docs/integration.html", Marker).ConfigureAwait(false);
        var page = desktop.Page;
        Assert.True(await page.EvaluateAsync<bool>("() => window.context7 === true"));
        await page.AddStyleTagAsync(new()
        {
            Content = """
                pre > a.code-action { color: #005fb8; }
                [data-bs-theme="dark"] pre > a.code-action { color: #75b6f2; }
                """
        }).ConfigureAwait(false);
        Task<string> Opacity() => desktop.Toolbar.EvaluateAsync<string>("node => getComputedStyle(node).opacity");
        Assert.Equal("0", await Opacity());
        await desktop.Sample.HoverAsync().ConfigureAwait(false);
        Assert.Equal("1", await Opacity());
        await CheckGeometryAsync(desktop).ConfigureAwait(false);

        var code = await desktop.Sample.Locator("code").InnerTextAsync().ConfigureAwait(false);
        await desktop.Original.ClickAsync().ConfigureAwait(false);
        var clipboardCheck = desktop.Original.Locator(".bi-check-lg");
        await clipboardCheck.WaitForAsync().ConfigureAwait(false);
        await desktop.Sample.HoverAsync(new() { Position = new() { X = 5, Y = 5 } }).ConfigureAwait(false);
        desktop.ClipboardCheckmark = await clipboardCheck.EvaluateAsync<string>(CheckmarkAppearance).ConfigureAwait(false);
        await CheckClipboardAsync(page, code).ConfigureAwait(false);
        await page.EvaluateAsync("async () => (await import('../public/run-actions.js')).enhanceRunActions()").ConfigureAwait(false);
        await desktop.Sample.Locator("a.code-action .bi-clipboard").WaitForAsync(new() { State = WaitForSelectorState.Attached }).ConfigureAwait(false);
        Assert.Equal(2, await desktop.Toolbar.Locator("button").CountAsync());

        await page.Mouse.MoveAsync(0, 0).ConfigureAwait(false);
        await desktop.Sample.Locator("xpath=preceding-sibling::*[1]").Locator("a").Last.FocusAsync().ConfigureAwait(false);
        Assert.Equal("0", await Opacity());
        await page.Keyboard.PressAsync("Tab").ConfigureAwait(false);
        Assert.True(await desktop.Actions[0].Button.EvaluateAsync<bool>("button => button === document.activeElement && button.matches(':focus-visible')"));
        Assert.Equal("1", await Opacity());
        await CheckCopyAsync(desktop, 0, button => button.PressAsync("Enter"), log).ConfigureAwait(false);
        await CheckCopyAsync(desktop, 1, button => button.ClickAsync(), log).ConfigureAwait(false);
        await page.EvaluateAsync("() => document.documentElement.setAttribute('data-bs-theme', 'dark')").ConfigureAwait(false);
        await desktop.Original.ClickAsync().ConfigureAwait(false);
        await clipboardCheck.WaitForAsync().ConfigureAwait(false);
        await desktop.Sample.HoverAsync(new() { Position = new() { X = 5, Y = 5 } }).ConfigureAwait(false);
        desktop.ClipboardCheckmark = await clipboardCheck.EvaluateAsync<string>(CheckmarkAppearance).ConfigureAwait(false);
        log("DocFX dark-theme clipboard checkmark: " + desktop.ClipboardCheckmark);
        await CheckCopyAsync(desktop, 0, button => button.ClickAsync(), log).ConfigureAwait(false);
        await CheckCopyAsync(desktop, 1, button => button.ClickAsync(), log).ConfigureAwait(false);
        await desktop.Status.Filter(new() { HasText = "Docker script copied." }).WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);

        await desktop.Actions[0].Button.PressAsync("Shift+Enter").ConfigureAwait(false);
        var preview = page.GetByRole(AriaRole.Dialog, new() { Name = "Native run script" });
        await preview.WaitForAsync().ConfigureAwait(false);
        Assert.Equal(desktop.Actions[0].Script, await preview.Locator("pre").TextContentAsync());
        await CheckClipboardAsync(page, desktop.Actions[1].Script).ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await preview.WaitForAsync(new() { State = WaitForSelectorState.Detached }).ConfigureAwait(false);
        Assert.True(await desktop.Actions[0].Button.EvaluateAsync<bool>("button => button === document.activeElement"));
        desktop.CheckPageUnchanged();

        var api = await OpenExampleAsync(context, server.BaseUrl + "/api/fixture.html", Marker).ConfigureAwait(false);
        await CheckCopyAsync(api, 0, button => button.PressAsync("Enter"), log).ConfigureAwait(false);
        await CheckCopyAsync(api, 1, button => button.PressAsync("Enter"), log).ConfigureAwait(false);
        // Regeneration keeps the asset URL; the copy must reflect the current bytes, not the cached response.
        var assetFile = server.ResolveSiteAsset(new Uri(api.Actions[0].Asset));
        var published = await File.ReadAllBytesAsync(assetFile, ct).ConfigureAwait(false);
        var regenerated = ClosingBrace().Replace(api.Actions[0].Script, "\n# regenerated\n}\n");
        try
        {
            await File.WriteAllTextAsync(assetFile, regenerated, ct).ConfigureAwait(false);
            await api.Status.Filter(new() { HasText = "Docker script copied." }).WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
            await api.Actions[0].Button.PressAsync("Enter").ConfigureAwait(false);
            await api.Status.Filter(new() { HasText = "Native script copied." }).WaitForAsync().ConfigureAwait(false);
            await CheckClipboardAsync(api.Page, regenerated).ConfigureAwait(false);
        }
        finally
        {
            await File.WriteAllBytesAsync(assetFile, published, CancellationToken.None).ConfigureAwait(false);
        }

        await api.Page.CloseAsync().ConfigureAwait(false);

        var mobileOptions = playwright.Devices["iPhone 13"];
        mobileOptions.Permissions = Permissions;
        await using (var mobile = await browser.NewContextAsync(mobileOptions).ConfigureAwait(false))
        {
            var touch = await OpenExampleAsync(mobile, server.BaseUrl + "/docs/integration.html", Marker).ConfigureAwait(false);
            Assert.True(await touch.Page.EvaluateAsync<bool>("() => matchMedia('(hover: none)').matches"));
            Assert.Equal("1", await touch.Toolbar.EvaluateAsync<string>("node => getComputedStyle(node).opacity"));
            await touch.Sample.ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
            await CheckGeometryAsync(touch).ConfigureAwait(false);
            Assert.True(await touch.Sample.Locator("code").EvaluateAsync<bool>("code => { code.scrollLeft = code.scrollWidth; return code.scrollLeft > 0; }"), "Wide C# must still scroll horizontally.");
            await CheckGeometryAsync(touch).ConfigureAwait(false);
            await CheckCopyAsync(touch, 0, button => button.TapAsync(), log).ConfigureAwait(false);
            await CheckCopyAsync(touch, 1, button => button.TapAsync(), log).ConfigureAwait(false);
        }

        await using (var noJs = await browser.NewContextAsync(new() { JavaScriptEnabled = false }).ConfigureAwait(false))
        {
            var fallback = await noJs.NewPageAsync().ConfigureAwait(false);
            await fallback.GotoAsync(page.Url).ConfigureAwait(false);
            Assert.Equal(1, await fallback.GetByRole(AriaRole.Link, new() { Name = "View Native Script" }).CountAsync());
            Assert.Equal(1, await fallback.GetByRole(AriaRole.Link, new() { Name = "View Docker Script" }).CountAsync());
            Assert.Contains("Assert.Equal", await fallback.Locator("pre code").InnerTextAsync(), StringComparison.Ordinal);
            await fallback.GotoAsync(harnessUrl).ConfigureAwait(false);
            Assert.True(await fallback.GetByText(Explanation, new() { Exact = true }).IsVisibleAsync());
        }

        await page.BringToFrontAsync().ConfigureAwait(false);
        await page.RouteAsync("**/native.ps1", route => route.FulfillAsync(new() { Status = 404, Body = "missing" })).ConfigureAwait(false);
        var block = await desktop.Sample.BoundingBoxAsync().ConfigureAwait(false);
        await desktop.Actions[0].Button.PressAsync("Enter").ConfigureAwait(false);
        await desktop.Status.Filter(new() { HasText = "Could not copy Native script." }).WaitForAsync().ConfigureAwait(false);
        AssertSameBox(block, await desktop.Sample.BoundingBoxAsync(), "A failed copy must not move or resize the code block.");
        Assert.Equal(Lf(desktop.Actions[1].Script), Lf(await page.EvaluateAsync<string>("() => navigator.clipboard.readText()")));
        desktop.CheckPageUnchanged();

        // Legacy unwrapped and truncated scripts are not complete paste units and must never reach the clipboard.
        var unwrapped = ClosingBrace().Replace(OpeningBlock().Replace(desktop.Actions[0].Script, string.Empty), "\n");
        var truncated = ClosingBrace().Replace(desktop.Actions[0].Script, "\n");
        foreach (var body in new[] { unwrapped, truncated })
        {
            await desktop.Status.Filter(new() { HasText = "Could not copy Native script." }).WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
            await page.UnrouteAsync("**/native.ps1").ConfigureAwait(false);
            await page.RouteAsync("**/native.ps1", route => route.FulfillAsync(new() { Status = 200, ContentType = "text/plain", Body = body })).ConfigureAwait(false);
            await desktop.Actions[0].Button.PressAsync("Enter").ConfigureAwait(false);
            await desktop.Status.Filter(new() { HasText = "Could not copy Native script." }).WaitForAsync().ConfigureAwait(false);
            Assert.Equal(Lf(desktop.Actions[1].Script), Lf(await page.EvaluateAsync<string>("() => navigator.clipboard.readText()")));
            desktop.CheckPageUnchanged();
        }

        if (server.HasRepresentative)
        {
            await context.RouteAsync("https://context7.com/widget.js", route => route.FulfillAsync(new() { ContentType = "text/javascript", Body = string.Empty })).ConfigureAwait(false);
            var visual = await OpenExampleAsync(context, server.BaseUrl + "/representative/api/Codebelt.Extensions.Xunit.TestOutputHelperAccessor.html", "ShouldExposeCurrentOutput").ConfigureAwait(false);
            await visual.Page.Locator("script[src=\"https://context7.com/widget.js\"][data-library=\"/codebeltnet/xunit\"]").WaitForAsync(new() { State = WaitForSelectorState.Attached }).ConfigureAwait(false);
            await visual.Sample.HoverAsync().ConfigureAwait(false);
            await CheckGeometryAsync(visual).ConfigureAwait(false);
            var screenshot = Environment.GetEnvironmentVariable("DOCFX_ACTIONS_SCREENSHOT");
            if (!string.IsNullOrEmpty(screenshot))
            {
                await visual.Sample.ScreenshotAsync(new() { Path = screenshot }).ConfigureAwait(false);
            }

            await CheckCopyAsync(visual, 0, button => button.ClickAsync(), log).ConfigureAwait(false);
            await CheckCopyAsync(visual, 1, button => button.ClickAsync(), log).ConfigureAwait(false);
        }

        await context.CloseAsync().ConfigureAwait(false);
        log("Browser checks passed: aligned controls, full clipboard payloads, keyboard and touch, preview and feedback, no navigation or downloads, Context7 and DocFX rendering.");
    }

    private static string Lf(string? text) => (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static async Task<Example> OpenExampleAsync(IBrowserContext context, string url, string marker)
    {
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await page.AddInitScriptAsync("(" + ClipboardSpy + ")()").ConfigureAwait(false);
        await page.GotoAsync(url).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => window.docfx?.ready").ConfigureAwait(false);
        var sample = page.Locator("pre.docfx-runnable").Filter(new() { HasText = marker });
        var toolbar = sample.Locator(".docfx-run-toolbar");
        var original = sample.Locator(":scope > a.code-action");
        var status = sample.GetByRole(AriaRole.Status);
        await sample.WaitForAsync().ConfigureAwait(false);
        Assert.Equal(1, await original.CountAsync());
        Assert.Equal(2, await toolbar.Locator("button").CountAsync());
        Assert.Equal(1, await sample.Locator("code.hljs").CountAsync());
        Assert.Equal(0, await page.GetByRole(AriaRole.Link, new() { NameRegex = ViewScriptLink() }).CountAsync());
        var association = sample.Locator("xpath=following-sibling::*[1]");
        Assert.Equal(string.Empty, await association.GetAttributeAsync("hidden"));

        var actions = new List<CopyAction>();
        foreach (var label in new[] { "Native", "Docker" })
        {
            var name = "Copy " + label + " run script";
            var button = toolbar.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            Assert.StartsWith(name, await button.GetAttributeAsync("title"), StringComparison.Ordinal);
            Assert.Equal(1, await button.Locator("svg[aria-hidden=true]").CountAsync());
            var href = await association.Locator("a[data-transport=" + label.ToLowerInvariant() + "]").GetAttributeAsync("href");
            var asset = new Uri(new Uri(url), href).AbsoluteUri;
            var response = await page.APIRequest.GetAsync(asset).ConfigureAwait(false);
            Assert.True(response.Ok, $"{label} asset request failed: {response.Status}");
            var script = await response.TextAsync().ConfigureAwait(false);
            Assert.Matches(ExecutionScript(), script);
            Assert.DoesNotMatch(RetiredParameters(), script);
            actions.Add(new CopyAction(label, button, asset, script));
        }

        var example = new Example(page, sample, original, toolbar, status, actions, url);
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                example.Navigations.Add(frame.Url);
            }
        };
        page.Download += (_, download) => example.Downloads.Add(download.SuggestedFilename);
        page.Popup += (_, popup) => example.Popups.Add(popup.Url);
        return example;
    }

    private static async Task CheckGeometryAsync(Example example)
    {
        var block = await example.Sample.BoundingBoxAsync().ConfigureAwait(false) ?? throw new InvalidOperationException("The code block has no box.");
        var controls = example.Actions.Select(action => action.Button).Append(example.Original).ToArray();
        var boxes = new List<LocatorBoundingBoxResult>();
        foreach (var control in controls)
        {
            boxes.Add(await control.BoundingBoxAsync().ConfigureAwait(false) ?? throw new InvalidOperationException("A control has no box."));
        }

        foreach (var box in boxes)
        {
            Assert.True(box.Y >= block.Y && box.Y - block.Y < 10, "Actions must start in the top row.");
            Assert.True(Math.Abs(box.Y - boxes[2].Y) < 1, "All three actions must share a row.");
        }

        for (var index = 1; index < boxes.Count; index++)
        {
            var previous = boxes[index - 1];
            Assert.True(Math.Abs(boxes[index].X - previous.X - previous.Width) < 5, "Controls must be adjacent.");
        }

        Assert.True(Math.Abs(block.X + block.Width - boxes[2].X - boxes[2].Width) < 8, "Copy stays at the top right.");
    }

    private static async Task CheckClipboardAsync(IPage page, string expected)
    {
        Assert.Equal(expected, await page.EvaluateAsync<string>("() => window.copiedText"));
        Assert.Equal(Lf(expected), Lf(await page.EvaluateAsync<string>("() => navigator.clipboard.readText()")));
    }

    private static async Task CheckCopyAsync(Example example, int index, Func<ILocator, Task> activate, Action<string> log)
    {
        var action = example.Actions[index];
        var block = await example.Sample.BoundingBoxAsync().ConfigureAwait(false);
        // Capture the one-second feedback in the browser. Under load it can reset between two locator calls.
        var measure = example.ClipboardCheckmark is null ? "() => null" : CheckmarkAppearance;
        await action.Button.EvaluateAsync($$"""
            button => {
              delete window.copyFeedback;
              const observer = new MutationObserver(async () => {
                const check = button.querySelector('.bi-check-lg');
                if (!check) return;
                observer.disconnect();
                const { width, height } = check.getBoundingClientRect();
                const visible = width > 0 && height > 0 && getComputedStyle(check).visibility === 'visible';
                const icons = button.querySelectorAll('svg').length;
                const appearance = await ({{measure}})(check);
                window.copyFeedback = { visible, icons, appearance };
              });
              observer.observe(button, { childList: true, subtree: true });
            }
            """).ConfigureAwait(false);
        await example.Page.RunAndWaitForResponseAsync(() => activate(action.Button), response => response.Url == action.Asset && response.Ok).ConfigureAwait(false);
        await example.Status.Filter(new() { HasText = action.Label + " script copied." }).WaitForAsync().ConfigureAwait(false);
        await example.Page.WaitForFunctionAsync("() => !!window.copyFeedback").ConfigureAwait(false);
        var feedback = await example.Page.EvaluateAsync<JsonElement>("() => window.copyFeedback").ConfigureAwait(false);
        Assert.True(feedback.GetProperty("visible").GetBoolean());
        Assert.Equal(0, feedback.GetProperty("icons").GetInt32());
        if (example.ClipboardCheckmark is not null)
        {
            var appearance = feedback.GetProperty("appearance").GetString();
            Assert.Equal(example.ClipboardCheckmark, appearance);
            log(action.Label + " checkmark matches DocFX clipboard: " + appearance);
        }

        await CheckClipboardAsync(example.Page, action.Script).ConfigureAwait(false);
        AssertSameBox(block, await example.Sample.BoundingBoxAsync(), "Copy feedback must not move or resize the code block.");
        await action.Button.Locator("svg").WaitForAsync().ConfigureAwait(false);
        example.CheckPageUnchanged();
    }

    private static void AssertSameBox(LocatorBoundingBoxResult? expected, LocatorBoundingBoxResult? actual, string message)
    {
        Assert.True(expected is not null && actual is not null, message);
        Assert.True(expected.X == actual.X && expected.Y == actual.Y && expected.Width == actual.Width && expected.Height == actual.Height,
            $"{message} Before: {expected.X},{expected.Y} {expected.Width}x{expected.Height}; after: {actual.X},{actual.Y} {actual.Width}x{actual.Height}.");
    }

    private sealed record CopyAction(string Label, ILocator Button, string Asset, string Script);

    private sealed class Example(IPage page, ILocator sample, ILocator original, ILocator toolbar, ILocator status, IReadOnlyList<CopyAction> actions, string url)
    {
        public IPage Page { get; } = page;
        public ILocator Sample { get; } = sample;
        public ILocator Original { get; } = original;
        public ILocator Toolbar { get; } = toolbar;
        public ILocator Status { get; } = status;
        public IReadOnlyList<CopyAction> Actions { get; } = actions;
        public string? ClipboardCheckmark { get; set; }
        public List<string> Navigations { get; } = [];
        public List<string> Downloads { get; } = [];
        public List<string> Popups { get; } = [];

        public void CheckPageUnchanged()
        {
            Assert.Equal(url, Page.Url);
            Assert.Empty(Navigations);
            Assert.Empty(Downloads);
            Assert.Empty(Popups);
        }
    }

    /// <summary>
    /// Serves the rendered site the way a static host does: scripts are attachments that browsers may cache, so a
    /// regenerated script under the same URL proves the toolbar revalidates instead of copying a stale response.
    /// </summary>
    private sealed class StaticSiteServer : IAsyncDisposable
    {
        private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            [".js"] = "text/javascript", [".html"] = "text/html", [".css"] = "text/css",
            [".woff2"] = "font/woff2", [".woff"] = "font/woff", [".json"] = "application/json",
        };

        private readonly HttpListener _listener;
        private readonly string _site;
        private readonly string? _representative;
        private readonly Task _loop;
        private readonly Lock _indexGate = new();
        private Dictionary<string, string> _index = new(StringComparer.Ordinal);

        private StaticSiteServer(HttpListener listener, string baseUrl, string site, string? representative)
        {
            _listener = listener;
            _site = site;
            _representative = representative;
            BaseUrl = baseUrl;
            _loop = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }

        public bool HasRepresentative => _representative is not null;

        public static StaticSiteServer Start(string site, string? representative)
        {
            const int maxAttempts = 16;
            for (var attempt = 0; ; attempt++)
            {
                int port;
                using (var tcp = new TcpListener(IPAddress.Loopback, 0))
                {
                    tcp.Start();
                    port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                }

                var baseUrl = $"http://127.0.0.1:{port}";
                var listener = new HttpListener();
                try
                {
                    listener.Prefixes.Add(baseUrl + "/");
                    listener.Start();
                    return new StaticSiteServer(listener, baseUrl, site, representative);
                }
                catch (HttpListenerException)
                {
                    listener.Close();
                    if (attempt + 1 == maxAttempts)
                    {
                        throw;
                    }
                }
            }
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }

                _ = Task.Run(() => Respond(context));
            }
        }

        private void Respond(HttpListenerContext context)
        {
            var response = context.Response;
            try
            {
                var pathname = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath);
                var root = _site;
                if (_representative is not null && pathname.StartsWith("/representative/", StringComparison.Ordinal))
                {
                    root = _representative;
                    pathname = pathname["/representative".Length..];
                }

                // Only files found by enumerating the served roots are ever opened; the request path is a lookup key,
                // never part of a file path. A miss rescans once, because the test regenerates scripts while serving.
                var key = (ReferenceEquals(root, _site) ? "site:" : "representative:") + pathname;
                if (!TryResolve(key, out var file))
                {
                    response.StatusCode = 404;
                    return;
                }

                var content = File.ReadAllBytes(file);
                response.ContentType = MimeTypes.TryGetValue(Path.GetExtension(file), out var mime) ? mime : "text/plain";
                if (file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    response.AddHeader("Content-Disposition", "attachment");
                    response.AddHeader("Cache-Control", "max-age=3600");
                    response.AddHeader("Last-Modified", File.GetLastWriteTimeUtc(file).ToString("R"));
                }

                response.ContentLength64 = content.Length;
                response.OutputStream.Write(content);
            }
            catch (Exception)
            {
                response.StatusCode = 500;
            }
            finally
            {
                try
                {
                    response.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        public string ResolveSiteAsset(Uri asset)
        {
            var key = "site:" + Uri.UnescapeDataString(asset.AbsolutePath);
            return TryResolve(key, out var file) ? file : throw new FileNotFoundException("Unknown fixture asset.", key);
        }

        private bool TryResolve(string key, out string file)
        {
            lock (_indexGate)
            {
                if (_index.TryGetValue(key, out file!) && File.Exists(file))
                {
                    return true;
                }

                var index = new Dictionary<string, string>(StringComparer.Ordinal);
                AddFiles(index, "site:", _site);
                if (_representative is not null)
                {
                    AddFiles(index, "representative:", _representative);
                }

                _index = index;
                return _index.TryGetValue(key, out file!);
            }
        }

        private static void AddFiles(Dictionary<string, string> index, string prefix, string root)
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                index[prefix + "/" + Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')] = path;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            await _loop.ConfigureAwait(false);
        }
    }
}
