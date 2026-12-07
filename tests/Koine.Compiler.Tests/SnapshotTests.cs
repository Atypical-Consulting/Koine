using System.Text;

namespace Koine.Compiler.Tests;

public sealed class SnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("snapshot-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Verified => Path.Combine(_dir, "T.M.verified.txt");
    private string Received => Path.Combine(_dir, "T.M.received.txt");

    [Fact]
    public void Match_ignores_bom_and_crlf_and_removes_a_stale_received_file()
    {
        File.WriteAllText(Verified, "a\nb\n", new UTF8Encoding(true));
        File.WriteAllText(Received, "stale");

        Snapshot.Check("a\r\nb\r\n", Verified);

        File.Exists(Received).ShouldBeFalse();
    }

    [Fact]
    public void Mismatch_writes_received_and_fails_with_a_diff()
    {
        File.WriteAllText(Verified, "a\nb\nc\n", new UTF8Encoding(true));

        var ex = Should.Throw<Xunit.Sdk.XunitException>(() => Snapshot.Check("a\nX\nc\n", Verified));

        ex.Message.ShouldContain("- b");
        ex.Message.ShouldContain("+ X");
        File.ReadAllText(Received).ShouldBe("a\nX\nc\n");
        File.ReadAllText(Verified).ShouldBe("a\nb\nc\n");
    }

    [Fact]
    public void Missing_verified_file_fails_and_writes_received()
    {
        Should.Throw<Xunit.Sdk.XunitException>(() => Snapshot.Check("new", Verified)).Message.ShouldContain("missing");

        File.ReadAllText(Received).ShouldBe("new");
    }

    [Fact]
    public void Accept_mode_overwrites_the_verified_file()
    {
        File.WriteAllText(Verified, "old", new UTF8Encoding(true));

        Snapshot.Check("new", Verified, accept: true);

        File.ReadAllText(Verified).ShouldBe("new");
        File.Exists(Received).ShouldBeFalse();
    }
}
