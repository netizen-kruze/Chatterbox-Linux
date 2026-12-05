using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Chatterbox.Stt;

// A set of native libraries fetched on demand from an official NuGet
// package (a nupkg is a zip): the archive's SHA-256 is checked while it
// streams, then every extracted file is checked against its own pin before
// it is moved into place. The translation runtime ships this way — its
// natives are too large to embed in the binary and useless without the
// (larger) model download anyway — exactly like the Parakeet engine pack.
// Files land under <runtime root>/runtimes/linux-x64/native/<variant>/,
// the layout the LLamaSharp loader probes under its search directory
// (LlamaTranslator points it at the same root), so no further loader
// configuration is needed. The runtime root is the data folder, like the
// Parakeet and CUDA packs: an app update swaps only the binary, so an
// installed pack survives it, and --purge removes it with everything else.
public sealed class SttNativePack
{
    public readonly record struct PackFile(string Subdir, string Name, long Size, string Sha256);

    public string Id { get; }
    public string DisplayName { get; }
    public string License { get; }
    public string Attribution { get; }
    public long SizeBytes { get; }
    private readonly string _nupkgUrl;
    private readonly string _nupkgSha256;
    private readonly string _archivePrefix;
    private readonly PackFile[] _files;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    public static void SetUserAgent(string ua) =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);

    // A copy that installs under another root (tests).
    internal SttNativePack WithRoot(string root, string stagingRoot, string? url = null) =>
        new(Id, DisplayName, License, Attribution, url ?? _nupkgUrl, SizeBytes, _nupkgSha256, _archivePrefix, _files)
        { Root = root, StagingRoot = stagingRoot };

    internal static HttpMessageHandler? TestHandler { set => _testHttp = value == null ? null : new HttpClient(value); }
    private static HttpClient? _testHttp;

    public SttNativePack(string id, string displayName, string license, string attribution,
        string nupkgUrl, long nupkgSize, string nupkgSha256, string archivePrefix, PackFile[] files)
    {
        Id = id; DisplayName = displayName; License = license; Attribution = attribution;
        _nupkgUrl = nupkgUrl; SizeBytes = nupkgSize; _nupkgSha256 = nupkgSha256;
        _archivePrefix = archivePrefix; _files = files;
    }

    public static string InstallRoot => Path.Combine(SttPaths.NativeDir, "native");

    // Where this pack's files go (tests point it at a temp folder) and
    // where its generations are staged.
    // Read when used, not when the pack object is made: --data-dir moves
    // the runtime root at startup.
    private readonly string? _root, _stagingRoot;
    internal string Root { get => _root ?? InstallRoot; init => _root = value; }
    internal string StagingRoot { get => _stagingRoot ?? PackStaging.Root; init => _stagingRoot = value; }

    public IReadOnlyList<PackFile> Files => _files;

    private string PathFor(PackFile f) => Path.Combine(Root, f.Subdir, f.Name);

    private IEnumerable<(string Entry, PackStaging.PinnedFile File)> Pinned() =>
        _files.Select(f => (_archivePrefix + f.Subdir + "/" + f.Name,
            new PackStaging.PinnedFile($"{f.Subdir}/{f.Name}", PathFor(f), f.Size, f.Sha256)));

    public bool IsInstalled() =>
        _files.All(f => new FileInfo(PathFor(f)) is { Exists: true } fi && fi.Length == f.Size);

    // The archive is staged under the install root (the filesystem it
    // unpacks to — never /tmp, which is RAM on Fedora), and a network failure keeps it so the next attempt resumes it,
    // like every other pack; a bad hash, a cancel or a source that changed
    // drops it. The libraries are extracted and verified in a staging
    // folder and moved into place together (PackStaging): a failed or
    // cancelled install leaves the previous build or none, never a mix of
    // variants the loader could pick up.
    private string StagedArchive => Path.Combine(Root, Id + ".download");

    public async Task<(bool Ok, string? Error)> DownloadAsync(Action<long, long> onProgress, CancellationToken ct = default)
    {
        var tempNupkg = StagedArchive;
        var staging = PackStaging.StagingDir(StagingRoot, Id);
        try
        {
            Directory.CreateDirectory(Root);
            PackStaging.TryDeleteDir(staging);
            long have = 0;
            try { if (new FileInfo(tempNupkg) is { Exists: true } fi && fi.Length < SizeBytes) have = fi.Length; } catch { }
            SttDownload.EnsureFreeSpace(Root, SizeBytes - have + _files.Sum(f => f.Size) + 16_000_000);
        }
        catch (Exception ex)
        {
            return (false, $"{DisplayName}: {ex.Message}");
        }
        bool keepTemp = false;
        try
        {
            using (var sha = SHA256.Create())
            {
                long received = await SttDownload.ResumableDownloadAsync(_testHttp ?? Http, _nupkgUrl, tempNupkg, SizeBytes, sha,
                    got => onProgress(got, SizeBytes), ct);
                var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                if (received != SizeBytes || hash != _nupkgSha256)
                    return (false, $"{DisplayName}: package SHA-256 mismatch — download corrupt or source changed");
            }

            var generation = new List<(string Staged, string Final)>();
            var problem = PackStaging.ExtractVerified(tempNupkg, Pinned(), staging, Root, generation, ct);
            if (problem != null) return (false, $"{DisplayName}: {problem}");
            ct.ThrowIfCancellationRequested();
            PackStaging.Commit(generation);
            return (true, null);
        }
        catch (OperationCanceledException) { return (false, "download cancelled"); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return (false, $"{DisplayName}: download failed — the source changed; retry to download it afresh");
        }
        catch (InvalidDataException ex) { return (false, $"{DisplayName}: download failed — {ex.Message}"); }
        catch (Exception ex)
        {
            keepTemp = true;
            return (false, $"{DisplayName}: download failed — {ex.Message} (a retry continues where it stopped)");
        }
        finally
        {
            try { if (!keepTemp && File.Exists(tempNupkg)) File.Delete(tempNupkg); } catch { }
            PackStaging.TryDeleteDir(staging);
        }
    }

    // File by file, what is on disk. hash=false: presence and size only.
    public PackReport Inspect(bool hash = true) =>
        PackStaging.Inspect(Id, DisplayName, Pinned().Select(p => p.File), hash);

    // Re-hash installed files against the pins (the Verify action's coverage).
    public (int Ok, List<string> Bad) VerifyFiles()
    {
        var report = Inspect(hash: true);
        return (report.Files.Count(f => f.State == PackFileState.Ok), report.ProblemLines.ToList());
    }

    public bool Delete()
    {
        try
        {
            foreach (var f in _files)
            {
                var path = PathFor(f);
                if (File.Exists(path)) File.Delete(path);
            }
            PackStaging.TryDelete(StagedArchive);
            foreach (var dir in _files.Select(f => Path.Combine(Root, f.Subdir)).Distinct())
            {
                try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            ErrorLog.WriteEntry("SttNativePack.Delete", ex);
            return false;
        }
    }
}

