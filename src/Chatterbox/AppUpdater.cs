using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Chatterbox.Stt;

namespace Chatterbox;

// The latest published release, when it is newer than this build. After a
// check the file's size and hash come from its SIGNED manifest
// (ReleaseManifest), not from the release page.
public sealed record UpdateInfo(
    Version Version, string Tag, string Title, string Notes, string PageUrl,
    string AssetName, string AssetUrl, long AssetSize, string Sha256)
{
    public string ManifestUrl { get; init; } = "";
    public string SignatureUrl { get; init; } = "";
}

// What a check found: a newer release, or the latest version when this
// build is current, or why nothing could be determined.
public sealed record UpdateCheck(UpdateInfo? Update, Version? Latest, string? Error);

// In-app updates from the project's GitHub Releases page.
//
// Check: one request to the Releases API says what the latest release is.
// It counts as an update when its tag is a higher version than this build
// and it carries the single linux-x64 file with a manifest SIGNED by the
// publisher's key (ReleaseManifest, the same format and key as the Windows
// build) that names this product, this platform, that same version and
// that file. Install: the file is downloaded over HTTPS, stopped at the
// signed size, hashed against the signed SHA-256, given its executable bit
// and staged beside the running binary as Chatterbox.new; a marker records
// the pending update; the app exits and a helper (SwapHelper) does the
// swap AFTER the process is gone — the running binary kept as
// Chatterbox.old (a hard link, else a copy), then the new one renamed
// over its name in one atomic step, so the name always holds a whole
// program — then starts the new version. The new version keeps the backup
// until its page has connected (CommitUpdate); one that fails to get that
// far on RollbackAfterBoots starts in a row is put back (StartRollback).
// Either way the next start reports it in the boot log and a toast.
//
// Why not swap in place and then restart? A single-file .NET binary is
// its own assembly store: every assembly the app has not touched yet is
// read from the executable, by the path the host resolved at startup, at
// the moment it is first needed. Rename or replace that file while the
// process lives and the next first-time load fails (FileNotFoundException
// for a framework assembly) — verified on 1.7.1: the swap "worked" only
// as long as nothing new was loaded before the restart, which depends on
// what the session happened to do. So no managed code may run after the
// swap in the process being replaced; the helper is a /bin/sh script.
//
// Whichever path the app runs from is the path replaced: the app-grid
// install in ~/.local/share/Chatterbox/app, or a download run in place.
//
// Privacy: the request carries nothing but the app's name and version in
// its User-Agent, like every model download. The startup check is a
// setting, off by default; the manual check is a button press.
public sealed class AppUpdater
{
    public const string ExeName = "Chatterbox";
    private const int CheckTimeoutMs = 15_000;
    private const int MaxManifestBytes = 64 * 1024;
    // Generous for a ~45 MB release; a response beyond it is not ours.
    private const long MaxAssetBytes = 1L << 30;
    public const int RollbackAfterBoots = 2;
    private static readonly Regex AssetPattern = new(@"^Chatterbox-[^/]*-linux-x64$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // owner/name of the GitHub repository releases go to — set in the csproj
    // (<UpdateRepository>) and baked in as assembly metadata. Empty = no
    // update source: the Updates section says so and no request is ever made.
    public static string Repository { get; } =
        typeof(AppUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepository")?.Value?.Trim() ?? "";

    // Test hook (--update-url): the full URL of a "latest release" JSON
    // document that stands in for the GitHub API. Safe to leave in release
    // builds: whatever it points at must still carry a manifest signed by
    // the publisher's key.
    public static string? LatestReleaseUrlOverride { get; set; }

    // The key a release manifest must be signed with (tests use their own).
    public string PublicKeyPem { get; init; } = ReleaseManifest.PublisherPublicKeyPem;
    // Plain http is refused for anything but a test source.
    public bool AllowInsecureForTests { get; init; }

    public static string? DefaultReleaseUrl =>
        LatestReleaseUrlOverride ??
        (Repository.Length > 0 ? $"https://api.github.com/repos/{Repository}/releases/latest" : null);

    public static bool IsConfigured => DefaultReleaseUrl != null;

    // Three-part version of this build (the csproj <Version>).
    public static Version CurrentVersion { get; } =
        typeof(AppUpdater).Assembly.GetName().Version is { } v
            ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))
            : new Version(0, 0, 0);

