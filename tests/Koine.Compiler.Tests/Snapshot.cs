using System.Runtime.CompilerServices;
using System.Text;

namespace Koine.Compiler.Tests;

/// <summary>
/// In-house text snapshots (replaces Verify, see ADR 0030). A snapshot lives at
/// <c>&lt;directory next to the test source file&gt;/&lt;TestClass&gt;.&lt;TestMethod&gt;.verified.txt</c>
/// (UTF-8 with BOM, LF). A mismatch or missing file writes <c>.received.txt</c> beside it and fails with a diff;
/// set <c>KOINE_ACCEPT_SNAPSHOTS=1</c> to overwrite the verified file instead.
/// </summary>
internal static class Snapshot
{
    public static Task Match(
        string text,
        string? directory = null,
        [CallerFilePath] string sourceFile = "",
        [CallerMemberName] string method = "")
    {
        var cls = TestContext.Current.TestClass?.TestClassSimpleName ?? Path.GetFileNameWithoutExtension(sourceFile);
        var dir = Path.Combine(Path.GetDirectoryName(sourceFile)!, directory ?? "");
        Check(text, Path.Combine(dir, $"{cls}.{method}.verified.txt"),
            accept: Environment.GetEnvironmentVariable("KOINE_ACCEPT_SNAPSHOTS") == "1");
        return Task.CompletedTask;
    }

    internal static void Check(string text, string verifiedPath, bool accept = false)
    {
        var actual = text.Replace("\r\n", "\n");
        var receivedPath = verifiedPath.Replace(".verified.txt", ".received.txt");
        var utf8Bom = new UTF8Encoding(true);
        if (accept)
        {
            File.WriteAllText(verifiedPath, actual, utf8Bom);
            File.Delete(receivedPath);
            return;
        }

        // ReadAllText strips a UTF-8 BOM; CRLF is normalised so autocrlf checkouts still match.
        var expected = File.Exists(verifiedPath) ? File.ReadAllText(verifiedPath).Replace("\r\n", "\n") : null;
        if (expected == actual)
        {
            File.Delete(receivedPath);
            return;
        }

        File.WriteAllText(receivedPath, actual, utf8Bom);
        throw new Xunit.Sdk.XunitException(
            $"Snapshot {(expected is null ? "missing" : "mismatch")}: {verifiedPath}\n" +
            $"Received written to {receivedPath}; review it and re-run with KOINE_ACCEPT_SNAPSHOTS=1 to accept.\n" +
            Diff(expected ?? "", actual));
    }

    // ponytail: common-prefix/suffix diff (one hunk, 2 lines of context); upgrade to LCS if multi-hunk diffs get hard to read.
    private static string Diff(string expected, string actual)
    {
        string[] a = expected.Split('\n'), b = actual.Split('\n');
        var pre = 0;
        while (pre < a.Length && pre < b.Length && a[pre] == b[pre])
        {
            pre++;
        }

        var suf = 0;
        while (suf < a.Length - pre && suf < b.Length - pre && a[^(suf + 1)] == b[^(suf + 1)])
        {
            suf++;
        }

        var lines = new List<string>();
        for (var i = Math.Max(0, pre - 2); i < pre; i++)
        {
            lines.Add("  " + a[i]);
        }

        lines.AddRange(a[pre..^suf].Select(l => "- " + l));
        lines.AddRange(b[pre..^suf].Select(l => "+ " + l));
        for (var i = a.Length - suf; i < Math.Min(a.Length, a.Length - suf + 2); i++)
        {
            lines.Add("  " + a[i]);
        }

        return $"@@ line {pre + 1} @@\n" + string.Join("\n", lines.Take(40)) +
               (lines.Count > 40 ? $"\n... ({lines.Count - 40} more diff lines)" : "");
    }
}
