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

// The Parakeet engine's native libraries (sherpa-onnx + ONNX Runtime),
// downloaded on demand so the app package stays small — the natives are
// useless without the (much larger) model download anyway, so they ride
// the same flow. The official runtime package from NuGet (a nupkg is a
// zip) is verified end to end: streamed SHA-256 on the archive, then a
// pinned per-file hash on each extracted library. Installs next to the
// bundled whisper natives (runtimes/linux-x64) and is resolved from there
// by name (RegisterNativeResolver) — usable immediately, no restart. App
// updates swap only the binary, so an installed pack survives them;
// deleting the whole app folder removes it and the pack shows as
// downloadable again.
public static class SttEnginePack
{
    public const string Id = "parakeet-engine";
    public const string DisplayName = "Parakeet engine (ONNX runtime)";
    public const string License = "Apache-2.0 / MIT";
    public const string Attribution = "sherpa-onnx (Apache-2.0, k2-fsa); ONNX Runtime (MIT, Microsoft)";

    private const string NupkgUrl =
        "https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.linux-x64/1.13.5/org.k2fsa.sherpa.onnx.runtime.linux-x64.1.13.5.nupkg";
    private const long NupkgSizeBytes = 10_517_694;
    private const string NupkgSha256 = "cd2119ef7d43e32d9fd172555640a4d8f3597b1a5f81af44cc616f4a1dfec955";
    private const string ArchivePrefix = "runtimes/linux-x64/native/";

