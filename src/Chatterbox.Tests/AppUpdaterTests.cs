using System.Net;
using System.Security.Cryptography;
using Chatterbox;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Chatterbox.Tests;

// The in-app updater against a fake GitHub: release parsing, the version
// gate, the signed manifest, the size and SHA-256 gates on the download,
// the binary swap, the backup kept until the new version's page connects,
// the rollback, and the cleanup the next start performs. No network, no
// real binary; temp paths only.
public class AppUpdaterTests : IDisposable
{
    private const string LatestUrl = "http://fake.invalid/latest";
    private const string FileUrl = "http://fake.invalid/Chatterbox-99.1.2-linux-x64";
    private const string ManifestUrl = FileUrl + ".manifest.json";
    private const string SigUrl = FileUrl + ".manifest.sig";

    // A publisher key of the tests' own; the app's real key is never used here.
    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string TestPublicPem = TestKey.ExportSubjectPublicKeyInfoPem();
    private static readonly string TestPrivatePem = TestKey.ExportPkcs8PrivateKeyPem();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _appDir;
    private readonly string _exe;
    private readonly string _marker;

    public AppUpdaterTests()
    {
        _appDir = Path.Combine(_dir, "app");
        Directory.CreateDirectory(_appDir);
        _exe = Path.Combine(_appDir, AppUpdater.ExeName);
        _marker = Path.Combine(_dir, "data", "update_applied.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ReleaseJson(string tag, string sha, long size, string assetName = "Chatterbox-99.1.2-linux-x64", bool signed = true)
    {
        var assets = new JArray(
            new JObject { ["name"] = "Source code (zip)", ["browser_download_url"] = "http://fake.invalid/src.zip", ["size"] = 5 },
            new JObject { ["name"] = assetName, ["browser_download_url"] = FileUrl, ["size"] = size });
        if (signed)
        {
            assets.Add(new JObject { ["name"] = assetName + ".manifest.json", ["browser_download_url"] = ManifestUrl, ["size"] = 300 });
            assets.Add(new JObject { ["name"] = assetName + ".manifest.sig", ["browser_download_url"] = SigUrl, ["size"] = 88 });
        }
        return new JObject
        {
            ["tag_name"] = tag,
            ["name"] = "Chatterbox " + tag.TrimStart('v') + " for Linux",
            ["html_url"] = "http://fake.invalid/releases/" + tag,
            ["body"] = "Live local captions for VRChat. Linux x64, one self-contained file. SHA-256: " + sha.ToUpperInvariant(),
            ["assets"] = assets,
        }.ToString();
    }

    // The manifest + signature routes for a release file with these bytes.
    private static void Sign(FakeHandler h, byte[] file, string version = "99.1.2", string platform = "linux-x64",
        string asset = "Chatterbox-99.1.2-linux-x64", string? key = null, string exe = "Chatterbox", byte[]? exeBytes = null)
    {
        exeBytes ??= file;
        var m = new ReleaseManifest("Chatterbox", platform, Version.Parse(version), asset, file.Length, Sha(file),
            exe, exeBytes.Length, Sha(exeBytes));
        var sig = ReleaseManifest.Sign(m.ToJson(), key ?? TestPrivatePem, out var bytes);
        h.Routes[ManifestUrl] = () => Bytes(bytes);
        h.Routes[SigUrl] = () => Text(sig);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Routes = new();
        public readonly List<string> Requested = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private AppUpdater Updater(FakeHandler handler, string? url = LatestUrl) =>
        new(new HttpClient(handler))
        {
            ReleaseUrl = url, ExePath = _exe, MarkerPath = _marker,
            PublicKeyPem = TestPublicPem, AllowInsecureForTests = true,
        };

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Bytes(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    // ── parsing ──

    [Theory]
    [InlineData("v1.6.1", "1.6.1")]
    [InlineData("1.6.1", "1.6.1")]
    [InlineData("V2.0", "2.0.0")]
    [InlineData("v1.7.0-beta.1", "1.7.0")]
    public void ParseVersion_ReadsTags(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), AppUpdater.ParseVersion(tag));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("release-2")]
    [InlineData("v1.x")]
    public void ParseVersion_RejectsNonVersions(string tag) =>
        Assert.Null(AppUpdater.ParseVersion(tag));

    [Fact]
    public void ParseRelease_PicksTheLinuxFileAndItsManifest()
    {
        var info = AppUpdater.ParseRelease(ReleaseJson("v99.1.2", new string('a', 64), 1234));
        Assert.Equal(new Version(99, 1, 2), info.Version);
        Assert.Equal("Chatterbox-99.1.2-linux-x64", info.AssetName);
        Assert.Equal(FileUrl, info.AssetUrl);
        Assert.Equal(ManifestUrl, info.ManifestUrl);
        Assert.Equal(SigUrl, info.SignatureUrl);
        Assert.Equal(1234, info.AssetSize);
        Assert.Equal("", info.Sha256);           // trusted only once the manifest is verified
        Assert.Equal("Chatterbox 99.1.2 for Linux", info.Title);
    }

    [Fact]
    public void ParseRelease_RefusesTheUnsignedShapeOfEarlierReleases()
    {
        // The v1.5.4 release on GitHub, as its API returned it (abridged):
        // a SHA-256 line in the notes, no signed manifest. 1.8.0 and later
        // install only signed releases.
        var json = new JObject
        {
            ["tag_name"] = "v1.5.4",
            ["name"] = "Chatterbox 1.5.4 for Linux",
            ["html_url"] = "https://github.com/example/Chatterbox-Linux/releases/tag/v1.5.4",
            ["body"] = "Live local speech-to-text captions for the VRChat chatbox. Linux x64, one self-contained file (chmod +x after download). SHA-256: FD71954F56D614BD4E0E375682446A3EAF2CAB8D595F5DF6A82A45045D7A6521",
            ["assets"] = new JArray(new JObject
            {
                ["name"] = "Chatterbox-1.5.4-linux-x64",
                ["browser_download_url"] = "https://github.com/example/Chatterbox-Linux/releases/download/v1.5.4/Chatterbox-1.5.4-linux-x64",
                ["size"] = 39698716,
            }),
        }.ToString();
        var ex = Assert.Throws<FormatException>(() => AppUpdater.ParseRelease(json));
        Assert.Contains("not signed", ex.Message);
    }

    [Fact]
    public void ParseRelease_NeverTakesTheManifestForTheProgram()
    {
        // The manifest and signature are listed first here; their names end
        // in more than "-linux-x64", so they are never picked as the file.
        var json = new JObject
        {
            ["tag_name"] = "v99.1.2",
            ["assets"] = new JArray(
                new JObject { ["name"] = "Chatterbox-99.1.2-linux-x64.manifest.json", ["browser_download_url"] = ManifestUrl, ["size"] = 300 },
                new JObject { ["name"] = "Chatterbox-99.1.2-linux-x64.manifest.sig", ["browser_download_url"] = SigUrl, ["size"] = 88 },
                new JObject { ["name"] = "Chatterbox-99.1.2-linux-x64", ["browser_download_url"] = FileUrl, ["size"] = 5 }),
        }.ToString();
        Assert.Equal(FileUrl, AppUpdater.ParseRelease(json).AssetUrl);
    }

    [Fact]
    public void ParseRelease_RefusesReleasesWithoutTheLinuxFile()
    {
        var ex = Assert.Throws<FormatException>(() =>
            AppUpdater.ParseRelease(ReleaseJson("v99.0.0", new string('b', 64), 1, assetName: "Chatterbox-99.0.0-win-x64.zip")));
        Assert.Contains("linux-x64", ex.Message);
    }

    // ── check ──

    [Fact]
    public async Task Check_ReportsANewerRelease()
    {
        var file = new byte[] { 1, 2, 3 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Error);
        Assert.NotNull(r.Update);
        Assert.Equal(new Version(99, 1, 2), r.Latest);
        Assert.Equal(Sha(file), r.Update!.Sha256);
        Assert.Equal(file.Length, r.Update.AssetSize);
    }

    [Fact]
    public async Task Check_RefusesAManifestSignedWithAnotherKey()
    {
        var file = new byte[] { 1, 2, 3 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Sign(handler, file, key: other.ExportPkcs8PrivateKeyPem());
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("not signed by", r.Error);
    }

    [Fact]
    public async Task Check_RefusesATamperedManifest()
    {
        var file = new byte[] { 1, 2, 3 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        var good = handler.Routes[ManifestUrl];
        handler.Routes[ManifestUrl] = () =>
        {
            var bytes = good().Content.ReadAsByteArrayAsync().Result;
            var text = System.Text.Encoding.UTF8.GetString(bytes).Replace(Sha(file), new string('0', 64));
            return Bytes(System.Text.Encoding.UTF8.GetBytes(text));
        };
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("not signed by", r.Error);
    }

    [Theory]
    [InlineData("98.0.0", "linux-x64", "Chatterbox-99.1.2-linux-x64", "Chatterbox", "signed manifest says")]   // an old build relabelled
    [InlineData("99.1.2", "win-x64", "Chatterbox-99.1.2-linux-x64", "Chatterbox", "not Linux")]
    [InlineData("99.1.2", "linux-x64", "Chatterbox-1.0.0-linux-x64", "Chatterbox", "different file")]
    [InlineData("99.1.2", "linux-x64", "Chatterbox-99.1.2-linux-x64", "Chatterbox.exe", "not Chatterbox")]
    public async Task Check_RefusesAManifestForSomethingElse(string version, string platform, string asset, string exe, string expected)
    {
        var file = new byte[] { 1, 2, 3 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file, version, platform, asset, exe: exe);
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains(expected, r.Error);
    }

    [Fact]
    public async Task Check_RefusesAManifestWhoseProgramIsNotTheFileItself()
    {
        // A Windows-style manifest (a zip holding the program) signed for
        // linux-x64: the Linux release has no package to unpack.
        var file = new byte[] { 1, 2, 3 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file, exeBytes: new byte[] { 9 });
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("packaged program", r.Error);
    }

    [Fact]
    public async Task Check_RefusesPlainHttpOutsideTests()
    {
        var file = new byte[] { 1 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        var updater = new AppUpdater(new HttpClient(handler)) { ReleaseUrl = LatestUrl, ExePath = _exe, MarkerPath = _marker, PublicKeyPem = TestPublicPem };
        var r = await updater.CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("HTTPS", r.Error);
    }

    [Fact]
    public async Task Check_AcceptsPlainHttpOnlyToThisMachine()
    {
        // A local test release (python3 -m http.server) still has to be signed.
        const string local = "http://127.0.0.1:8000/";
        var file = new byte[] { 1, 2 };
        var handler = new FakeHandler();
        var json = ReleaseJson("v99.1.2", Sha(file), file.Length).Replace("http://fake.invalid/", local);
        handler.Routes[local + "latest"] = () => Text(json);
        var m = new ReleaseManifest("Chatterbox", "linux-x64", new Version(99, 1, 2), "Chatterbox-99.1.2-linux-x64", file.Length, Sha(file),
            "Chatterbox", file.Length, Sha(file));
        var sig = ReleaseManifest.Sign(m.ToJson(), TestPrivatePem, out var bytes);
        handler.Routes[local + "Chatterbox-99.1.2-linux-x64.manifest.json"] = () => Bytes(bytes);
        handler.Routes[local + "Chatterbox-99.1.2-linux-x64.manifest.sig"] = () => Text(sig);
        var updater = new AppUpdater(new HttpClient(handler)) { ReleaseUrl = local + "latest", ExePath = _exe, MarkerPath = _marker, PublicKeyPem = TestPublicPem };
        var r = await updater.CheckAsync();
        Assert.Null(r.Error);
        Assert.NotNull(r.Update);
    }

    [Fact]
    public async Task Check_AnOlderOrEqualReleaseIsUpToDate()
    {
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v0.0.1", new string('c', 64), 1));
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Error);
        Assert.Null(r.Update);
        Assert.Equal(new Version(0, 0, 1), r.Latest);
    }

    [Fact]
    public async Task Check_NoReleaseYet_IsAPlainMessageNotAnException()
    {
        var r = await Updater(new FakeHandler()).CheckAsync();   // 404
        Assert.Null(r.Update);
        Assert.Contains("no release", r.Error);
        Assert.Contains("still private", r.Error);
    }

    [Fact]
    public async Task Check_UnconfiguredBuild_NeverRequests()
    {
        var handler = new FakeHandler();
        var r = await Updater(handler, url: null).CheckAsync();
        Assert.Empty(handler.Requested);
        Assert.Contains("no update source", r.Error);
    }

    [Fact]
    public void ThisBuild_HasAnUpdateSource()
    {
        // The csproj bakes <UpdateRepository> in; a release without it
        // could never update itself.
        Assert.Matches(@"^[\w.-]+/[\w.-]+$", AppUpdater.Repository);
        Assert.True(AppUpdater.IsConfigured);
        Assert.StartsWith("https://api.github.com/repos/", AppUpdater.DefaultReleaseUrl);
        Assert.EndsWith("/releases/latest", AppUpdater.DefaultReleaseUrl);
    }

    // ── download + stage ──

    [Fact]
    public async Task Download_VerifiesAndStagesTheBinary()
    {
        var fileBytes = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 9, 9 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(fileBytes), fileBytes.Length));
        Sign(handler, fileBytes);
        handler.Routes[FileUrl] = () => Bytes(fileBytes);
        var updater = Updater(handler);
        var check = await updater.CheckAsync();

        long lastGot = -1, lastTotal = -1;
        var (staged, error) = await updater.DownloadAsync(check.Update!, (got, total) => { lastGot = got; lastTotal = total; });
        Assert.Null(error);
        Assert.Equal(Path.Combine(_appDir, "Chatterbox.new"), staged);
        Assert.Equal(fileBytes, File.ReadAllBytes(staged!));
        Assert.Equal(fileBytes.Length, lastGot);
        Assert.Equal(fileBytes.Length, lastTotal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data", "updates")));   // no .partial left
        if (OperatingSystem.IsLinux())
            Assert.True(File.GetUnixFileMode(staged!).HasFlag(UnixFileMode.UserExecute | UnixFileMode.OtherExecute));
    }

    [Fact]
    public async Task Download_RefusesAHashMismatch()
    {
        var file = new byte[] { 1 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        handler.Routes[FileUrl] = () => Bytes(new byte[] { 2 });   // same size, other bytes
        var updater = Updater(handler);
        var check = await updater.CheckAsync();

        var (staged, error) = await updater.DownloadAsync(check.Update!, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("SHA-256", error);
        Assert.False(File.Exists(Path.Combine(_appDir, "Chatterbox.new")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data", "updates")));
    }

    [Fact]
    public async Task Download_RefusesASizeMismatch()
    {
        var file = new byte[] { 1, 2 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        handler.Routes[FileUrl] = () => Bytes(new byte[] { 1 });   // cut short
        var updater = Updater(handler);
        var check = await updater.CheckAsync();

        var (staged, error) = await updater.DownloadAsync(check.Update!, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("size mismatch", error);
        Assert.False(File.Exists(Path.Combine(_appDir, "Chatterbox.new")));
    }

    [Fact]
    public async Task Download_StopsAtTheSignedSize()
    {
        var file = new byte[] { 1 };
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(file), file.Length));
        Sign(handler, file);
        handler.Routes[FileUrl] = () => Bytes(file.Concat(new byte[100_000]).ToArray());
        var updater = Updater(handler);
        var check = await updater.CheckAsync();
        var (staged, error) = await updater.DownloadAsync(check.Update!, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("larger than the signed size", error);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data", "updates")));
    }

    [Fact]
    public async Task Download_RefusesAnUpdateThatWasNeverVerified()
    {
        var info = new UpdateInfo(new Version(99, 1, 2), "v99.1.2", "x", "", "", "Chatterbox-99.1.2-linux-x64", FileUrl, 0, "");
        var (staged, error) = await Updater(new FakeHandler()).DownloadAsync(info, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("signed manifest", error);
    }

    // ── prepare, the helper's swap, and the next start ──

    // A stand-in binary that records how it was started: the helper
    // exec's it under the real name after the swap.
    private static string RecordingScript(string tag) =>
        "#!/bin/sh\nprintf '%s|%s\\n' \"" + tag + "\" \"$*\" >> \"$0.ran\"\n";

    private static void WriteScript(string path, string tag)
    {
        File.WriteAllText(path, RecordingScript(tag));
        if (!OperatingSystem.IsWindows())   // a Linux build; the guard keeps the platform analyzer quiet
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Runs the real helper (/bin/sh) and waits for it; the pid it waits
    // for belongs to a short sleep, so the swap must come after that.
    private static TimeSpan RunHelper(string exe, bool relaunch, params string[] relaunchArgs) =>
        RunHelper(exe, relaunch, null, true, relaunchArgs);

    private static TimeSpan RunHelper(string exe, bool relaunch, string? source, bool backup, params string[] relaunchArgs)
    {
        using var stand_in = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "sleep 0.7" }, UseShellExecute = false,
        })!;
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        using var helper = System.Diagnostics.Process.Start(AppUpdater.SwapHelper(exe, stand_in.Id, relaunch, relaunchArgs, source, backup))!;
        Assert.True(helper.WaitForExit(30_000), "the helper did not finish");
        Assert.Equal(0, helper.ExitCode);
        stand_in.WaitForExit();
        return t0.Elapsed;
    }

    [Fact]
    public void PrepareSwap_StagesWithoutTouchingTheRunningBinary()
    {
        var oldBytes = new byte[] { 1, 1, 1 };
        var newBytes = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(_exe, oldBytes);
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, newBytes);
        var updater = Updater(new FakeHandler());

        Assert.Null(updater.PendingSwap);
        Assert.Null(updater.PrepareSwap(staged, new Version(99, 1, 2), Sha(newBytes)));
        // Nothing moved: the process that runs _exe keeps reading its own
        // file until it has exited (see the note in AppUpdater).
        Assert.Equal(oldBytes, File.ReadAllBytes(_exe));
        Assert.Equal(newBytes, File.ReadAllBytes(staged));
        Assert.False(File.Exists(_exe + ".old"));
        Assert.Equal(staged, updater.PendingSwap);
        Assert.True(File.Exists(_marker));
        var marker = JObject.Parse(File.ReadAllText(_marker));
        Assert.Equal(AppUpdater.CurrentVersion.ToString(3), marker["from"]?.ToString());
        Assert.Equal("99.1.2", marker["to"]?.ToString());
    }

    [Fact]
    public void TheHelperSwapsAfterTheProcessIsGoneAndStartsTheNewBinary()
    {
        if (!OperatingSystem.IsLinux()) return;
        WriteScript(_exe, "old");
        WriteScript(_exe + ".new", "new");
        var updater = Updater(new FakeHandler());
        Assert.Null(updater.PrepareSwap(_exe + ".new", new Version(99, 1, 2), Sha(File.ReadAllBytes(_exe + ".new"))));

        var elapsed = RunHelper(_exe, relaunch: true, "--after", "4242", "--data-dir", "/tmp/x y");

        Assert.True(elapsed >= TimeSpan.FromMilliseconds(600), $"the helper swapped before the process was gone ({elapsed.TotalMilliseconds:F0} ms)");
        Assert.Equal(RecordingScript("new"), File.ReadAllText(_exe));          // the new file under the real name
        Assert.Equal(RecordingScript("old"), File.ReadAllText(_exe + ".old")); // the old one aside
        Assert.False(File.Exists(_exe + ".new"));
        Assert.True(File.GetUnixFileMode(_exe).HasFlag(UnixFileMode.UserExecute));
        // The new binary ran, under the real name, with the forwarded arguments intact.
        Assert.Equal("new|--after 4242 --data-dir /tmp/x y\n", File.ReadAllText(_exe + ".ran"));

        // The "next start" (same test build, so the version doesn't match 99.1.2).
        var note = updater.FinishPendingUpdate();
        Assert.Contains("99.1.2", note);
        Assert.False(File.Exists(_exe + ".old"));
        Assert.False(File.Exists(_marker));
        Assert.Null(updater.FinishPendingUpdate());   // nothing twice
    }

    [Fact]
    public void TheHelperWithoutARelaunchOnlySwaps()
    {
        if (!OperatingSystem.IsLinux()) return;
        // Not the app-grid folder: a download run from ~/Downloads updates
        // itself in place too (--update from a terminal: no relaunch).
        var elsewhere = Path.Combine(_dir, "Downloads", "Chatterbox-1.0.0-linux-x64");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        WriteScript(elsewhere, "old");
        WriteScript(elsewhere + ".new", "new");
        var updater = new AppUpdater(new HttpClient(new FakeHandler())) { ReleaseUrl = LatestUrl, ExePath = elsewhere, MarkerPath = _marker };
        Assert.Null(updater.PrepareSwap(elsewhere + ".new", new Version(99, 0, 0), Sha(File.ReadAllBytes(elsewhere + ".new"))));

        RunHelper(elsewhere, relaunch: false);

        Assert.Equal(RecordingScript("new"), File.ReadAllText(elsewhere));
        Assert.False(File.Exists(elsewhere + ".ran"));      // nothing was started
        Assert.False(File.Exists(_exe));                    // the app-grid path was never touched
        Assert.NotNull(updater.FinishPendingUpdate());
        Assert.False(File.Exists(elsewhere + ".old"));
    }

    [Fact]
    public void TheHelperWithNothingStagedJustRestartsTheApp()
    {
        if (!OperatingSystem.IsLinux()) return;
        // A plain restart (GPU activation) goes through the same path
        // when nothing is staged: no swap, the binary runs as it is.
        WriteScript(_exe, "same");
        RunHelper(_exe, relaunch: true, "--after", "1");
        Assert.Equal(RecordingScript("same"), File.ReadAllText(_exe));
        Assert.False(File.Exists(_exe + ".old"));
        Assert.Equal("same|--after 1\n", File.ReadAllText(_exe + ".ran"));
    }

    [Fact]
    public void TheHelperIsAShellWithPathsAsParametersNotScriptText()
    {
        var psi = AppUpdater.SwapHelper("/home/u/it's here/Chatterbox", 123, relaunch: true, new[] { "--after", "123" });
        Assert.Equal("/bin/sh", psi.FileName);
        Assert.Equal("-c", psi.ArgumentList[0]);
        Assert.Equal(AppUpdater.SwapScript, psi.ArgumentList[1]);
        Assert.DoesNotContain("Chatterbox", AppUpdater.SwapScript);       // no path is ever interpolated
        Assert.Equal(new[] { "/home/u/it's here/Chatterbox", "123", "1", "/home/u/it's here/Chatterbox.new", "1", "--after", "123" }, psi.ArgumentList.Skip(3));
        Assert.Equal(Path.GetDirectoryName("/home/u/it's here/Chatterbox"), psi.WorkingDirectory);   // the binary's own folder, spelled the host's way
        Assert.Equal("0", AppUpdater.SwapHelper("/x/Chatterbox", 1, relaunch: false, Array.Empty<string>()).ArgumentList[5]);
    }

    [Fact]
    public void PrepareSwap_RefusesAStagedFileThatChangedAfterVerification()
    {
        File.WriteAllBytes(_exe, new byte[] { 1 });
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, new byte[] { 6, 6 });
        var updater = Updater(new FakeHandler());
        Assert.Contains("changed", updater.PrepareSwap(staged, new Version(99, 1, 2), Sha(new byte[] { 2, 2 })));
        Assert.Contains("changed", updater.PrepareSwap(staged, new Version(99, 1, 2)));   // nothing verified in this process
        Assert.Null(updater.PendingSwap);
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void TheHelperRecoversFromAnEarlierInterruptedSwap()
    {
        if (!OperatingSystem.IsLinux()) return;
        // An older helper moved the binary aside and never put the new one
        // in place: only the backup is left.
        WriteScript(_exe + ".old", "old");
        WriteScript(_exe + ".new", "new");
        RunHelper(_exe, relaunch: false);
        Assert.Equal(RecordingScript("new"), File.ReadAllText(_exe));
        Assert.Equal(RecordingScript("old"), File.ReadAllText(_exe + ".old"));
    }

    [Fact]
    public void TheHelperNeverReplacesTheBinaryOfAProcessThatIsStillRunning()
    {
        if (!OperatingSystem.IsLinux()) return;
        WriteScript(_exe, "old");
        WriteScript(_exe + ".new", "new");
        // The script gives up after 300 polls; a test cannot wait a minute,
        // so the same script runs with a shorter budget.
        var quick = AppUpdater.SwapScript.Replace("-lt 300", "-lt 3");
        Assert.NotEqual(AppUpdater.SwapScript, quick);
        using var alive = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "sleep 30" }, UseShellExecute = false,
        })!;
        try
        {
            var psi = AppUpdater.SwapHelper(_exe, alive.Id, relaunch: true, Array.Empty<string>());
            psi.ArgumentList[1] = quick;
            using var helper = System.Diagnostics.Process.Start(psi)!;
            Assert.True(helper.WaitForExit(30_000));
            Assert.Equal(1, helper.ExitCode);
            Assert.Equal(RecordingScript("old"), File.ReadAllText(_exe));   // untouched
            Assert.True(File.Exists(_exe + ".new"));
            Assert.False(File.Exists(_exe + ".ran"));                       // and nothing started
        }
        finally { try { alive.Kill(); } catch { } }
    }

    [Fact]
    public void TheHelperRollsBackFromTheBackup()
    {
        if (!OperatingSystem.IsLinux()) return;
        WriteScript(_exe, "new");
        WriteScript(_exe + ".old", "old");
        RunHelper(_exe, relaunch: true, _exe + ".old", backup: false, "--after", "7");
        Assert.Equal(RecordingScript("old"), File.ReadAllText(_exe));
        Assert.False(File.Exists(_exe + ".old"));            // the failed version is not kept
        Assert.Equal("old|--after 7\n", File.ReadAllText(_exe + ".ran"));
    }

    // The version under test is CurrentVersion: write a marker as an
    // update to it would, then walk the starts.
    private void MarkUpdatedToThisVersion()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_marker)!);
        File.WriteAllText(_marker, new JObject { ["from"] = "1.0.0", ["to"] = AppUpdater.CurrentVersion.ToString(3), ["boots"] = 0 }.ToString());
        File.WriteAllBytes(_exe, new byte[] { 2 });
        File.WriteAllBytes(_exe + ".old", new byte[] { 1 });
    }

