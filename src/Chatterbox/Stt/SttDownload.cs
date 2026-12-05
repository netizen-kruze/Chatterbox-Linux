using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Chatterbox.Stt;

// Shared by the model and pack downloads (and reusable by the updater): a
// server that never answers fails after HeaderTimeoutMs, a stalled transfer
// fails after IdleTimeoutMs without a byte instead of hanging forever behind
// a Cancel button, a body longer than promised is cut off the moment it
// overruns instead of filling the disk, and a download is refused up front
// when the disk can't hold it.
public static class SttDownload
{
    public const int IdleTimeoutMs = 60_000;
    public const int HeaderTimeoutMs = 30_000;

    // Overridable by tests only: real timeouts would make them slow.
    internal static int IdleTimeoutOverrideMs { get; set; }
    internal static int HeaderTimeoutOverrideMs { get; set; }
    private static int Idle => IdleTimeoutOverrideMs > 0 ? IdleTimeoutOverrideMs : IdleTimeoutMs;
    private static int Header => HeaderTimeoutOverrideMs > 0 ? HeaderTimeoutOverrideMs : HeaderTimeoutMs;

    // Sends the request and waits for the response headers only, at most
    // HeaderTimeoutMs (the connect timeout of each client covers only the
    // TCP/TLS handshake; a server that accepts and then says nothing would
    // otherwise hold the download forever). The body is read by the caller.
    public static async Task<HttpResponseMessage> SendForHeadersAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Header);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"the server did not answer within {Header / 1000} s — check the connection and try again");
        }
    }

    public static Task<HttpResponseMessage> GetForHeadersAsync(HttpClient http, string url, CancellationToken ct) =>
        SendForHeadersAsync(http, new HttpRequestMessage(HttpMethod.Get, url), ct);

    // Copies source to target while hashing, reporting cumulative bytes.
    // maxBytes: the most the body may carry; one byte more fails the copy
    // with InvalidDataException before that byte is written.
    public static async Task<long> CopyAsync(Stream source, Stream target, SHA256 sha,
        Action<long> progress, CancellationToken ct, long maxBytes = long.MaxValue)
    {
        var buffer = new byte[256 * 1024];
        long received = 0;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(Idle);
            int read;
            try
            {
                read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no data received for {Idle / 1000} s — check the connection and try again");
            }
            if (read <= 0) break;
            if (received + read > maxBytes)
                throw new InvalidDataException($"the server sent more than the expected {maxBytes} bytes — download refused");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sha.TransformBlock(buffer, 0, read, null, 0);
            received += read;
            progress(received);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return received;
    }

    // A 206 answer continues the file only when it starts exactly where
    // the partial file ends (and, when the server says how long the whole
    // is, that length is the expected one). Anything else would splice
    // bytes from the wrong offset into the file.
    internal static bool RangeContinues(HttpResponseMessage response, long have, long expectedSize)
    {
        var range = response.Content.Headers.ContentRange;
        if (range == null || !range.HasRange || range.From != have) return false;
        if (range.HasLength && range.Length != expectedSize) return false;
        if (range.To is { } to && to >= expectedSize) return false;
        return true;
    }

    // Fetches url into partialPath, continuing a previous attempt when one
    // is there and the server honours Range (Hugging Face, nuget.org and
    // PyPI's CDN all do), hashing the whole file either way. Returns the
    // bytes now in the file; the caller checks size and hash and keeps the
    // partial file on a plain failure so the next try picks it up. A body
    // that runs past expectedSize fails (InvalidDataException) before the
    // excess is written.
    public static async Task<long> ResumableDownloadAsync(HttpClient http, string url, string partialPath, long expectedSize,
        SHA256 sha, Action<long> progress, CancellationToken ct)
    {
        RejectReparsePoint(partialPath);
        long have = 0;
        try
        {
            var fi = new FileInfo(partialPath);
            if (fi.Exists && fi.Length > 0 && fi.Length < expectedSize) have = fi.Length;
        }
        catch { }

        HttpResponseMessage? response = null;
        try
        {
            if (have > 0)
            {
                var ranged = new HttpRequestMessage(HttpMethod.Get, url);
                ranged.Headers.Range = new RangeHeaderValue(have, null);
                response = await SendForHeadersAsync(http, ranged, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.PartialContent && !RangeContinues(response, have, expectedSize))
                {
                    // A range the file cannot be continued from: ask for the
                    // whole thing instead of splicing in the wrong bytes.
                    response.Dispose();
                    response = null;
                }
            }
            if (response == null)
            {
                have = 0;
                response = await GetForHeadersAsync(http, url, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            bool resumed = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (!resumed) have = 0;
            // A plain answer that announces more than the file can be is
            // refused before a byte is stored.
            if (!resumed && response.Content.Headers.ContentLength is { } announced && announced > expectedSize)
                throw new InvalidDataException($"the server offers {announced} bytes where {expectedSize} were expected — download refused");

            await using var target = new FileStream(partialPath, resumed ? FileMode.Open : FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            if (resumed)
            {
                var buffer = new byte[256 * 1024];
                long hashed = 0;
                while (hashed < have)
                {
                    int n = await target.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, have - hashed)), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    hashed += n;
                }
                have = hashed;
                target.SetLength(have);
                target.Position = have;
            }
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            long got = await CopyAsync(source, target, sha, n => progress(have + n), ct, expectedSize - have).ConfigureAwait(false);
            return have + got;
        }
        finally
        {
            response?.Dispose();
        }
    }

    // A plain (non-resumable) download of at most maxBytes into a file this
    // call creates. Returns the bytes written; the caller checks the hash.
    public static async Task<long> DownloadToFileAsync(HttpClient http, string url, string path, long maxBytes,
        SHA256 sha, Action<long> progress, CancellationToken ct)
    {
        RejectReparsePoint(path);
        using var response = await GetForHeadersAsync(http, url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } announced && announced > maxBytes)
            throw new InvalidDataException($"the server offers {announced} bytes where at most {maxBytes} were expected — download refused");
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        return await CopyAsync(source, target, sha, progress, ct, maxBytes).ConfigureAwait(false);
    }

    // A file name for a staged download that comes from this app, never
    // from anything a server said: prefix + random part + suffix, in dir.
    public static string NewStagingPath(string dir, string prefix, string suffix) =>
        Path.Combine(dir, $"{prefix}-{Guid.NewGuid():N}{suffix}");

    // Refuses to write through a symbolic link or junction planted where a
    // staged download or an installed file goes: the file must land where
    // the app put it. Only links count (LinkTarget) — OneDrive and other
    // cloud folders mark ordinary files and folders as reparse points too,
    // and an app run from the Desktop must keep working. The folder itself
    // is the user's choice and is not judged.
    public static void RejectReparsePoint(string path)
    {
        string? target;
        try { target = new FileInfo(Path.GetFullPath(path)).LinkTarget; }
        catch { return; /* an unreadable attribute is not a link */ }
        if (target != null)
            throw new IOException($"{Path.GetFileName(path)} is a link to {target}, not a file — refusing to write through it");
    }

    // Throws an IOException in plain words when the target drive lacks room.
    public static void EnsureFreeSpace(string directory, long bytesNeeded)
    {
        string root;
        long free;
        try
        {
            var full = Path.GetFullPath(directory);
            root = Path.GetPathRoot(full) ?? "";
            if (root.Length == 0) return;
            // The mount that matters is the folder's own (home is often its
            // own filesystem); DriveInfo answers for any existing directory.
            if (OperatingSystem.IsLinux()) { Directory.CreateDirectory(full); root = full; }
            free = new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return; } // unusual drive layout — let the download try
        if (free < bytesNeeded)
            throw new IOException(
                $"not enough space in {root}: needs {bytesNeeded / 1_000_000} MB free, has {free / 1_000_000} MB");
    }
}
