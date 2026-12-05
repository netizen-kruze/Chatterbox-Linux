using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Chatterbox.Stt;

// Optional CUDA acceleration for the Whisper engine, downloaded on demand so
// release packages stay CPU-only. Three parts make it up, each a zip fetched
// from its publisher, verified per file and placed in the app's own
// runtimes/cuda/linux-x64/ folder — exactly where Whisper.net's loader
// probes first, so no loader configuration is needed:
//
//  1. whisper.cpp's CUDA build, from the official Whisper.net.Runtime.Cuda.Linux
//     package on NuGet (a nupkg is a zip).
//  2. The CUDA 13 runtime that build links against (libcudart.so.13) and
//  3. cuBLAS (libcublas.so.13 + libcublasLt.so.13), from NVIDIA's own wheels
//     on PyPI (a wheel is a zip). The driver does not ship these and nobody
//     has them unless they installed the CUDA toolkit; before this they were
//     the reason a Fedora machine with the pack "didn't detect CUDA". A
//     system-wide CUDA 13 runtime is used instead when one is installed.
//
// Whisper.net decides whether CUDA is usable by asking for "libcudart.so.13"
// by bare name, which the loader only finds in the system folders — or among
// libraries already loaded under that soname. PreloadRuntime therefore loads
// the three runtime libraries by full path (dependencies first) before any
// Whisper.net native call; the pack's libggml-cuda then resolves the same
// sonames to the copies already in the process.
//
// The driver's own libcuda.so.1 cannot be downloaded — it must match the
// kernel module. On Fedora it lives in RPM Fusion's
// xorg-x11-drv-nvidia-cuda-libs, which the driver package only recommends;
// DriverGapNote names it when the module is loaded but the library is not.
//
// Takes effect on the next app start (natives load once per process). App
// updates swap only the binary, so an installed pack survives them; deleting
// the whole app folder removes it and the pack shows as downloadable again.
public static class SttGpuPack
{
    public const string Id = "cuda-gpu-pack";
    public const string DisplayName = "GPU acceleration for Whisper (CUDA)";
    public const string License = "MIT (whisper.cpp) + NVIDIA EULA (CUDA runtime)";
    public const string Attribution = "whisper.cpp CUDA build packaged by Whisper.net; CUDA runtime and cuBLAS by NVIDIA";

    // One file inside a part's archive: where it is in the zip, what it is
    // called once installed, and what it must hash to.
    public sealed record PackFile(string Entry, string Name, long Size, string Sha256);

    // One downloadable archive. Runtime parts are skipped when the system
    // already provides a CUDA 13 runtime.
    public sealed record PackPart(string Id, string Label, string Url, long Size, string Sha256, PackFile[] Files, bool Runtime)
    {
        public long ExtractedBytes => Files.Sum(f => f.Size);
    }

    private static PackFile F(string prefix, string name, long size, string sha256) => new(prefix + name, name, size, sha256);

    public static readonly PackPart WhisperCuda = new(
        "whisper-cuda", "whisper.cpp CUDA build",
        "https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.cuda.linux/1.9.1/whisper.net.runtime.cuda.linux.1.9.1.nupkg",
        143_915_614, "502375e1c8cf278c7c2159ca429d1102fc7e51323b893b2ceb92160e4c130184",
        new[]
        {
            F("build/linux-x64/", "libggml-base-whisper.so", 877_392, "def814632d7d30a85bb8a98a6d298c59e208d9f7e12892b62fab6ed50d70bf61"),
            F("build/linux-x64/", "libggml-cpu-whisper.so", 996_008, "d0cb40cda370e055579f2641068db54359c0d52c096d7646e7d35469a0b9c3f6"),
            F("build/linux-x64/", "libggml-cuda-whisper.so", 167_065_880, "f98fdc3dcd46dfededf1d9b0c0722291eba83e43ad761750b7823a6564b8fede"),
            F("build/linux-x64/", "libggml-whisper.so", 55_184, "c05de815f666fb58c13c5ff0b324688e6bd1802c09fea144cb92cece3a0f0819"),
            F("build/linux-x64/", "libwhisper.so", 610_496, "17d0d4650a8d0971a8c296a3392871aa4e08d2691b470714d40ad506b9ac3f61"),
        },
        Runtime: false);