    private static readonly (string Name, long Size, string Sha256)[] Files =
    {
        ("libonnxruntime.so", 26_407_985, "c85f471e1bd5059a4556038f7f5288fa41141647613688452ae7de4879150903"),
        ("libsherpa-onnx-c-api.so", 5_097_376, "70ecdb45b1e0c1fe959ff4a228362386b23eef4b4332168912e031487024799d"),
    };

    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    public static void SetUserAgent(string ua) =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);

    public static string InstallDir => SttPaths.NativeDir;

    // The download size shown in the UI (the extracted footprint is ~31 MB).
    public static long SizeBytes => NupkgSizeBytes;

    public static bool IsInstalled() =>
        Files.All(f => new FileInfo(Path.Combine(InstallDir, f.Name)) is { Exists: true } fi && fi.Length == f.Size);

    private static int _resolverRegistered;

    // sherpa-onnx's managed wrapper imports "sherpa-onnx-c-api", which the
    // .NET loader would only find beside the executable. Resolve it from
    // the pack's folder instead, loading ONNX Runtime from the same place
    // first so that dependency is satisfied before the linker asks.
    public static void RegisterNativeResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0) return;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(SherpaOnnx.OfflineRecognizer).Assembly, (name, _, _) =>
            {
                if (!name.Contains("sherpa-onnx-c-api", StringComparison.Ordinal)) return IntPtr.Zero;
                var api = Path.Combine(InstallDir, "libsherpa-onnx-c-api.so");
                if (!File.Exists(api)) return IntPtr.Zero; // default probing (beside the executable)
                var ort = Path.Combine(InstallDir, "libonnxruntime.so");
                if (File.Exists(ort)) NativeLibrary.TryLoad(ort, out _);
                return NativeLibrary.Load(api);
            });
        }
        catch (Exception ex) { ErrorLog.WriteEntry("SttEnginePack.RegisterNativeResolver", ex); }
    }
    // The pinned files as PackStaging sees them.
    private static IEnumerable<(string Entry, PackStaging.PinnedFile File)> Pinned() =>
        Files.Select(f => (ArchivePrefix + f.Name, new PackStaging.PinnedFile(f.Name, Path.Combine(InstallDir, f.Name), f.Size, f.Sha256)));

    // (receivedBytes, totalBytes) progress against the nupkg download.
    // The archive is staged in the install folder itself, beside what it
    // unpacks into. A network failure keeps the staged file so the next
    // attempt resumes it (SttDownload.ResumableDownloadAsync); a bad hash, a
    // cancel or a source that changed (the server refuses the resume: 416)
    // drops it, and Delete removes a leftover. The libraries are extracted
    // and verified in a staging folder and moved into place together
    // (PackStaging): a failed install leaves the previous pair or none.
    private static string StagedPath => Path.Combine(InstallDir, Id + ".download");

    public static async Task<(bool Ok, string? Error)> DownloadAsync(
        Action<long, long> onProgress, CancellationToken ct = default)
    {
        var tempNupkg = StagedPath;
        var staging = PackStaging.StagingDir(PackStaging.Root, Id);
        // A folder that cannot be made or a full drive is not a download
        // failure: nothing was fetched, so no "retry continues" promise.
        try
        {
            Directory.CreateDirectory(InstallDir);
            PackStaging.TryDeleteDir(staging);
            long have = 0;
            try { if (new FileInfo(tempNupkg) is { Exists: true } fi && fi.Length < NupkgSizeBytes) have = fi.Length; } catch { }
            // The rest of the archive, the unpacked libraries, and headroom.
            SttDownload.EnsureFreeSpace(InstallDir, NupkgSizeBytes - have + Files.Sum(f => f.Size) + 16_000_000);
        }
        catch (Exception ex)
        {
            return (false, $"Engine pack: {ex.Message}");
        }
        bool keepTemp = false;
        try
        {
            using (var sha = SHA256.Create())
            {
                long received = await SttDownload.ResumableDownloadAsync(Http, NupkgUrl, tempNupkg, NupkgSizeBytes, sha,
                    got => onProgress(got, NupkgSizeBytes), ct);
                var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                if (received != NupkgSizeBytes || hash != NupkgSha256)
                    return (false, "Engine pack: package SHA-256 mismatch — download corrupt or source changed");
            }

            var generation = new List<(string Staged, string Final)>();
            var problem = PackStaging.ExtractVerified(tempNupkg, Pinned(), staging, PackStaging.Root, generation, ct);
            if (problem != null) return (false, $"Engine pack: {problem}");
            ct.ThrowIfCancellationRequested();
            PackStaging.Commit(generation);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, "download cancelled");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The staged file is longer than what the server now has: it can
            // never be continued, so it goes and the next try starts clean.
            return (false, "Engine pack: download failed — the source changed; retry to download it afresh");
        }
        catch (InvalidDataException ex)
        {
            // The server sent more than the package can be: not resumable.
            return (false, $"Engine pack: download failed — {ex.Message}");
        }
        catch (Exception ex)
        {
            keepTemp = true;
            return (false, $"Engine pack: download failed — {ex.Message} (a retry continues where it stopped)");
        }
        finally
        {
            try { if (!keepTemp && File.Exists(tempNupkg)) File.Delete(tempNupkg); } catch { }
            PackStaging.TryDeleteDir(staging);
        }
    }

    // File by file, what is on disk. hash=false: presence and size only.
    public static PackReport Inspect(bool hash = true) =>
        PackStaging.Inspect(Id, "Parakeet engine", Pinned().Select(p => p.File), hash);

    // Re-hash installed files against the pins (the Verify action's coverage).
    public static (int Ok, List<string> Bad) VerifyFiles()
    {
        var report = Inspect(hash: true);
        return (report.Files.Count(f => f.State == PackFileState.Ok), report.ProblemLines.ToList());
    }

    public static bool Delete()
    {
        try
        {
            foreach (var f in Files)
            {
                var path = Path.Combine(InstallDir, f.Name);
                if (File.Exists(path)) File.Delete(path);
                if (File.Exists(path + ".partial")) File.Delete(path + ".partial");
            }
            // A staged archive a failed download left for a resume.
            if (File.Exists(StagedPath)) File.Delete(StagedPath);
            return true;
        }
        catch { return false; }
    }
}