// The translation runtime (llama.cpp, packaged by LLamaSharp) as two packs:
// the CPU build, which every machine can run (four variants; the loader
// picks the best one for the processor), and the Vulkan build, which runs
// the model on any GPU — NVIDIA, AMD or Intel — through the distribution's
// Vulkan loader (libvulkan.so.1) and the driver's ICD, no CUDA runtime
// needed. Pins are the official 0.27.0 packages on nuget.org (the CPU
// package is the same one the Windows build uses; its linux-x64 entries
// are what is hashed here), file by file. libmtmd (vision) stays in the
// archive: not shipped, not needed.
public static class SttTranslatePacks
{
    private const string Version = "0.27.0";
    private const string Prefix = "LLamaSharpRuntimes/linux-x64/native/";

    public static readonly SttNativePack Cpu = new(
        "translate-engine", "Translation engine (llama.cpp, CPU)", "MIT",
        "llama.cpp (MIT, ggml-org), packaged by LLamaSharp (MIT)",
        $"https://api.nuget.org/v3-flatcontainer/llamasharp.backend.cpu/{Version}/llamasharp.backend.cpu.{Version}.nupkg",
        36_337_071, "5a3416a712c2fe9a4a70f8915f8a7e5b82948f5c74a517a2c3ee29158204bb26", Prefix, new SttNativePack.PackFile[]
        {
            new("avx", "libggml-base.so", 845_104, "dcb256a2759243345044dadca911095db0289ebb7947ff94c969b00784f862f1"),
            new("avx", "libggml-cpu.so", 1_060_696, "a7e950b9bf452615bbc99c3083f8b3266a618ee6fc8a7eaaa64fb1824b24e54b"),
            new("avx", "libggml.so", 55_544, "1ea01d18e42e416d2a520ad6b54c0cb76899d318e67c35daba26c2de37ee5813"),
            new("avx", "libllama.so", 3_274_096, "b9b5413956880c3f157a66b58081d929e8b19d076d515f9784f2794f0748fcf1"),
            new("avx2", "libggml-base.so", 845_104, "dcb256a2759243345044dadca911095db0289ebb7947ff94c969b00784f862f1"),
            new("avx2", "libggml-cpu.so", 1_115_416, "f3a021c92d26d4f06a5618e64e5c68f91faad7c81655c4e523bc8fee2124d506"),
            new("avx2", "libggml.so", 55_544, "1ea01d18e42e416d2a520ad6b54c0cb76899d318e67c35daba26c2de37ee5813"),
            new("avx2", "libllama.so", 3_274_096, "b9b5413956880c3f157a66b58081d929e8b19d076d515f9784f2794f0748fcf1"),
            new("avx512", "libggml-base.so", 845_104, "dcb256a2759243345044dadca911095db0289ebb7947ff94c969b00784f862f1"),
            new("avx512", "libggml-cpu.so", 1_256_304, "ba6f2bf8c4fc0091c3c76f9cea50fd5d2d539add311eb837c2e4eb9c17889884"),
            new("avx512", "libggml.so", 55_544, "1ea01d18e42e416d2a520ad6b54c0cb76899d318e67c35daba26c2de37ee5813"),
            new("avx512", "libllama.so", 3_274_096, "b9b5413956880c3f157a66b58081d929e8b19d076d515f9784f2794f0748fcf1"),
            new("noavx", "libggml-base.so", 845_104, "dcb256a2759243345044dadca911095db0289ebb7947ff94c969b00784f862f1"),
            new("noavx", "libggml-cpu.so", 1_064_792, "79cd63a3a09c53661746074a78c2268f281c529d14c8cbe45e54457544a64fa8"),
            new("noavx", "libggml.so", 55_544, "1ea01d18e42e416d2a520ad6b54c0cb76899d318e67c35daba26c2de37ee5813"),
            new("noavx", "libllama.so", 3_274_096, "b9b5413956880c3f157a66b58081d929e8b19d076d515f9784f2794f0748fcf1"),
        });