    [Fact]
    public void TheBackupStaysUntilTheNewVersionReachesItsPage()
    {
        MarkUpdatedToThisVersion();
        var updater = Updater(new FakeHandler());
        Assert.Contains("updated from 1.0.0", updater.FinishPendingUpdate());
        Assert.True(File.Exists(_exe + ".old"));     // not yet confirmed
        Assert.False(updater.ShouldRollBack());
        updater.CommitUpdate();                      // the page connected
        Assert.False(File.Exists(_exe + ".old"));
        Assert.False(File.Exists(_marker));
        Assert.Null(updater.FinishPendingUpdate());
    }

    [Fact]
    public void ANewVersionThatNeverReachesItsPageIsRolledBack()
    {
        MarkUpdatedToThisVersion();
        var updater = Updater(new FakeHandler());
        for (int start = 1; start <= AppUpdater.RollbackAfterBoots; start++)
        {
            updater.FinishPendingUpdate();
            Assert.False(updater.ShouldRollBack());  // give it a fair chance first
        }
        updater.FinishPendingUpdate();
        Assert.True(updater.ShouldRollBack());
        // StartRollback marks the marker; what the restored old version reads.
        var marker = JObject.Parse(File.ReadAllText(_marker));
        marker["rolledBack"] = true;
        File.WriteAllText(_marker, marker.ToString());
        var note = updater.FinishPendingUpdate();
        Assert.Contains("put back", note);
        Assert.Contains(AppUpdater.CurrentVersion.ToString(3), note);
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void PrepareSwap_WithoutAStagedFile_LeavesTheBinaryAlone()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        var updater = Updater(new FakeHandler());
        var error = updater.PrepareSwap(_exe + ".new", new Version(99, 0, 0));
        Assert.NotNull(error);
        Assert.Null(updater.PendingSwap);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(_exe));
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void PrepareSwap_RefusesAFileThatIsNotBesideTheBinary()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        var stray = Path.Combine(_dir, "Chatterbox.new");       // the data folder, not the app folder
        File.WriteAllBytes(stray, new byte[] { 8 });
        var updater = Updater(new FakeHandler());
        Assert.Contains("beside", updater.PrepareSwap(stray, new Version(99, 0, 0)));
        Assert.Null(updater.PendingSwap);
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void NextStart_RemovesAnAbandonedDownloadToo()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        File.WriteAllBytes(_exe + ".new", new byte[] { 8 });   // downloaded, never applied
        var updater = Updater(new FakeHandler());
        Assert.Null(updater.FinishPendingUpdate());            // no marker: nothing to report
        Assert.False(File.Exists(_exe + ".new"));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(_exe));
    }
}
