using Chatterbox;
using Chatterbox.Stt;
using Xunit;

namespace Chatterbox.Tests;

// What a user shares with a support log must not name their Linux
// account, or carry another program's command line (Codex audit C21).
public class LogPrivacyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-tests-" + Guid.NewGuid().ToString("N"));

    public LogPrivacyTests()
    {
        Directory.CreateDirectory(_dir);
        ErrorLog.ProfileOverride = "/home/alex";
        ErrorLog.PathOverride = Path.Combine(_dir, "error.log");
    }

    public void Dispose()
    {
        ErrorLog.ProfileOverride = null;
        ErrorLog.PathOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void TheHomeFolderIsWrittenAsATilde()
    {
        Assert.Equal("~", ErrorLog.RedactedProfile);
        Assert.Equal("~/.local/share/Chatterbox", ErrorLog.RedactPaths("/home/alex/.local/share/Chatterbox"));
        Assert.Equal("binary at ~", ErrorLog.RedactPaths("binary at /home/alex"));
        Assert.Equal("~/a and ~/b", ErrorLog.RedactPaths("/home/alex/a and /home/alex/b"));
        // Only a whole segment: another account whose name starts the same is left alone.
        Assert.Equal("/home/alexander/x", ErrorLog.RedactPaths("/home/alexander/x"));
        Assert.Equal("", ErrorLog.RedactPaths(null));
    }

    [Fact]
    public void ErrorLogEntriesAreRedacted()
    {
        ErrorLog.WriteNote("Test", "could not open /home/alex/Downloads/Chatterbox-1.8.0-linux-x64");
        var text = File.ReadAllText(ErrorLog.PathOverride!);
        Assert.Contains("~/Downloads/Chatterbox-1.8.0-linux-x64", text);
        Assert.DoesNotContain("/home/alex", text);
    }

    [Fact]
    public void StartupArgumentsKeepTheAppsFlagsAndCountTheRest()
    {
        Assert.Equal("(none)", BootLog.DescribeArgs(Array.Empty<string>()));
        var described = BootLog.DescribeArgs(new[]
        {
            "/home/alex/.local/share/Steam/ubuntu12_32/steam-launch-wrapper", "--", "/home/alex/.steam/proton", "waitforexitandrun",
            "--data-dir", "/home/alex/test-data", "--assume-vrchat-running", "--exit-with-vrchat", "token=secret",
        });
        Assert.Contains("(game command: steam-launch-wrapper)", described);
        Assert.Contains("--data-dir ~/test-data", described);
        Assert.Contains("--assume-vrchat-running", described);
        Assert.Contains("--exit-with-vrchat", described);
        Assert.Contains("(+4 other arguments, not logged)", described);
        Assert.DoesNotContain("secret", described);
        Assert.DoesNotContain("proton", described);
    }
}
