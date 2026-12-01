using System.Collections;
using System.Text;

internal static class DocfxConfigLayoutTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxConfigLayout");
        var reportType = h.Type("Report");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. ResolveDocfxPath
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "no docfx.json");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, "missing.json"), "explicit missing");
            var rootDocfx = Path.Combine(tempDir, "docfx.json");
            File.WriteAllText(rootDocfx, "{}");
            h.Equal(rootDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "root docfx.json");
            var explicitDocfx = Path.Combine(tempDir, "custom.json");
            File.WriteAllText(explicitDocfx, "{}");
            h.Equal(explicitDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, "custom.json"), "explicit docfx.json");
            var dotDocfxDir = Path.Combine(tempDir, ".docfx");
            Directory.CreateDirectory(dotDocfxDir);
            var convDocfx = Path.Combine(dotDocfxDir, "docfx.json");
            File.WriteAllText(convDocfx, "{}");
            h.Equal(convDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "conventional .docfx/docfx.json");

            // 2. ReadDocfxSiteBaseUrl (IOException + JsonException + missing/non-object/valid branches)
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", Path.Combine(tempDir, "missing-url.json")), "missing url file");
            var urlFile = Path.Combine(tempDir, "url.json");
            File.WriteAllText(urlFile, "not json");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "invalid json url");
            File.WriteAllText(urlFile, "{}");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing build");
            File.WriteAllText(urlFile, """{"build": 1}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-object build");
            File.WriteAllText(urlFile, """{"build": {}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing sitemap");
            File.WriteAllText(urlFile, """{"build": {"sitemap": 1}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-object sitemap");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": 42}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-string baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": " / "}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "empty trimmed baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": "https://docs.example.com/"}}}""");
            h.Equal("https://docs.example.com", (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "valid baseUrl");

            // 3. ValidateApiOverwriteLayout + pattern/Levenshtein helpers
            // 3a. Non-.docfx workspace with no api/ directory -> skipped cleanly
            var otherWs = Path.Combine(tempDir, "other-ws");
            Directory.CreateDirectory(otherWs);
            var otherCfg = Path.Combine(otherWs, "docfx.json");
            File.WriteAllText(otherCfg, "{}");
            var r0 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, otherCfg, otherWs, r0);
            h.Equal(0, ((IList)h.GetObj(r0, "Errors")!).Count, "non-.docfx without api skipped");

            // 3b. Unreadable/invalid JSON -> warning
            var badCfg = Path.Combine(dotDocfxDir, "bad.json");
            File.WriteAllText(badCfg, "{ invalid");
            var r1 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, badCfg, dotDocfxDir, r1);
            h.Equal(1, ((IList)h.GetObj(r1, "Warnings")!).Count, "invalid json warning");

            // 3c. No build property -> returns early
            File.WriteAllText(convDocfx, "{}");
            var r2 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r2);
            h.Equal(0, ((IList)h.GetObj(r2, "Errors")!).Count, "no build object");

            // 3d. Valid config without api/ dir
            File.WriteAllText(convDocfx, """
            {
              "build": {
                "content": [{ "files": ["articles/**.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }]
              }
            }
            """);
            var r3 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r3);
            h.Equal(0, ((IList)h.GetObj(r3, "Errors")!).Count, "valid overwrite config");

            // 3e. Invalid config + misplaced file + synthetic UID filename + toc.md ignored
            var apiDir = Path.Combine(dotDocfxDir, "api");
            var typesDir = Path.Combine(apiDir, "types");
            Directory.CreateDirectory(typesDir);
            File.WriteAllText(Path.Combine(apiDir, "toc.md"), "# toc");
            File.WriteAllText(Path.Combine(apiDir, "Misplaced.md"), "# misplaced");
            File.WriteAllText(Path.Combine(typesDir, "Demo.Ext.%3cG%3e%2412345678.md"), "# synthetic");
            File.WriteAllText(Path.Combine(typesDir, "Demo.Good.md"), "# good");
            File.WriteAllText(convDocfx, """
            {
              "build": {
                "content": ["api/**/*.md", "api/namespaces/**/*.md", "api/types/**/*.md", { "files": ["docs/*.md"], "exclude": ["api/namespaces/*.md", "api/types/*.md", " "] }, 123],
                "overwrite": "api/**/*.md"
              }
            }
            """);
            var r4 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r4);
            var errs4 = (IList)h.GetObj(r4, "Errors")!;
            h.Equal(3, errs4.Count, "config invalid + misplaced + synthetic filename");

            // Also cover non-.docfx with api/namespaces existing and api/ existing
            var nsWs = Path.Combine(tempDir, "ns-ws");
            Directory.CreateDirectory(Path.Combine(nsWs, "api", "namespaces"));
            var nsCfg = Path.Combine(nsWs, "docfx.json");
            File.WriteAllText(nsCfg, """{"build": {}}""");
            var rNs = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, nsCfg, nsWs, rNs);
            h.Equal(1, ((IList)h.GetObj(rNs, "Errors")!).Count, "ns-ws validated");

            var apiOnlyWs = Path.Combine(tempDir, "api-ws");
            Directory.CreateDirectory(Path.Combine(apiOnlyWs, "api"));
            var apiCfg = Path.Combine(apiOnlyWs, "docfx.json");
            File.WriteAllText(apiCfg, """{"build": {}}""");
            var rApi = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, apiCfg, apiOnlyWs, rApi);
            h.Equal(1, ((IList)h.GetObj(rApi, "Errors")!).Count, "api-ws validated");

            // Pattern/near-miss/Levenshtein edge cases
            h.Equal("", (string)h.InvokeStatic(t, "NormalizeDocfxPattern", (object?)null)!, "null pattern normalized");
            h.False((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", " ", "api/foo")!, "blank actual not near miss");
            h.True((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "api/other", "api/foo")!, "api/ segment near miss");
            h.True((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "custom/fo", "custom/foo")!, "Levenshtein <= 3 near miss");
            h.False((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "completely/different", "custom/foo")!, "not near miss");

            // 4. ResolveDefaultFramework
            var fwFile = Path.Combine(tempDir, "fw.json");
            File.WriteAllText(fwFile, "{ bad");
            var rf1 = h.New(reportType);
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, rf1), "invalid fw json");
            h.Equal(1, ((IList)h.GetObj(rf1, "Warnings")!).Count, "invalid fw warning");

            File.WriteAllText(fwFile, "{}");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "no metadata");

            File.WriteAllText(fwFile, """{"metadata": {"properties": {"TargetFramework": " net10.0 "}}}""");
            h.Equal("net10.0", (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "single object metadata tfm");

            File.WriteAllText(fwFile, """{"metadata": [123, {}, {"properties": 1}, {"properties": {}}, {"properties": {"TargetFramework": 1}}, {"properties": {"TargetFramework": "  "}}]}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "no valid tfms in array");

            File.WriteAllText(fwFile, """{"metadata": [{"properties": {"TargetFramework": "net8.0"}}, {"properties": {"TargetFramework": "net10.0"}}]}""");
            var rf2 = h.New(reportType);
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, rf2), "multi tfm returns null");
            h.Equal(1, ((IList)h.GetObj(rf2, "Warnings")!).Count, "multi tfm warning");

            // 5. ResolveMetadataDestinations + ResolveBuildOutputDestinations
            var destFile = Path.Combine(tempDir, "dest.json");
            File.WriteAllText(destFile, "{ bad");
            var rd1 = h.New(reportType);
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, rd1)!).Count(), "bad metadata dest");
            h.Equal(1, ((IList)h.GetObj(rd1, "Warnings")!).Count, "bad metadata dest warning");
            var rd2 = h.New(reportType);
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, rd2)!).Count(), "bad build dest");
            h.Equal(1, ((IList)h.GetObj(rd2, "Warnings")!).Count, "bad build dest warning");

            File.WriteAllText(destFile, "{}");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "no metadata prop");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "no build prop");

            File.WriteAllText(destFile, """{"metadata": [1, {}, {"dest": 1}, {"dest": "  "}], "build": {"dest": "  "}}""");
            var defaultDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(1, defaultDest.Count, "default api dest fallback");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "blank build dest");

            File.WriteAllText(destFile, """{"metadata": [{"dest": "api-out"}], "build": {"dest": "_site"}}""");
            var explicitMetaDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(Path.GetFullPath("api-out", dotDocfxDir), explicitMetaDest[0], "explicit metadata dest");
            var explicitBuildDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(Path.GetFullPath("_site", dotDocfxDir), explicitBuildDest[0], "explicit build dest");

            // 6. EnumerateGeneratedMetadataFiles, IsInsideDirectory, PathsEqual, IsSafeGeneratedOutputDirectory, ContainsAuthoredOrSourceFiles, Rel
            var metaDir = Path.Combine(tempDir, "gen-meta");
            Directory.CreateDirectory(metaDir);
            File.WriteAllText(Path.Combine(metaDir, "a.yml"), "x");
            File.WriteAllText(Path.Combine(metaDir, ".manifest"), "x");
            File.WriteAllText(Path.Combine(metaDir, "api.manifest"), "x");
            h.Equal(3, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateGeneratedMetadataFiles", metaDir)!).Count(), "3 generated metadata files");

            h.True((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", metaDir, tempDir)!, "subdir is safe output dir");
            h.False((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", tempDir, tempDir)!, "repo root not safe output dir");
            h.False((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", Path.GetTempPath(), tempDir)!, "parent dir not safe output dir");

            var emptyDir = Path.Combine(tempDir, "empty-dir");
            Directory.CreateDirectory(emptyDir);
            h.False((bool)h.InvokeStatic(t, "ContainsAuthoredOrSourceFiles", emptyDir)!, "empty dir has no source files");
            h.True((bool)h.InvokeStatic(t, "ContainsAuthoredOrSourceFiles", apiDir)!, "api dir has md files");
            h.Equal("gen-meta/a.yml", (string)h.InvokeStatic(t, "Rel", tempDir, Path.Combine(metaDir, "a.yml"))!, "Rel normal");
            h.Equal("fallback", (string)h.InvokeStatic(t, "Rel", "", "fallback")!, "Rel catch fallback");

            // 7. DiscoverMarkdown + globbing + EnumerateFiles
            var mdRoot = Path.Combine(tempDir, "md-repo");
            var mdWs = Path.Combine(mdRoot, ".docfx");
            var docsDir = Path.Combine(mdWs, "docs");
            var subDir = Path.Combine(docsDir, "sub");
            var binDir = Path.Combine(docsDir, "bin");
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(binDir);
            File.WriteAllText(Path.Combine(docsDir, "guide.md"), "# guide");
            File.WriteAllText(Path.Combine(docsDir, "a1.md"), "# a1");
            File.WriteAllText(Path.Combine(subDir, "deep.md"), "# deep");
            File.WriteAllText(Path.Combine(subDir, "skip.md"), "# skip");
            File.WriteAllText(Path.Combine(binDir, "ignored.md"), "# bin");
            File.WriteAllText(Path.Combine(mdWs, "root.md"), "# root");

            // 7a. Invalid JSON -> warning + fallback to workspace scan (mdWs != mdRoot)
            var mdBadCfg = Path.Combine(mdWs, "bad.json");
            File.WriteAllText(mdBadCfg, "{ bad");
            var rmd1 = h.New(reportType);
            var fallbackFiles = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, mdBadCfg, mdWs, rmd1)!;
            h.Equal(1, ((IList)h.GetObj(rmd1, "Warnings")!).Count, "bad markdown config warning");
            h.Equal(5, fallbackFiles.Count, "workspace fallback skips bin/");

            // 7b. No build property at repo root -> DOCFX_MARKDOWN_DISCOVERY_SKIPPED warning
            var rootOnlyCfg = Path.Combine(mdRoot, "docfx.json");
            File.WriteAllText(rootOnlyCfg, "{}");
            var rmd2 = h.New(reportType);
            var rootSkipped = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, rootOnlyCfg, mdRoot, rmd2)!;
            h.Equal(0, rootSkipped.Count, "root fallback skipped");
            h.Equal(1, ((IList)h.GetObj(rmd2, "Warnings")!).Count, "root fallback warning");

            // 7c. Full configured build.content + build.overwrite covering string, object, src, files, exclude, wildcards, non-md, missing root
            var mdCfg = Path.Combine(mdWs, "docfx.json");
            File.WriteAllText(mdCfg, """
            {
              "build": {
                "content": [
                  "root.md",
                  {
                    "src": "docs",
                    "files": ["a?.md", "**/*.md", "sub/**", "*.yml", " ", "no-such-dir/nope.md", 99],
                    "exclude": ["**/skip.md"]
                  },
                  {
                    "src": "docs",
                    "files": "guide.md"
                  },
                  {
                    "files": 42
                  },
                  123
                ],
                "overwrite": {
                  "files": ["*.md"]
                }
              }
            }
            """);
            var rmd3 = h.New(reportType);
            var configured = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, mdCfg, mdWs, rmd3)!;
            h.Equal(4, configured.Count, "configured markdown count (excludes skip.md and bin/)");

            // 7c2. Missing overwrite property + trailing single '*' glob
            var partialCfg = Path.Combine(mdWs, "partial.json");
            File.WriteAllText(partialCfg, """{"build": {"content": [{"files": ["docs/*"]}]}}""");
            var partialFiles = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, partialCfg, mdWs, h.New(reportType))!;
            h.True(partialFiles.Count >= 2, "trailing wildcard matches docs/*");

            // 7d. Cover non-existent searchRoot with exactFile existing? No, if searchRoot doesn't exist exactFile inside it cannot exist unless pattern has no dir;
            // Cover EnumerateFiles error branches (non-existent dir + invalid pattern with NUL)
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateFiles", Path.Combine(tempDir, "nonexistent"), "*.md")!).Count(), "EnumerateFiles missing root");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateFiles", emptyDir, "bad\0pat")!).Count(), "EnumerateFiles bad pattern");
            // Cover ResolveGlobSearchRoot when GetDirectoryName is null/empty (root drive path like C:\)
            var rootPath = Path.GetPathRoot(tempDir)!;
            h.Equal(tempDir, (string)h.InvokeStatic(t, "ResolveGlobSearchRoot", tempDir, rootPath)!, "ResolveGlobSearchRoot drive root fallback");

            // TryDeleteDirectory is best effort: a missing directory is ignored, and so is a delete failure. On Windows an
            // exclusively locked file makes the delete fail; elsewhere the lock is advisory and the delete succeeds.
            if (t.GetMethod("TryDeleteDirectory") is not null)
            {
                h.InvokeStatic(t, "TryDeleteDirectory", Path.Combine(tempDir, "never-created"));
                var deletable = Path.Combine(tempDir, "deletable");
                Directory.CreateDirectory(deletable);
                h.InvokeStatic(t, "TryDeleteDirectory", deletable);
                h.False(Directory.Exists(deletable), "TryDeleteDirectory deletes the directory");
                var locked = Path.Combine(tempDir, "locked");
                Directory.CreateDirectory(locked);
                using (new FileStream(Path.Combine(locked, "held.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    h.InvokeStatic(t, "TryDeleteDirectory", locked);
                }
                h.True(OperatingSystem.IsWindows() == Directory.Exists(locked), "TryDeleteDirectory swallows a failed delete");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
