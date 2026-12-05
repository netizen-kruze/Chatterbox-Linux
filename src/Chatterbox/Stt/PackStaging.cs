using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Chatterbox.Stt;

// What one pinned file of a downloaded pack looks like on disk.
public enum PackFileState { Ok, Missing, WrongSize, HashMismatch }

public sealed record PackFileReport(string Label, string Path, PackFileState State);

// The state of one pack, file by file. AnyPresent: some file of it is on
// disk, so a Verify must judge it (a pack that is absent altogether is
// simply not installed). Complete: every file is there and, when hashed,
// matches its pin.
public sealed record PackReport(string Id, string DisplayName, IReadOnlyList<PackFileReport> Files)
{
    public bool AnyPresent => Files.Any(f => f.State != PackFileState.Missing);
    public bool Complete => Files.All(f => f.State == PackFileState.Ok);
    public IEnumerable<PackFileReport> Problems => Files.Where(f => f.State != PackFileState.Ok);

    // "Parakeet engine (libonnxruntime.so: hash mismatch)" — one per problem.
    public IEnumerable<string> ProblemLines => Problems.Select(f => $"{DisplayName} ({f.Label}: {Describe(f.State)})");

    public static string Describe(PackFileState s) => s switch
    {
        PackFileState.Missing => "missing",
        PackFileState.WrongSize => "wrong size",
        PackFileState.HashMismatch => "hash mismatch",
        _ => "ok",
    };
}

// The install steps every native pack shares. A pack is installed as one
// generation: every file is extracted into a staging folder under the
// runtime root (the same filesystem as its destination, so the final
// moves are renames), verified against its pin there, and only then moved
// into the live folder, all together. The live files a generation
// replaces are renamed aside first and put back if any move fails, so a
// cancelled, failed or interrupted install leaves the previous good
// generation (or nothing) — never a mix the loader could pick up. Every
// step is a rename, never a write into a live file: a mapped library
// truncated in place is a SIGBUS for any process that has it loaded,
// while a renamed or unlinked one stays intact for it. An aside copy that
// could not be removed is cleared by Sweep at a later start.
public static class PackStaging
{
    public const string StagingDirName = ".pack-staging";
    public const string AsideSuffix = ".prev-gen";

    // Staging folders live under the runtime root (the data folder, where
    // every pack installs), so committing a generation is a set of renames.
    public static string Root => SttPaths.RuntimeRoot;

    // One file of a pack: where it goes, what it is called in reports, and
    // its pin.
    public sealed record PinnedFile(string Label, string FinalPath, long Size, string Sha256);

    public static PackFileState Check(string path, long size, string sha256, bool hash)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return PackFileState.Missing;
            if (fi.Length != size) return PackFileState.WrongSize;
            if (hash && SttModelManager.ComputeSha256(path) != sha256) return PackFileState.HashMismatch;
            return PackFileState.Ok;
        }
        catch { return PackFileState.Missing; }
    }

    // hash=false checks presence and size only (cheap enough for the UI);
    // Verify asks with hash=true.
    public static PackReport Inspect(string id, string displayName, IEnumerable<PinnedFile> files, bool hash) =>
        new(id, displayName, files.Select(f => new PackFileReport(f.Label, f.FinalPath, Check(f.FinalPath, f.Size, f.Sha256, hash))).ToList());

    // The staging folder for a pack's generation, under root.
    public static string StagingDir(string root, string packId) => Path.Combine(root, StagingDirName, packId);

    // Where the staged copy of a file waits: the staging folder plus its
    // path relative to the pack's install root (so subfolders keep apart).
    public static string StagedPathFor(string stagingDir, string root, string finalPath) =>
        Path.Combine(stagingDir, Path.GetRelativePath(root, finalPath));

    // Extracts each named archive entry into the staging folder and checks
    // it against its pin there. An entry whose declared size is not the
    // pinned one is refused before a byte is written (no oversized
    // extraction). Adds the (staged, final) pairs to `into`; returns null,
    // or the problem in words ("libonnxruntime.so missing from the package").
    public static string? ExtractVerified(string zipPath, IEnumerable<(string Entry, PinnedFile File)> files,
        string stagingDir, string root, List<(string Staged, string Final)> into, System.Threading.CancellationToken ct)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var (entryName, file) in files)
        {
            ct.ThrowIfCancellationRequested();
            var entry = zip.GetEntry(entryName);
            if (entry == null) return $"{file.Label} missing from the package";
            if (entry.Length != file.Size) return $"{file.Label} has the wrong size in the package";
            var staged = StagedPathFor(stagingDir, root, file.FinalPath);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            SttDownload.RejectReparsePoint(staged);
            System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, staged, overwrite: true);
            if (Check(staged, file.Size, file.Sha256, hash: true) != PackFileState.Ok)
            {
                TryDelete(staged);
                return $"{file.Label} failed verification";
            }
            into.Add((staged, file.FinalPath));
        }
        return null;
    }

    // Moves a verified generation into place: every (staged, final) pair or
    // none. Throws on failure after putting the previous files back.
    public static void Commit(IReadOnlyList<(string Staged, string Final)> files)
    {
        foreach (var (staged, _) in files)
            if (!File.Exists(staged)) throw new IOException($"{Path.GetFileName(staged)} is not staged");

        var asides = new List<(string Final, string Aside)>();
        var placed = new List<string>();
        try
        {
            foreach (var (_, final) in files)
            {
                SttDownload.RejectReparsePoint(final);
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                if (!File.Exists(final)) continue;
                var aside = final + AsideSuffix;
                if (File.Exists(aside)) TryDelete(aside);
                if (File.Exists(aside)) aside = final + "." + Guid.NewGuid().ToString("N")[..8] + AsideSuffix;
                File.Move(final, aside);
                asides.Add((final, aside));
            }
            foreach (var (staged, final) in files)
            {
                File.Move(staged, final);
                placed.Add(final);
            }
        }
        catch
        {
            foreach (var final in placed) TryDelete(final);
            foreach (var (final, aside) in asides)
            {
                try { if (!File.Exists(final)) File.Move(aside, final); } catch { }
            }
            throw;
        }
        // The previous generation is no longer needed; a loaded library
        // stays renamed aside until Sweep gets it.
        foreach (var (_, aside) in asides) TryDelete(aside);
    }

    // Clears the previous-generation copies earlier installs could only set
    // aside (they were loaded at the time). Staging folders are left alone:
    // the GPU pack reuses parts an interrupted attempt already verified,
    // and the small packs clear their own staging when an install starts.
    // Call at startup, before anything from the folders is loaded.
    //
    // Packs install only under the runtime root's runtimes folder; the
    // root itself (the data folder) is looked at only at its top level,
    // never walked through (it holds the models).
    public static void Sweep(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var flat = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var stray in Directory.EnumerateFiles(root, "*" + AsideSuffix, flat))
                TryDelete(stray);
            var runtimes = Path.Combine(root, "runtimes");
            if (!Directory.Exists(runtimes)) return;
            var deep = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var stray in Directory.EnumerateFiles(runtimes, "*" + AsideSuffix, deep))
                TryDelete(stray);
        }
        catch { }
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