    public static readonly SttNativePack Gpu = new(
        "translate-gpu-pack", "GPU acceleration for translation (Vulkan)", "MIT",
        "llama.cpp Vulkan build (MIT, ggml-org), packaged by LLamaSharp (MIT)",
        $"https://api.nuget.org/v3-flatcontainer/llamasharp.backend.vulkan.linux/{Version}/llamasharp.backend.vulkan.linux.{Version}.nupkg",
        20_870_722, "6798d9dddfd1413e4cffb91545ffc91b4b3c4c94e7d077bddf7b80a6b404a351", Prefix, new SttNativePack.PackFile[]
        {
            new("vulkan", "libggml-base.so", 845_104, "dcb256a2759243345044dadca911095db0289ebb7947ff94c969b00784f862f1"),
            new("vulkan", "libggml-vulkan.so", 62_587_680, "87640180882f48b1776c42a7fadaa89e15714131c631f09c8f3b1a251811e049"),
            new("vulkan", "libggml.so", 55_176, "4cf8347c7b721e9d395f1dc0859bcc7c6aa5bad2da62f0063573b79e878af271"),
            new("vulkan", "libllama.so", 3_274_096, "b9b5413956880c3f157a66b58081d929e8b19d076d515f9784f2794f0748fcf1"),
        });

    public static SttNativePack? Find(string id) => id == Cpu.Id ? Cpu : id == Gpu.Id ? Gpu : null;
}