    public const string LicenseFileName = "NVIDIA-CUDA-LICENSE.txt";

    // NVIDIA's CUDA runtime wheel (nvidia-cuda-runtime 13.4.49 on PyPI): the
    // runtime library plus NVIDIA's license text, kept next to it.
    public static readonly PackPart CudaRuntime = new(
        "cuda-runtime", "CUDA 13 runtime",
        "https://files.pythonhosted.org/packages/e6/cb/b5959bff298d114338aaf4bface538ca9f2a721c439618fb252162f6192e/nvidia_cuda_runtime-13.4.49-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl",
        2_495_545, "0b228cc646acda27e9b512b8b94417c3ff8b3d24a0ad9b1d6603dc6c2a908046",
        new[]
        {
            F("nvidia/cu13/lib/", "libcudart.so.13", 798_496, "a77eeb711d350a7791a45a07f37cd3b2ae61c71da4db1bf50cc8bd45d33b5b72"),
            new PackFile("nvidia_cuda_runtime-13.4.49.dist-info/licenses/License.txt", LicenseFileName, 59_262,
                "ad6f5853fba0ca0d159d0f58d49ae49830c2f8c93f7a92648b9ce90adb4c6ccd"),
        },
        Runtime: true);

    // NVIDIA's cuBLAS wheel (nvidia-cublas 13.7.0.27 on PyPI). libcublas
    // needs libcublasLt; whisper.cpp's GEMMs need nothing else from it
    // (libnvblas and the headers stay in the archive).
    public static readonly PackPart CuBlas = new(
        "cublas", "cuBLAS 13",
        "https://files.pythonhosted.org/packages/da/b3/358ee3e2237d4d663cd7a50e4dae3b07bbc5c93bf1eab034c17d66b7e428/nvidia_cublas-13.7.0.27-py3-none-manylinux_2_27_x86_64.whl",
        440_472_026, "481adf76a6b7585a7a4cd5f53298589abe207415dd584887751b99baa85491d4",
        new[]
        {
            F("nvidia/cu13/lib/", "libcublasLt.so.13", 544_944_760, "39749400e4f4afe82f514a1c2d2870255b7de1b2b4cc143fef928a6b5fa3768a"),
            F("nvidia/cu13/lib/", "libcublas.so.13", 57_619_096, "32aab49190032659ecc06b11f72a7420d458ab9836bf3358f75c0d6f935ecbe8"),
        },
        Runtime: true);

    public static readonly PackPart[] Parts = { WhisperCuda, CudaRuntime, CuBlas };

    // The runtime libraries in dependency order: each must be in the process
    // (by soname) before the next one asks for it. cudart first because
    // Whisper.net's own CUDA check asks for it by name.
    public static readonly string[] RuntimeLoadOrder = { "libcudart.so.13", "libcublasLt.so.13", "libcublas.so.13" };

    // What a system-wide CUDA 13 runtime (NVIDIA's cuda-toolkit or the
    // cuda-cudart / libcublas packages) must provide for the pack to skip its own copy.
    public static string[] CudaRuntimeLibraries => RuntimeLoadOrder;

    // Fedora's NVIDIA driver package only recommends the sub-package with the
    // driver-side CUDA library; without it no CUDA program can start.
    public const string DriverPackageAdvice = "sudo dnf install xorg-x11-drv-nvidia-cuda-libs";

