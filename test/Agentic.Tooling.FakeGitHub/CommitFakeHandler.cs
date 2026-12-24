// Fake GitHub CLI handler for git-visual-commits trailer verification integration tests.
internal static class CommitFakeHandler
{
    private static readonly Dictionary<string, string> Answers = new(StringComparer.Ordinal)
    {
        ["user/12345"] = """{"login":"janedoe","type":"User"}""",
        ["user/223556219"] = """{"login":"Copilot","type":"Bot"}""",
        ["user/99999"] = """{"login":"otheruser","type":"User"}""",
        ["user/77777"] = """{"login":"migrated","type":"Mannequin"}""",
        ["users/janedoe"] = """{"login":"janedoe","type":"User","email":"jane@example.com"}""",
        ["users/a"] = """{"login":"a","type":"User","email":"ambiguous@example.com"}""",
        ["users/b"] = """{"login":"b","type":"User","email":"ambiguous@example.com"}""",
        ["users/mismatch"] = """{"login":"mismatch","type":"User","email":"different@example.com"}""",
        ["search/users?q=jane%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"janedoe"}]}""",
        ["search/users?q=mismatch%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"mismatch"}]}""",
        ["search/users?q=noreply%40anthropic.com%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=noreply%40freebuff.dev%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=ambiguous%40example.com%20in%3Aemail"] = """{"total_count":2,"items":[{"login":"a"},{"login":"b"}]}""",
    };

    public static int Run(string state, string[] args)
    {
        File.AppendAllText(Path.Combine(state, "gh-calls.log"), string.Join(' ', args) + Environment.NewLine);
        var resolver = Environment.GetEnvironmentVariable("COMMIT_TEST_RESOLVER");
        if (resolver == "failing")
        {
            Console.Error.WriteLine("gh: authentication required");
            return 1;
        }

        if (resolver == "slow")
        {
            Thread.Sleep(2200);
        }

        if (resolver == "hang")
        {
            Thread.Sleep(20000);
        }

        if (args is not ["api", "--method", "GET", var endpoint])
        {
            Console.Error.WriteLine($"unexpected gh call: {string.Join(' ', args)}");
            return 2;
        }

        if (Answers.TryGetValue(endpoint, out var answer))
        {
            Console.Out.WriteLine(answer);
            return 0;
        }

        Console.Error.WriteLine($"HTTP 404 Not Found for {endpoint}");
        return 1;
    }
}
