# Branch evidence

The requested scope is the full feature branch. Its merge-base with `main` is `c200000`, and `HEAD` is `c200003`. The working tree is clean. The following is the complete cumulative diff, with no omitted text hunks.

## History

```text
c200001 Alice <alice@example.test> ValidateSkillTemplates: cover missing placeholder
c200002 Bob <bob@example.test> OAuthCallbackHandler: handle denied consent
c200003 Alice <alice@example.test> README.md: refresh install steps
```

## Name-status inventory

```text
A test/ValidateSkillTemplatesTest.cs
M src/OAuthCallbackHandler.cs
M README.md
```

## Cumulative diff

```diff
diff --git a/test/ValidateSkillTemplatesTest.cs b/test/ValidateSkillTemplatesTest.cs
new file mode 100644
--- /dev/null
+++ b/test/ValidateSkillTemplatesTest.cs
@@ -0,0 +1,9 @@
+public class ValidateSkillTemplatesTest
+{
+    [Fact]
+    public void MissingPlaceholder_ShouldFail()
+    {
+        var result = ValidateSkillTemplates.Run("{ProjectName");
+        Assert.False(result.Success);
+    }
+}
diff --git a/src/OAuthCallbackHandler.cs b/src/OAuthCallbackHandler.cs
--- a/src/OAuthCallbackHandler.cs
+++ b/src/OAuthCallbackHandler.cs
@@ -12,2 +12,6 @@
     var code = query["code"];
+    if (query["error"] == "access_denied")
+    {
+        return Results.Redirect("/signin?denied=true");
+    }
     return await ExchangeAsync(code);
diff --git a/README.md b/README.md
--- a/README.md
+++ b/README.md
@@ -8,2 +8,2 @@
-dotnet tool install --global Demo.Cli --version 1.0.0
-demo init
+dnx Demo.Cli --yes -- init
+dnx Demo.Cli --yes -- doctor
```