    // A connect that never answers gives up after 30 s; a transfer that
    // stalls is cut by SttDownload's idle timeout, never by a total one.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    // Identifies the app to the download hosts — see SttModelManager.SetUserAgent.
    public static void SetUserAgent(string ua) =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);

    public static string InstallDir => SttPaths.CudaDir;

    // ── state ──────────────────────────────────────────────────────

    private static bool FilePresent(PackFile f) =>
        new FileInfo(Path.Combine(InstallDir, f.Name)) is { Exists: true } fi && fi.Length == f.Size;

    public static bool PartInstalled(PackPart part) => part.Files.All(FilePresent);

    // The whisper.cpp CUDA natives are there (size check only, as before).
    public static bool WhisperInstalled() => PartInstalled(WhisperCuda);

    // The pack's own copy of the CUDA 13 runtime is complete.
    public static bool BundledRuntimeInstalled() => Parts.Where(p => p.Runtime).All(PartInstalled);

    // The system provides a CUDA 13 runtime (never answered by loading
    // anything — see LinuxHost.LibraryPresent).
    public static bool SystemRuntimePresent() =>
        !OperatingSystem.IsLinux() || SystemRuntimeDir() != null;

    // The one folder a system-wide runtime is taken from: the first folder,
    // among those the loader knows these libraries in, that holds every
    // one of them. Libraries are never mixed from different folders (two
    // CUDA toolkits, or a stray copy of one library somewhere the loader
    // looks first, cannot make a patchwork runtime). Codex audit C3.
    internal static string? FindRuntimeDir(IEnumerable<string> dirs, IReadOnlyList<string> names)
    {
        foreach (var dir in dirs)
        {
            try
            {
                if (names.All(n => File.Exists(Path.Combine(dir, n)))) return dir;
            }
            catch { /* a malformed entry */ }
        }
        return null;
    }

    public static string? SystemRuntimeDir() =>
        FindRuntimeDir(CudaRuntimeLibraries.Select(LinuxHost.LibraryPath).Where(p => p != null)
            .Select(p => Path.GetDirectoryName(p!)!).Distinct(StringComparer.Ordinal), CudaRuntimeLibraries);

    // Can libggml-cuda's runtime dependencies be satisfied right now?
    public static bool CudaRuntimePresent() => BundledRuntimeInstalled() || SystemRuntimePresent();

    // "Installed" means it can actually work: natives plus a runtime.
    public static bool IsInstalled() => WhisperInstalled() && CudaRuntimePresent();

    // Which parts a download fetches now: what is missing, minus the runtime
    // parts when the system already provides a CUDA 13 runtime.
    internal static List<PackPart> Plan(Func<PackPart, bool> partInstalled, bool systemRuntime)
    {
        var plan = new List<PackPart>();
        foreach (var part in Parts)
        {
            if (partInstalled(part)) continue;
            if (part.Runtime && systemRuntime) continue;
            plan.Add(part);
        }
        return plan;
    }

    private static List<PackPart> Plan() => Plan(PartInstalled, SystemRuntimePresent());

    // The download size shown in the UI: what a download would fetch now, or
    // the footprint of what is installed.
    public static long SizeBytes
    {
        get
        {
            var plan = Plan();
            return plan.Count > 0 ? plan.Sum(p => p.Size) : Parts.Where(PartInstalled).Sum(p => p.Size);
        }
    }

    public static bool DriverModuleLoaded => OperatingSystem.IsLinux() && File.Exists("/proc/driver/nvidia/version");
    public static bool DriverLibraryPresent => LinuxHost.LibraryPresent("libcuda.so.1");

    // "" when there is nothing to say; otherwise the one sentence a Fedora
    // user needs when the NVIDIA kernel module is loaded but the driver's
    // CUDA library is not installed (the driver package only recommends it).
    public static string DriverGapNote() => DriverGapNote(DriverModuleLoaded, DriverLibraryPresent);

    internal static string DriverGapNote(bool moduleLoaded, bool libraryPresent) =>
        moduleLoaded && !libraryPresent
            ? "The NVIDIA driver is loaded, but its CUDA library (libcuda.so.1) isn't installed — run " +
              DriverPackageAdvice + " and restart Chatterbox."
            : "";

    // What to append to a message that promises acceleration when the
    // natives are there but no runtime is; "" otherwise.
    public static string RuntimeNote() =>
        CudaRuntimePresent()
            ? ""
            : ". It still needs its CUDA runtime part — download GPU acceleration again on the Models screen to fetch it";

    // ── loading ────────────────────────────────────────────────────

    private static int _preloaded;
    private static readonly List<IntPtr> Handles = new(); // kept for the life of the process
    public static string RuntimeStatus { get; private set; } = "not checked";

    // The complete pack was in place when this process started (natives
    // plus a runtime): whisper.cpp had every chance to pick CUDA, so a CPU
    // engine now is a loader verdict, not something a restart fixes.
    public static bool ArmedAtStartup { get; private set; }

    // Loads the CUDA 13 runtime into the process by full path, dependencies
    // first, so that Whisper.net's bare-name lookup of libcudart.so.13 and
    // libggml-cuda's DT_NEEDED entries resolve to these copies. Bundled
    // libraries win; a system runtime is loaded by its real path too, so
    // "present" and "loadable" mean the same thing (a toolkit under
    // /usr/local/cuda that ldconfig doesn't know about still works). Once
    // per process, before any Whisper.net native call; never unloads.
    public static void PreloadRuntime()
    {
        if (Interlocked.Exchange(ref _preloaded, 1) != 0) return;
        if (!OperatingSystem.IsLinux()) { RuntimeStatus = "n/a"; return; }
        if (!WhisperInstalled()) { RuntimeStatus = "GPU pack not installed"; return; }
        bool bundled = BundledRuntimeInstalled();
        if (!bundled && !SystemRuntimePresent())
        {
            RuntimeStatus = "CUDA 13 runtime missing (libcudart.so.13, libcublas.so.13) — download GPU acceleration again";
            return;
        }
        // The driver library first, by its real path: cudart and libggml-cuda
        // ask for "libcuda.so.1" by name, which only works when the loader
        // cache knows it — a WSL or /usr/local layout without an ld.so.conf
        // entry does not. Missing altogether is reported by Status(), not here.
        var driver = LinuxHost.LibraryPath("libcuda.so.1");
        if (driver != null && NativeLibrary.TryLoad(driver, out var driverHandle)) Handles.Add(driverHandle);
        var runtimeDir = bundled ? InstallDir : SystemRuntimeDir();
        foreach (var name in RuntimeLoadOrder)
        {
            var path = runtimeDir == null ? null : Path.Combine(runtimeDir, name);
            if (path != null && NativeLibrary.TryLoad(path, out var handle))
            {
                Handles.Add(handle);
                continue;
            }
            RuntimeStatus = $"{(bundled ? "bundled" : "system")} CUDA 13 runtime failed to load: {name}" +
                            (path == null ? " (path unknown)" : $" from {path}");
            ErrorLog.WriteNote("SttGpuPack.PreloadRuntime", RuntimeStatus);
            return;
        }
        RuntimeStatus = bundled ? "bundled CUDA 13 runtime loaded" : $"system CUDA 13 runtime loaded ({runtimeDir})";
        ArmedAtStartup = true;
    }

    // One line for the boot log: the CUDA verdict, the pack and the runtime
    // as this start saw them.
    public static string Status()
    {
        if (!OperatingSystem.IsLinux()) return "n/a";
        _ = SttHardwareTier.Detect();
        return $"{SttHardwareTier.CudaVerdict}; pack {(WhisperInstalled() ? "installed" : "not installed")}; runtime: {RuntimeStatus}";
    }

    // ── download ───────────────────────────────────────────────────

    // (receivedBytes, totalBytes) progress across every part still needed.
    public static async Task<(bool Ok, string? Error)> DownloadAsync(
        Action<long, long> onProgress, CancellationToken ct = default)
    {
        var plan = Plan();
        if (plan.Count == 0) return (true, null);
        long total = plan.Sum(p => p.Size);
        long done = 0;
        try
        {
            Directory.CreateDirectory(InstallDir);
            // The archives are fetched one at a time in the install folder
            // (never /tmp — see FetchPartAsync) and each is deleted once its
            // files are staged; bytes a previous attempt already fetched
            // count. The staged files of every part wait together until the
            // generation is moved into place.
            long archive = plan.Max(p => p.Size - StagedBytes(p));
            SttDownload.EnsureFreeSpace(InstallDir, archive + plan.Sum(p => p.ExtractedBytes) + 64_000_000);
        }
        catch (Exception ex)
        {
            return (false, $"GPU pack: {ex.Message}");
        }
        // Every part of the plan is fetched and its files extracted and
        // verified in the staging folder first; only when all of them are
        // there is the generation moved into the loader's folder, together
        // (PackStaging.Commit). Until then the folder holds the previous
        // good build or nothing — a cancelled cuBLAS download can no longer
        // leave new natives next to a missing runtime. Parts already staged
        // and still verifying by an earlier attempt are not fetched again.
        var staging = StagingDir;
        var generation = new List<(string Staged, string Final)>();
        foreach (var part in plan)
        {
            long offset = done;
            if (StagedPart(part, staging) is { } already)
            {
                generation.AddRange(already);
                done += part.Size;
                onProgress(done, total);
                continue;
            }
            var (ok, error) = await FetchPartAsync(part, staging, generation, received => onProgress(offset + received, total), ct);
            if (!ok) return (false, error);
            done += part.Size;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            PackStaging.Commit(generation);
        }
        catch (OperationCanceledException)
        {
            PackStaging.TryDeleteDir(staging);
            return (false, "download cancelled");
        }
        catch (Exception ex)
        {
            return (false, $"GPU pack: the verified files could not be put in place — {ex.Message}; nothing was changed");
        }
        PackStaging.TryDeleteDir(staging);
        return (true, null);
    }

    private static string StagingDir => PackStaging.StagingDir(PackStaging.Root, Id);

    private static IEnumerable<(string Entry, PackStaging.PinnedFile File)> Pinned(PackPart part) =>
        part.Files.Select(f => (f.Entry, new PackStaging.PinnedFile(f.Name, Path.Combine(InstallDir, f.Name), f.Size, f.Sha256)));

    // The staged files of a part an earlier attempt extracted, when every
    // one of them still matches its pin; null otherwise.
    private static List<(string Staged, string Final)>? StagedPart(PackPart part, string staging)
    {
        var pairs = new List<(string, string)>();
        foreach (var (_, file) in Pinned(part))
        {
            var staged = PackStaging.StagedPathFor(staging, PackStaging.Root, file.FinalPath);
            if (PackStaging.Check(staged, file.Size, file.Sha256, hash: true) != PackFileState.Ok) return null;
            pairs.Add((staged, file.FinalPath));
        }
        return pairs;
    }

    // The archive is staged in the install folder itself, not /tmp: on
    // Fedora /tmp is RAM, and 440 MB there is 440 MB of memory. A network
    // failure keeps the staged file so the next attempt resumes it
    // (SttDownload.ResumableDownloadAsync); a bad hash, a cancel or a source
    // that changed (the server refuses the resume: 416) drops it.
    private static string StagedPath(PackPart part) => Path.Combine(InstallDir, part.Id + ".download");

    private static long StagedBytes(PackPart part)
    {
        try { if (new FileInfo(StagedPath(part)) is { Exists: true } fi && fi.Length < part.Size) return fi.Length; } catch { }
        return 0;
    }

    // Downloads one part's archive (resumable), checks it, and extracts its
    // files into the staging folder, verified (PackStaging.ExtractVerified);
    // the archive goes once its files are staged. Nothing reaches the
    // loader's folder here.
    private static async Task<(bool Ok, string? Error)> FetchPartAsync(
        PackPart part, string staging, List<(string Staged, string Final)> generation,
        Action<long> onProgress, CancellationToken ct)
    {
        var temp = StagedPath(part);
        bool keepTemp = false;
        try
        {
            Directory.CreateDirectory(InstallDir);
            using (var sha = SHA256.Create())
            {
                long received = await SttDownload.ResumableDownloadAsync(Http, part.Url, temp, part.Size, sha, onProgress, ct);
                var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                if (received != part.Size || hash != part.Sha256)
                    return (false, $"GPU pack ({part.Label}): package SHA-256 mismatch — download corrupt or source changed");
            }

            var problem = PackStaging.ExtractVerified(temp, Pinned(part), staging, PackStaging.Root, generation, ct);
            if (problem != null) return (false, $"GPU pack ({part.Label}): {problem}");
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            PackStaging.TryDeleteDir(staging);
            return (false, "download cancelled");
        }
        catch (InvalidDataException ex)
        {
            // The server sent more than the archive can be (or the archive
            // itself is unreadable): not resumable.
            return (false, $"GPU pack ({part.Label}): download failed — {ex.Message}");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The staged file is longer than what the server now has: it can
            // never be continued, so it goes and the next try starts clean.
            return (false, $"GPU pack ({part.Label}): download failed — the source changed; retry to download it afresh");
        }
        catch (Exception ex)
        {
            keepTemp = true;
            return (false, $"GPU pack ({part.Label}): download failed — {ex.Message} (a retry continues where it stopped)");
        }
        finally
        {
            try { if (!keepTemp && File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    // File by file, the pack as it is on disk (hash=false: presence and
    // size only). The whisper.cpp natives always count. A runtime part that
    // is absent altogether is left out when a system runtime stands in for
    // it; a runtime part with any file present must be whole, and with no
    // system runtime the bundled one is needed, so its files count.
    public static PackReport Inspect(bool hash = true) => Inspect(SystemRuntimePresent(), hash);

    internal static PackReport Inspect(bool systemRuntime, bool hash)
    {
        var files = new List<PackStaging.PinnedFile>();
        foreach (var part in Parts)
        {
            var pinned = Pinned(part).Select(p => p.File).ToList();
            bool anyPresent = pinned.Any(f => File.Exists(f.FinalPath));
            if (part.Runtime && systemRuntime && !anyPresent) continue;
            files.AddRange(pinned);
        }
        return PackStaging.Inspect(Id, "GPU acceleration", files, hash);
    }

    // Re-hash every installed pack file against the pinned hashes — the
    // Verify action's coverage of the natives (install detection is
    // size-only). Reports a partly present pack's missing files too.
    public static (int Ok, List<string> Bad) VerifyFiles()
    {
        var report = Inspect(hash: true);
        return (report.Files.Count(f => f.State == PackFileState.Ok), report.ProblemLines.ToList());
    }

    // Removes every pack file, any staged or half-extracted leftover, and the
    // folder itself when nothing else is in it.
    public static bool Delete()
    {
        try
        {
            PackStaging.TryDeleteDir(StagingDir);
            if (!Directory.Exists(InstallDir)) return true;
            foreach (var f in Parts.SelectMany(p => p.Files))
            {
                var path = Path.Combine(InstallDir, f.Name);
                if (File.Exists(path)) File.Delete(path);
            }
            foreach (var pattern in new[] { "*.partial", "*.download", "*" + PackStaging.AsideSuffix })
                foreach (var stray in Directory.EnumerateFiles(InstallDir, pattern)) File.Delete(stray);
            if (!Directory.EnumerateFileSystemEntries(InstallDir).Any()) Directory.Delete(InstallDir);
            return true;
        }
        catch { return false; }
    }
}