    // No overall timeout (a slow download is fine) but a bounded connect:
    // a black-holed host must fail within half a minute, not sit at 0 %
    // for the kernel's SYN timeout, like every model download client.
    private static readonly HttpClient Shared =
        new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    // Identifies the app to GitHub by name and version (a User-Agent is
    // required by its API) — see SttModelManager.SetUserAgent.
    public static void SetUserAgent(string ua) =>
        Shared.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);

    // The mode the installed binary gets (LinuxInstaller gives its copy
    // the same): the user's rwx, everyone else's rx.
    private const UnixFileMode Executable =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly HttpClient _http;

    // The "latest release" document to ask; tests point it at a fake.
    public string? ReleaseUrl { get; init; } = DefaultReleaseUrl;
    // The running binary (tests point this at a temp file). Read once, at
    // construction: on Linux /proc/self/exe follows a rename, so after
    // Apply the process path would name the file renamed aside.
    public string ExePath { get; init; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);
    // Written when an update is applied, read and removed by the next start.
    public string MarkerPath { get; init; } = Path.Combine(SttPaths.DataDir, "update_applied.json");

    public AppUpdater(HttpClient? http = null) => _http = http ?? Shared;

    // "v1.6.1" / "1.6.1" / "1.6" → a three-part version; null when the tag
    // is not a version at all.
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim();
        if (s[0] is 'v' or 'V') s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var nums = new int[3];
        for (int i = 0; i < Math.Min(parts.Length, 3); i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i])) return null;
        return new Version(nums[0], nums[1], nums[2]);
    }

    // Reads a GitHub "release" JSON document. Throws FormatException with
    // the reason when it can't be used as an update.
    public static UpdateInfo ParseRelease(string json)
    {
        var j = JObject.Parse(json);
        var tag = j["tag_name"]?.ToString() ?? "";
        var version = ParseVersion(tag) ?? throw new FormatException($"release tag '{tag}' is not a version number");
        var assets = j["assets"] as JArray ?? new JArray();
        var asset = assets.FirstOrDefault(a => AssetPattern.IsMatch(a["name"]?.ToString() ?? ""))
            ?? throw new FormatException("the release has no Chatterbox-<version>-linux-x64 file");
        var url = asset["browser_download_url"]?.ToString() ?? "";
        if (url.Length == 0) throw new FormatException("the release's file has no download address");
        var assetName = asset["name"]!.ToString();
        string AssetUrl(string name) =>
            assets.FirstOrDefault(a => string.Equals(a["name"]?.ToString(), name, StringComparison.Ordinal))?["browser_download_url"]?.ToString()
            ?? "";
        var manifestUrl = AssetUrl(assetName + ReleaseManifest.ManifestSuffix);
        var signatureUrl = AssetUrl(assetName + ReleaseManifest.SignatureSuffix);
        if (manifestUrl.Length == 0 || signatureUrl.Length == 0)
            throw new FormatException("the release is not signed (no manifest beside the file), so it could not be verified");
        var notes = j["body"]?.ToString() ?? "";
        return new UpdateInfo(version, tag, j["name"]?.ToString() is { Length: > 0 } name ? name : tag, notes,
            j["html_url"]?.ToString() ?? "", assetName, url, asset["size"]?.Value<long>() ?? 0, "")
        { ManifestUrl = manifestUrl, SignatureUrl = signatureUrl };
    }

    // One request. Never throws: the result says what happened.
    public async Task<UpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        var url = ReleaseUrl;
        if (url == null) return new UpdateCheck(null, null, "no update source is configured in this build");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeoutMs);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheck(null, null, "GitHub shows no release — none has been published yet, or the repository is still private");
            if (!response.IsSuccessStatusCode)
                return new UpdateCheck(null, null, $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}");
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var release = ParseRelease(json);
            if (release.Version <= CurrentVersion) return new UpdateCheck(null, release.Version, null);
            // Only a release the publisher signed counts as an update.
            var manifestBytes = await GetSmallAsync(release.ManifestUrl, timeout.Token).ConfigureAwait(false);
            var signature = System.Text.Encoding.ASCII.GetString(await GetSmallAsync(release.SignatureUrl, timeout.Token).ConfigureAwait(false));
            var signed = ApplyManifest(release, ReleaseManifest.Verify(manifestBytes, signature, PublicKeyPem));
            return new UpdateCheck(signed, signed.Version, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateCheck(null, null, $"no answer from GitHub within {CheckTimeoutMs / 1000} s");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheck(null, null, "check cancelled");
        }
        catch (Exception ex)
        {
            return new UpdateCheck(null, null, ex.Message);
        }
    }

    // The manifest must describe exactly this release of this product for
    // this platform; its size and hash then replace the release page's. The
    // Linux release is the program itself, so the manifest's file and
    // program entries must agree.
    internal static UpdateInfo ApplyManifest(UpdateInfo release, ReleaseManifest m)
    {
        if (m.Product != ReleaseManifest.ProductName) throw new FormatException($"the signed manifest is for {m.Product}, not Chatterbox");
        if (m.Platform != ReleaseManifest.LinuxPlatform) throw new FormatException($"the signed manifest is for {m.Platform}, not Linux");
        if (m.Version != release.Version) throw new FormatException($"the release says {release.Version.ToString(3)} but its signed manifest says {m.Version.ToString(3)}");
        if (m.Asset != release.AssetName) throw new FormatException("the signed manifest names a different file than the release offers");
        if (m.Exe != ExeName) throw new FormatException($"the signed manifest's program is {m.Exe}, not {ExeName}");
        if (m.ExeSize != m.Size || m.ExeSha256 != m.Sha256) throw new FormatException("the signed manifest describes a packaged program, not the Linux file");
        if (release.AssetSize > 0 && release.AssetSize != m.Size) throw new FormatException("the release's file size does not match its signed manifest");
        if (m.Size > MaxAssetBytes) throw new FormatException("the release is implausibly large");
        return release with { AssetSize = m.Size, Sha256 = m.Sha256 };
    }

    private async Task<byte[]> GetSmallAsync(string url, CancellationToken ct)
    {
        CheckUrl(url);
        using var response = await SttDownload.GetForHeadersAsync(_http, url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        CheckUrl(response.RequestMessage?.RequestUri?.ToString() ?? url);
        await using var s = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxManifestBytes) throw new FormatException("the release manifest is too large");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    // Every update request and every redirect it ends at must be HTTPS
    // (the signature is the real guarantee; this keeps the transfer private
    // and refuses a downgraded source early). Plain http to this machine
    // itself (127.0.0.1, ::1, localhost) is allowed: nothing on the network
    // can see or change it, and it is how a local test release is served
    // (--update-url, docs/TEST_CHECKLIST.md) — still signature-checked.
    private void CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) throw new FormatException("the release has a malformed download address");
        if (u.Scheme == Uri.UriSchemeHttps) return;
        if (u.Scheme == Uri.UriSchemeHttp && (AllowInsecureForTests || u.IsLoopback)) return;
        throw new FormatException("the release's download address is not HTTPS");
    }

    public static string FileSha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    // Downloads the release file into <data dir>/updates, verifies it
    // against the signed manifest's size and SHA-256, gives it the
    // executable bit and stages it beside the running binary as
    // Chatterbox.new. Returns that path, or the error.
    public async Task<(string? StagedExe, string? Error)> DownloadAsync(
        UpdateInfo update, Action<long, long> onProgress, CancellationToken ct = default)
    {
        var appDir = Path.GetDirectoryName(ExePath)!;
        var staged = ExePath + ".new";
        var tempDir = Path.Combine(Path.GetDirectoryName(MarkerPath)!, "updates");
        // A name of our own, not one taken from the release metadata.
        var tempFile = SttDownload.NewStagingPath(tempDir, "update", ".partial");
        try
        {
            if (update.Sha256.Length != 64 || update.AssetSize <= 0)
                return (null, "the update was not verified against a signed manifest — check for updates again");
            CheckUrl(update.AssetUrl);
            Directory.CreateDirectory(tempDir);
            using var response = await SttDownload.GetForHeadersAsync(_http, update.AssetUrl, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            CheckUrl(response.RequestMessage?.RequestUri?.ToString() ?? update.AssetUrl);
            long total = update.AssetSize;
            SttDownload.EnsureFreeSpace(tempDir, Math.Max(total, 1) * 2);
            SttDownload.EnsureFreeSpace(appDir, Math.Max(total, 1) * 2);

            using var sha = SHA256.Create();
            long received;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // More bytes than the signed size: stop at once, not at EOF.
                try
                {
                    received = await SttDownload.CopyAsync(source, target, sha, got => onProgress(got, total), ct,
                        maxBytes: total).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    return (null, $"the download is larger than the signed size ({total} bytes) — nothing was installed");
                }
            }
            if (received != update.AssetSize)
                return (null, $"size mismatch ({received} vs {update.AssetSize} bytes)");
            var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            if (hash != update.Sha256)
                return (null, "SHA-256 mismatch — the download is corrupt or the release was changed; nothing was installed");

            // A download never carries an executable bit; the staged copy
            // gets the installed binary's mode before it takes the name.
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tempFile, Executable);
            SttDownload.RejectReparsePoint(staged);
            File.Move(tempFile, staged, overwrite: true);
            _stagedSha = update.Sha256;
            return (staged, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "download cancelled");
        }
        catch (Exception ex)
        {
            return (null, $"download failed — {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    // The staged binary waiting beside the running one, once PrepareSwap
    // accepted it; null until then. Program hands it to the swap helper
    // when the window has closed.
    public string? PendingSwap { get; private set; }
    private string? _stagedSha;   // what the staged binary must hash to (from the signed manifest)

    // Accepts the staged binary for the swap: checks it is there and can
    // take the running file's place (same folder, writable), records the
    // pending update in the marker the next start reads, and remembers the
    // file as PendingSwap. The renames themselves happen in SwapHelper
    // after this process has exited — see the note at the top. Returns the
    // error, or null. expectedSha: what the staged binary must hash to;
    // defaults to what the last DownloadAsync verified against the signed
    // manifest.
    public string? PrepareSwap(string stagedExe, Version to, string? expectedSha = null)
    {
        expectedSha ??= _stagedSha;
        try
        {
            if (!File.Exists(stagedExe)) return "the downloaded file is gone";
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(stagedExe)), Path.GetDirectoryName(Path.GetFullPath(ExePath)), StringComparison.Ordinal))
                return "the downloaded file is not beside the running binary";
            // It is about to be run: it must still be the file that was verified.
            if (expectedSha == null || FileSha256(stagedExe) != expectedSha)
                return "the downloaded file changed after it was verified";
            // The helper's mv needs the folder, not the file, to be
            // writable; say so now rather than fail silently after exit.
            var dir = Path.GetDirectoryName(Path.GetFullPath(ExePath))!;
            if (!SttPaths.IsWritable(dir)) return $"{dir} is not writable";
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, JsonConvert.SerializeObject(new
            {
                from = CurrentVersion.ToString(3),
                to = to.ToString(3),
                at = DateTime.UtcNow.ToString("o"),
                boots = 0,
            }));
            PendingSwap = stagedExe;
            return null;
        }
        catch (Exception ex)
        {
            return $"could not replace {ExePath} — {ex.Message}";
        }
    }

    // The helper, as a /bin/sh script. Positional parameters: the binary's
    // path, the pid to outlive, 1 to start the binary afterwards (0 to stop
    // after the swap), the file to put in place (the staged .new for an
    // update, the .old backup for a rollback), 1 to keep the current binary
    // as .old first, then the arguments for that start. It waits for the
    // process to be gone, bounded — and when it is still there after a
    // minute it changes nothing and starts nothing: a binary is never
    // replaced under a running process (its next start reports that the
    // update did not happen). A half-done swap of an older helper (only the
    // .old left) is put right first. The backup is a hard link (a copy
    // where links are refused); then ONE rename(2) puts the new file under
    // the real name, atomically: whatever moment the power goes, the name
    // holds the old program or the new one, never nothing. No backup, no
    // swap. Nothing of it runs inside the process being replaced. Paths
    // travel as parameters, never inside the script text, so no quoting
    // can go wrong.
    public const string SwapScript =
        "exe=\"$1\"; pid=\"$2\"; relaunch=\"$3\"; src=\"$4\"; backup=\"$5\"; shift 5\n" +
        "n=0\n" +
        "while [ \"$n\" -lt 300 ] && kill -0 \"$pid\" 2>/dev/null; do sleep 0.2; n=$((n+1)); done\n" +
        "if kill -0 \"$pid\" 2>/dev/null; then exit 1; fi\n" +
        "if [ ! -e \"$exe\" ] && [ -f \"$exe.old\" ]; then mv -f \"$exe.old\" \"$exe\"; fi\n" +
        "if [ -f \"$src\" ]; then\n" +
        "  ok=1\n" +
        "  if [ \"$backup\" = 1 ] && [ -f \"$exe\" ]; then\n" +
        "    rm -f \"$exe.old\"\n" +
        "    ln -f \"$exe\" \"$exe.old\" 2>/dev/null || cp -p \"$exe\" \"$exe.old\" || ok=0\n" +
        "  fi\n" +
        "  if [ \"$ok\" = 1 ]; then mv -f \"$src\" \"$exe\"; fi\n" +
        "fi\n" +
        "if [ \"$relaunch\" = 1 ]; then exec \"$exe\" \"$@\"; fi\n" +
        "exit 0\n";

    // The helper's start info: /bin/sh with the script and its parameters.
    // Public so a test can run the real thing against a fake binary.
    // source: the file to put in place (default: the staged .new); backup:
    // keep the current binary as .old first.
    public static ProcessStartInfo SwapHelper(string exe, int waitForPid, bool relaunch, IEnumerable<string> relaunchArgs,
        string? source = null, bool backup = true)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(SwapScript);
        psi.ArgumentList.Add("chatterbox-update");   // $0
        psi.ArgumentList.Add(exe);
        psi.ArgumentList.Add(waitForPid.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(relaunch ? "1" : "0");
        psi.ArgumentList.Add(source ?? exe + ".new");
        psi.ArgumentList.Add(backup ? "1" : "0");
        foreach (var a in relaunchArgs) psi.ArgumentList.Add(a);
        LinuxHost.StripSteamPreload(psi);
        return psi;
    }

    // Starts the helper for this process; it does its work once the
    // process has exited. Returns the error, or null.
    public static string? StartSwapHelper(string exe, bool relaunch, IEnumerable<string> relaunchArgs,
        string? source = null, bool backup = true)
    {
        try
        {
            Process.Start(SwapHelper(exe, Environment.ProcessId, relaunch, relaunchArgs, source, backup))?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // Called at boot. Clears what an earlier update left behind and reports
    // the update the previous start finished, if any. The backup of the
    // replaced binary (.old) is KEPT while the update is unconfirmed: the
    // new version confirms itself once its page has connected
    // (CommitUpdate); one that never gets that far is rolled back
    // (ShouldRollBack).
    public string? FinishPendingUpdate()
    {
        try { if (File.Exists(ExePath + ".new")) File.Delete(ExePath + ".new"); }
        catch { /* not ours to remove — the next start tries again */ }
        try
        {
            if (!File.Exists(MarkerPath))
            {
                // No update pending: a stray backup is from a confirmed one.
                try { if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old"); } catch { }
                return null;
            }
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            var from = marker["from"]?.ToString() ?? "?";
            var to = marker["to"]?.ToString() ?? "?";
            var now = CurrentVersion.ToString(3);
            bool rolledBack = marker["rolledBack"]?.Value<bool>() == true;
            if (rolledBack || now != to)
            {
                File.Delete(MarkerPath);
                try { if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old"); } catch { }
                return rolledBack
                    ? $"the update to {to} did not start properly, so version {now} was put back"
                    : $"update to {to} was prepared, but this is version {now} — the file was not swapped";
            }
            int boots = (marker["boots"]?.Value<int>() ?? 0) + 1;
            marker["boots"] = boots;
            File.WriteAllText(MarkerPath, marker.ToString());
            return boots == 1 ? $"updated from {from} to {to}" : null;
        }
        catch (Exception ex)
        {
            ErrorLog.WriteEntry("AppUpdater.Finish", ex);
            return null;
        }
    }

    // The new version reached its page: the update is confirmed, so the
    // marker and the backup go.
    public void CommitUpdate()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return;
            File.Delete(MarkerPath);
            if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old");
        }
        catch (Exception ex) { ErrorLog.WriteEntry("AppUpdater.Commit", ex); }
    }

    // This start is the one after RollbackAfterBoots starts of a new
    // version in a row whose page never connected, and the old binary is
    // still there.
    public bool ShouldRollBack()
    {
        try
        {
            if (!File.Exists(MarkerPath) || !File.Exists(ExePath + ".old")) return false;
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            return marker["to"]?.ToString() == CurrentVersion.ToString(3) &&
                   (marker["boots"]?.Value<int>() ?? 0) > RollbackAfterBoots;
        }
        catch { return false; }
    }

    // Puts the previous version back: the helper renames the backup over
    // this binary once this process has exited (no backup of the failed
    // version is kept) and starts the old version, which reads the marker
    // and says what happened. Returns the error, or null (the caller then
    // exits at once).
    public string? StartRollback(IEnumerable<string> relaunchArgs)
    {
        try
        {
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            marker["rolledBack"] = true;
            File.WriteAllText(MarkerPath, marker.ToString());
            return StartSwapHelper(ExePath, relaunch: true, relaunchArgs, source: ExePath + ".old", backup: false);
        }
        catch (Exception ex) { return ex.Message; }
    }
}
