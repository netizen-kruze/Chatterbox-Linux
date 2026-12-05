using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Chatterbox.Stt;
using Xunit;

namespace Chatterbox.Tests;

// Downloads and pack installs (Codex audit C3, C11, C12): bounded bodies,
// checked resumes, deadlines, staged all-or-nothing installs, file-by-file
// inspection, and which Whisper file may be loaded. No real network: a fake
// handler answers every request.
public class PackDownloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-packdl-" + Guid.NewGuid().ToString("N"));

    public PackDownloadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SttDownload.IdleTimeoutOverrideMs = 0;
        SttDownload.HeaderTimeoutOverrideMs = 0;
        SttNativePack.TestHandler = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] Bytes(int n, int seed = 1)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    // Answers each request with what the test says, and remembers them.
    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new();
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;
        public FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) => _answer = answer;
        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = (r, _) => Task.FromResult(answer(r));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return _answer(request, ct);
        }
    }

    private static HttpResponseMessage Full(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage Partial(byte[] whole, long from, long? announcedFrom = null)
    {
        var rest = whole[(int)from..];
        var r = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(rest) };
        long start = announcedFrom ?? from;
        r.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + rest.Length - 1, whole.Length);
        return r;
    }

    // ── the copier and the shared download path (C12) ──────────────

    [Fact]
    public async Task ABodyLongerThanAllowedIsRefusedBeforeTheExcessIsWritten()
    {
        using var source = new MemoryStream(Bytes(100));
        using var target = new MemoryStream();
        using var sha = SHA256.Create();
        await Assert.ThrowsAsync<InvalidDataException>(() => SttDownload.CopyAsync(source, target, sha, _ => { }, default, maxBytes: 50));
        Assert.True(target.Length <= 50);
    }

    [Fact]
    public async Task ABodyOfExactlyTheAllowedSizeIsAccepted()
    {
        var data = Bytes(64);
        using var source = new MemoryStream(data);
        using var target = new MemoryStream();
        using var sha = SHA256.Create();
        Assert.Equal(64, await SttDownload.CopyAsync(source, target, sha, _ => { }, default, maxBytes: 64));
        Assert.Equal(Hex(data), Convert.ToHexString(sha.Hash!).ToLowerInvariant());
    }

    private sealed class NeverStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AStalledTransferFailsAfterTheIdleTimeout()
    {
        SttDownload.IdleTimeoutOverrideMs = 200;
        using var target = new MemoryStream();
        using var sha = SHA256.Create();
        await Assert.ThrowsAsync<TimeoutException>(() => SttDownload.CopyAsync(new NeverStream(), target, sha, _ => { }, default));
    }

    [Fact]
    public async Task AServerThatNeverAnswersFailsAfterTheHeaderDeadline()
    {
        SttDownload.HeaderTimeoutOverrideMs = 200;
        var handler = new FakeHandler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Full(Array.Empty<byte>()); });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<TimeoutException>(() => SttDownload.GetForHeadersAsync(http, "https://example.invalid/x", default));
    }

    [Fact]
    public async Task AResumeContinuesOnlyFromTheExactOffset()
    {
        var whole = Bytes(300);
        var path = Path.Combine(_dir, "file.download");
        File.WriteAllBytes(path, whole[..100]);
        var handler = new FakeHandler(r => r.Headers.Range != null ? Partial(whole, 100) : Full(whole));
        using var http = new HttpClient(handler);
        using var sha = SHA256.Create();
        long got = await SttDownload.ResumableDownloadAsync(http, "https://example.invalid/x", path, whole.Length, sha, _ => { }, default);
        Assert.Equal(300, got);
        Assert.Single(handler.Requests);
        Assert.Equal(Hex(whole), Convert.ToHexString(sha.Hash!).ToLowerInvariant());
        Assert.Equal(whole, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ARangeThatStartsElsewhereRestartsTheDownloadInsteadOfSplicing()
    {
        var whole = Bytes(300, seed: 7);
        var path = Path.Combine(_dir, "file.download");
        File.WriteAllBytes(path, Bytes(100, seed: 99));   // stale bytes from another source
        // The server claims a 206 but answers from byte 0.
        var handler = new FakeHandler(r => r.Headers.Range != null ? Partial(whole, 0) : Full(whole));
        using var http = new HttpClient(handler);
        using var sha = SHA256.Create();
        long got = await SttDownload.ResumableDownloadAsync(http, "https://example.invalid/x", path, whole.Length, sha, _ => { }, default);
        Assert.Equal(300, got);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(handler.Requests[1].Headers.Range);
        Assert.Equal(whole, File.ReadAllBytes(path));
        Assert.Equal(Hex(whole), Convert.ToHexString(sha.Hash!).ToLowerInvariant());
    }

    [Fact]
    public void ARangeIsJudgedByItsStartAndTheWholeLength()
    {
        var whole = Bytes(300);
        Assert.True(SttDownload.RangeContinues(Partial(whole, 100), 100, 300));
        Assert.False(SttDownload.RangeContinues(Partial(whole, 100, announcedFrom: 50), 100, 300));
        var wrongTotal = Partial(whole, 100);
        wrongTotal.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 299, 400);
        Assert.False(SttDownload.RangeContinues(wrongTotal, 100, 300));
        var noRange = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(whole) };
        Assert.False(SttDownload.RangeContinues(noRange, 100, 300));
    }

    [Fact]
    public async Task AnAnswerAnnouncingMoreThanTheFileCanBeIsRefusedUpFront()
    {
        var path = Path.Combine(_dir, "file.download");
        var handler = new FakeHandler(_ => Full(Bytes(500)));
        using var http = new HttpClient(handler);
        using var sha = SHA256.Create();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SttDownload.ResumableDownloadAsync(http, "https://example.invalid/x", path, 300, sha, _ => { }, default));
        Assert.True(!File.Exists(path) || new FileInfo(path).Length == 0);
    }

    [Fact]
    public async Task APlainDownloadIsCappedToo()
    {
        var path = Path.Combine(_dir, "installer.exe");
        var handler = new FakeHandler(_ => Full(Bytes(500)));
        using var http = new HttpClient(handler);
        using var sha = SHA256.Create();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SttDownload.DownloadToFileAsync(http, "https://example.invalid/x", path, 200, sha, _ => { }, default));
        Assert.True(!File.Exists(path) || new FileInfo(path).Length <= 200);
    }

    [Fact]
    public void StagingNamesComeFromTheAppNotFromTheServer()
    {
        var a = SttDownload.NewStagingPath(_dir, "update", ".zip");
        var b = SttDownload.NewStagingPath(_dir, "update", ".zip");
        Assert.NotEqual(a, b);
        Assert.Equal(_dir, Path.GetDirectoryName(a));
        Assert.Matches(@"^update-[0-9a-f]{32}\.zip$", Path.GetFileName(a));
    }

    [Fact]
    public void AnOrdinaryFileIsNotTakenForALink() =>
        SttDownload.RejectReparsePoint(Path.Combine(_dir, "nothing-here-yet.bin"));

    // ── staged, all-or-nothing installs (C11) ──────────────────────

    private string Zip(params (string Entry, byte[] Data)[] entries)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, data) in entries)
        {
            using var s = zip.CreateEntry(entry).Open();
            s.Write(data);
        }
        return path;
    }

    [Fact]
    public void AGenerationIsExtractedVerifiedAndMovedIntoPlaceTogether()
    {
        var a = Bytes(1000, 1); var b = Bytes(2000, 2);
        var zip = Zip(("p/a.so", a), ("p/sub/b.so", b));
        var live = Path.Combine(_dir, "live");
        Directory.CreateDirectory(live);
        File.WriteAllText(Path.Combine(live, "a.so"), "previous generation");
        var pins = new[]
        {
            ("p/a.so", new PackStaging.PinnedFile("a.so", Path.Combine(live, "a.so"), a.Length, Hex(a))),
            ("p/sub/b.so", new PackStaging.PinnedFile("sub/b.so", Path.Combine(live, "sub", "b.so"), b.Length, Hex(b))),
        };
        var staging = PackStaging.StagingDir(_dir, "test-pack");
        var generation = new List<(string, string)>();
        Assert.Null(PackStaging.ExtractVerified(zip, pins, staging, live, generation, default));
        // Nothing reaches the live folder before the commit.
        Assert.Equal("previous generation", File.ReadAllText(Path.Combine(live, "a.so")));
        Assert.False(File.Exists(Path.Combine(live, "sub", "b.so")));

        PackStaging.Commit(generation);
        Assert.Equal(a, File.ReadAllBytes(Path.Combine(live, "a.so")));
        Assert.Equal(b, File.ReadAllBytes(Path.Combine(live, "sub", "b.so")));
        Assert.Empty(Directory.EnumerateFiles(live, "*" + PackStaging.AsideSuffix, SearchOption.AllDirectories));
        Assert.True(PackStaging.Inspect("t", "Test", pins.Select(p => p.Item2), hash: true).Complete);
    }

    [Fact]
    public void AFailedCommitPutsThePreviousGenerationBack()
    {
        var live = Path.Combine(_dir, "live");
        Directory.CreateDirectory(live);
        var oldA = Path.Combine(live, "a.so");
        File.WriteAllText(oldA, "old a");
        var stagedA = Path.Combine(_dir, "staged-a");
        var stagedB = Path.Combine(_dir, "staged-b");
        File.WriteAllText(stagedA, "new a");
        File.WriteAllText(stagedB, "new b");
        // b's destination is a folder: its move fails after a's succeeded.
        var blocked = Path.Combine(live, "b.so");
        Directory.CreateDirectory(blocked);

        Assert.ThrowsAny<IOException>(() => PackStaging.Commit(new[] { (stagedA, oldA), (stagedB, blocked) }));
        Assert.Equal("old a", File.ReadAllText(oldA));
        Assert.Empty(Directory.EnumerateFiles(live, "*" + PackStaging.AsideSuffix));
    }

    [Fact]
    public void ACommitWithAMissingStagedFileChangesNothing()
    {
        var live = Path.Combine(_dir, "live");
        Directory.CreateDirectory(live);
        var oldA = Path.Combine(live, "a.so");
        File.WriteAllText(oldA, "old a");
        var stagedA = Path.Combine(_dir, "staged-a");
        File.WriteAllText(stagedA, "new a");
        Assert.Throws<IOException>(() => PackStaging.Commit(new[] { (stagedA, oldA), (Path.Combine(_dir, "gone"), Path.Combine(live, "b.so")) }));
        Assert.Equal("old a", File.ReadAllText(oldA));
        Assert.True(File.Exists(stagedA));
    }

    [Fact]
    public void AnEntryOfTheWrongSizeOrHashIsRefusedAndNothingIsStagedForIt()
    {
        var a = Bytes(1000);
        var zip = Zip(("a.so", a));
        var final = Path.Combine(_dir, "live", "a.so");
        var staging = PackStaging.StagingDir(_dir, "p");
        var gen = new List<(string, string)>();

        var wrongSize = new[] { ("a.so", new PackStaging.PinnedFile("a.so", final, 999, Hex(a))) };
        Assert.Contains("wrong size", PackStaging.ExtractVerified(zip, wrongSize, staging, _dir, gen, default));

        var wrongHash = new[] { ("a.so", new PackStaging.PinnedFile("a.so", final, a.Length, new string('0', 64))) };
        Assert.Contains("failed verification", PackStaging.ExtractVerified(zip, wrongHash, staging, _dir, gen, default));

        var absent = new[] { ("b.so", new PackStaging.PinnedFile("b.so", final, a.Length, Hex(a))) };
        Assert.Contains("missing from the package", PackStaging.ExtractVerified(zip, absent, staging, _dir, gen, default));

        Assert.Empty(gen);
        Assert.False(File.Exists(final));
        Assert.Empty(Directory.Exists(staging) ? Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories) : Array.Empty<string>());
    }

    [Fact]
    public void InspectionNamesEveryBrokenMember()
    {
        var ok = Bytes(100, 1); var shortOne = Bytes(100, 2); var changed = Bytes(100, 3);
        File.WriteAllBytes(Path.Combine(_dir, "ok.so"), ok);
        File.WriteAllBytes(Path.Combine(_dir, "short.so"), shortOne[..50]);
        File.WriteAllBytes(Path.Combine(_dir, "changed.so"), Bytes(100, 4));
        var pins = new[]
        {
            new PackStaging.PinnedFile("ok.so", Path.Combine(_dir, "ok.so"), 100, Hex(ok)),
            new PackStaging.PinnedFile("short.so", Path.Combine(_dir, "short.so"), 100, Hex(shortOne)),
            new PackStaging.PinnedFile("changed.so", Path.Combine(_dir, "changed.so"), 100, Hex(changed)),
            new PackStaging.PinnedFile("gone.so", Path.Combine(_dir, "gone.so"), 100, Hex(ok)),
        };
        var report = PackStaging.Inspect("p", "Pack", pins, hash: true);
        Assert.True(report.AnyPresent);
        Assert.False(report.Complete);
        Assert.Equal(new[] { PackFileState.Ok, PackFileState.WrongSize, PackFileState.HashMismatch, PackFileState.Missing },
            report.Files.Select(f => f.State).ToArray());
        Assert.Equal(new[] { "Pack (short.so: wrong size)", "Pack (changed.so: hash mismatch)", "Pack (gone.so: missing)" },
            report.ProblemLines.ToArray());
        // Without hashing, a same-size change passes (the cheap UI check).
        Assert.Equal(PackFileState.Ok, PackStaging.Inspect("p", "Pack", pins, hash: false).Files[2].State);

        var absent = PackStaging.Inspect("p", "Pack", new[] { pins[3] }, hash: true);
        Assert.False(absent.AnyPresent);
    }

    [Fact]
    public void SweepClearsSetAsideCopiesOnly()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "runtimes", "x")).FullName;
        File.WriteAllText(Path.Combine(sub, "a.so" + PackStaging.AsideSuffix), "old");
        File.WriteAllText(Path.Combine(sub, "a.so"), "live");
        PackStaging.Sweep(_dir);
        Assert.False(File.Exists(Path.Combine(sub, "a.so" + PackStaging.AsideSuffix)));
        Assert.True(File.Exists(Path.Combine(sub, "a.so")));
    }

    // A translation-style pack end to end, against a fake package host.
    private (SttNativePack Pack, byte[] Package, byte[] A, byte[] B) TestPack(string root, int seed = 1)
    {
        var a = Bytes(1500, seed); var b = Bytes(2500, seed + 1);
        var zipPath = Zip(("native/v1/a.so", a), ("native/v2/b.so", b));
        var package = File.ReadAllBytes(zipPath);
        var pack = new SttNativePack("test-pack", "Test pack", "MIT", "test", "https://example.invalid/test.nupkg",
            package.Length, Hex(package), "native/", new SttNativePack.PackFile[]
            {
                new("v1", "a.so", a.Length, Hex(a)),
                new("v2", "b.so", b.Length, Hex(b)),
            }).WithRoot(root, _dir);
        return (pack, package, a, b);
    }

    [Fact]
    public async Task ANativePackInstallsWholeAndAFailedRepairKeepsTheGoodBuild()
    {
        var root = Path.Combine(_dir, "native-root");
        var (pack, package, a, _) = TestPack(root);
        SttNativePack.TestHandler = new FakeHandler(_ => Full(package));
        var (ok, error) = await pack.DownloadAsync((_, _) => { });
        Assert.True(ok, error);
        Assert.True(pack.IsInstalled());
        Assert.True(pack.Inspect().Complete);
        Assert.False(File.Exists(Path.Combine(root, "test-pack.download")));

        // The host now serves something else: the repair fails, the installed build stays.
        SttNativePack.TestHandler = new FakeHandler(_ => Full(Bytes(package.Length, 42)));
        (ok, error) = await pack.DownloadAsync((_, _) => { });
        Assert.False(ok);
        Assert.Contains("SHA-256 mismatch", error);
        Assert.Equal(a, File.ReadAllBytes(Path.Combine(root, "v1", "a.so")));
        Assert.True(pack.Inspect().Complete);
    }

    [Fact]
    public async Task ACancelledNativePackInstallLeavesNothingBehind()
    {
        var root = Path.Combine(_dir, "native-root");
        var (pack, package, _, _) = TestPack(root);
        using var cts = new CancellationTokenSource();
        SttNativePack.TestHandler = new FakeHandler(_ => { cts.Cancel(); return Full(package); });
        var (ok, error) = await pack.DownloadAsync((_, _) => { }, cts.Token);
        Assert.False(ok);
        Assert.Equal("download cancelled", error);
        Assert.False(pack.Inspect().AnyPresent);
        Assert.False(Directory.Exists(PackStaging.StagingDir(_dir, pack.Id)));
    }

    [Fact]
    public async Task ANetworkFailureKeepsTheNativePackArchiveForAResume()
    {
        var root = Path.Combine(_dir, "native-root");
        var (pack, package, _, _) = TestPack(root);
        // First attempt: the connection breaks after the first 1000 bytes.
        SttNativePack.TestHandler = new FakeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BreakingStream(package[..1000])) });
        var (ok, _) = await pack.DownloadAsync((_, _) => { });
        Assert.False(ok);
        Assert.Equal(1000, new FileInfo(Path.Combine(root, "test-pack.download")).Length);

        var handler = new FakeHandler(r => r.Headers.Range != null ? Partial(package, 1000) : Full(package));
        SttNativePack.TestHandler = handler;
        (ok, var error) = await pack.DownloadAsync((_, _) => { });
        Assert.True(ok, error);
        Assert.Equal(1000, handler.Requests.Single().Headers.Range!.Ranges.Single().From);
        Assert.True(pack.Inspect().Complete);
    }

    // Yields its bytes, then fails like a dropped connection.
    private sealed class BreakingStream : MemoryStream
    {
        public BreakingStream(byte[] data) : base(data) { }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int n = await base.ReadAsync(buffer, ct);
            return n > 0 ? n : throw new IOException("connection reset");
        }
    }

    // ── the GPU pack's runtime folder and inspection (C3, C11) ──────

    [Fact]
    public void ASystemRuntimeComesWhollyFromOneFolder()
    {
        var names = new[] { "libcudart.so.13", "libcublasLt.so.13", "libcublas.so.13" };
        var partial = Directory.CreateDirectory(Path.Combine(_dir, "stray")).FullName;
        var older = Directory.CreateDirectory(Path.Combine(_dir, "v12")).FullName;
        var whole = Directory.CreateDirectory(Path.Combine(_dir, "v13")).FullName;
        File.WriteAllText(Path.Combine(partial, "libcudart.so.13"), "x");   // a stray copy the loader finds first
        File.WriteAllText(Path.Combine(older, "libcublas.so.12"), "x");
        foreach (var n in names) File.WriteAllText(Path.Combine(whole, n), "x");
        Assert.Equal(whole, SttGpuPack.FindRuntimeDir(new[] { "::bad::", partial, older, whole }, names));
        Assert.Null(SttGpuPack.FindRuntimeDir(new[] { partial, older }, names));
    }

    [Fact]
    public void TheGpuPackReportCountsTheBundledRuntimeOnlyWhenNoSystemRuntimeStandsIn()
    {
        if (Directory.Exists(SttGpuPack.InstallDir)) return;   // a real pack on this machine: nothing to judge
        var withSystem = SttGpuPack.Inspect(systemRuntime: true, hash: false);
        Assert.Equal(SttGpuPack.WhisperCuda.Files.Length, withSystem.Files.Count);
        Assert.False(withSystem.AnyPresent);
        var without = SttGpuPack.Inspect(systemRuntime: false, hash: false);
        Assert.Equal(SttGpuPack.Parts.Sum(p => p.Files.Length), without.Files.Count);
    }

    // The Windows build's test that nvcuda.dll comes from System32 has no
    // counterpart: libcuda.so.1 is already loaded by the full path the
    // loader cache names (SttGpuPack.PreloadRuntime).

    // ── which Whisper file may be loaded (C11) ─────────────────────

    private static void Sized(string path, long size)
    {
        using var f = File.Create(path);
        f.SetLength(size);
    }

    [Fact]
    public void ATruncatedCatalogModelIsNeverChosen()
    {
        var models = new SttModelManager(_dir);
        var tinyQ5 = SttModelCatalog.Find("tiny.en-q5")!;
        var tinyPath = models.PathFor(tinyQ5);
        Sized(tinyPath, tinyQ5.SizeBytes - 1);   // truncated
        Assert.False(models.IsUsableWhisperFile(tinyPath));
        Assert.Null(models.ResolveWhisperModel(tinyQ5.PrimaryFileName, "tiny.en-q5"));

        Sized(tinyPath, tinyQ5.SizeBytes);
        Assert.Equal(tinyPath, models.ResolveWhisperModel(tinyQ5.PrimaryFileName, null));
        Assert.Equal(tinyPath, models.ResolveWhisperModel("", "tiny.en-q5"));
    }

    [Fact]
    public void TheFolderFallbackSkipsBrokenCatalogFilesTheVoiceDetectorAndPartials()
    {
        var models = new SttModelManager(_dir);
        Sized(Path.Combine(_dir, "ggml-silero-v6.2.0.bin"), 10);
        Sized(Path.Combine(_dir, "ggml-base.en.bin"), 20);                 // a catalog name at the wrong size
        Sized(Path.Combine(_dir, "ggml-base.en.bin.partial"), 5);
        Sized(Path.Combine(_dir, "ggml-custom-finetune.bin"), 1000);       // the user's own model
        Assert.Equal(Path.Combine(_dir, "ggml-custom-finetune.bin"), models.ResolveWhisperModel(null, "small.en"));
        // A chosen custom file is honoured; a path outside the folder is not.
        Assert.Equal(Path.Combine(_dir, "ggml-custom-finetune.bin"), models.ResolveWhisperModel("../../ggml-custom-finetune.bin", null));
    }

    [Fact]
    public void NoUsableFileMeansNoModel()
    {
        var models = new SttModelManager(Path.Combine(_dir, "nothing"));
        Assert.Null(models.ResolveWhisperModel("ggml-base.en.bin", "base.en"));
    }
}
