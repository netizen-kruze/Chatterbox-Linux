using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

namespace Chatterbox.Stt;

// App settings, one JSON file in the data folder. Property names are part of
// the on-disk format — existing files keep loading across releases.
public class SttSettings
{
    // The file lives in SttPaths.DataDir (stt_settings.json).

    public int InputDeviceIndex { get => _inputDeviceIndex; set { _inputDeviceIndex = value; Touch(); } }
    public string InputDeviceName { get => _inputDeviceName; set { _inputDeviceName = value; Touch(); } }
    public string Engine { get => _engine; set { _engine = value; Touch(); } }                  // "parakeet" | "whisper"
    public string WhisperModel { get => _whisperModel; set { _whisperModel = value; Touch(); } }  // ggml file name; "" = auto by hardware tier
    public int IntervalMs { get => _intervalMs; set { _intervalMs = value; Touch(); } }           // VRChat's rate floor; clamped to >= 1000 on use
    public bool TypingIndicator { get => _typingIndicator; set { _typingIndicator = value; Touch(); } }
    public bool NameBoost { get => _nameBoost; set { _nameBoost = value; Touch(); } }             // experimental name recognition
    public int NewLineGapMs { get => _newLineGapMs; set { _newLineGapMs = value; Touch(); } }     // + ~700 ms VAD ≈ 3 s pause
    public int ClearGapMs { get => _clearGapMs; set { _clearGapMs = value; Touch(); } }           // ≈ VRChat bubble fade

    // Auto-start: captions run while any listed player is in the instance.
    public bool AutoStartEnabled { get => _autoStartEnabled; set { _autoStartEnabled = value; Touch(); } }
    public List<AutoFriend> AutoStartFriends { get => _autoStartFriends; set { _autoStartFriends = value; Touch(); } }

    // Ask GitHub for a newer release once at startup (AppUpdater). Off by
    // default: without it the app never goes online unasked.
    public bool CheckUpdatesAtStartup { get => _checkUpdatesAtStartup; set { _checkUpdatesAtStartup = value; Touch(); } }
    // Translation (Settings → Translation): finished captions are translated
    // on this machine before they reach the chatbox. Off by default; needs
    // the translation model and engine pack from the Models screen.
    public bool TranslateEnabled { get => _translateEnabled; set { _translateEnabled = value; Touch(); } }
    public string TranslateTarget { get => _translateTarget; set { _translateTarget = value; Touch(); } }                 // LlamaTranslator.Languages code
    public bool TranslateShowOriginal { get => _translateShowOriginal; set { _translateShowOriginal = value; Touch(); } } // chatbox: translation + (original)

    private int _inputDeviceIndex = 0;
    private string _inputDeviceName = "";
    private string _engine = "parakeet";
    private string _whisperModel = "";
    private int _intervalMs = 1000;
    private bool _typingIndicator = true;
    private bool _nameBoost = false;
    private int _newLineGapMs = 2300;
    private int _clearGapMs = 30_000;
    private bool _autoStartEnabled = false;
    private List<AutoFriend> _autoStartFriends = new();
    private bool _checkUpdatesAtStartup = true;
    private bool _translateEnabled = false;
    private string _translateTarget = "ja";
    private bool _translateShowOriginal = false;

    public class AutoFriend
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    // Which settings were explicitly set since this object was loaded. A
    // provisional boot merges exactly these over the real file when it
    // appears — "differs from the default" could not tell an edit back to
    // the default value from no edit at all. Never on disk (private).
    private readonly HashSet<string> _touched = new();
    private void Touch([CallerMemberName] string name = "") { lock (_touched) _touched.Add(name); }
    internal IReadOnlyCollection<string> Touched { get { lock (_touched) return _touched.ToArray(); } }
    private void ClearTouched() { lock (_touched) _touched.Clear(); }

    private static readonly JsonSerializerOptions OnDisk = new() { WriteIndented = true };

    // Tests point this at a temp file.
    internal static string? PathOverride { get; set; }

    // How the last Load() resolved — shown in last_boot.log for support.
    public static string LastLoadSource { get; private set; } = "not loaded";

    // Set by Load(): the file was simply absent (as opposed to unreadable).
    private static bool _lastLoadMissing;

    // Set by Load() when the primary file was unreadable or invalid and the
    // settings came from elsewhere. The next Save must not let File.Replace
    // turn that bad primary into the new .bak (the last good copy).
    private static bool _primaryUntrusted;

    // PROVISIONAL DEFAULTS. A returning user whose settings file is missing
    // at boot is unusual (a sync or backup tool restoring the folder late,
    // a profile that is slow to mount). Rather than silently adopting
    // defaults — and burying the real file with the next save — the app
    // waits briefly, then runs with defaults marked provisional: nothing is
    // written to disk, and it keeps re-checking for a few minutes; the
    // moment the real file is readable it is reloaded, with any changes
    // made meanwhile kept on top.
    public static bool ProvisionalDefaults { get; private set; }
    public static int LastLoadWaitMs { get; private set; }
    public static event Action? Recovered;

    // "Has this user run the app before?" lives outside the data folder so
    // it stays answerable when the folder itself is what's invisible.
    // ~/.config/Chatterbox/last-run-version (XDG_CONFIG_HOME) — deliberately
    // outside the data folder.
    internal static string MarkerPath => Path.Combine(LinuxHost.ConfigHome, "Chatterbox", "last-run-version");
    internal static bool? HasRunBeforeOverride { get; set; }

    public static bool HasRunBefore()
    {
        if (HasRunBeforeOverride is bool o) return o;
        try { return File.Exists(MarkerPath); }
        catch { return false; }
    }

    public static void MarkHasRun(string version)
    {
        if (HasRunBeforeOverride != null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, version + Environment.NewLine);
        }
        catch { /* best effort */ }
    }

    private static string SettingsPath => PathOverride ?? Path.Combine(SttPaths.DataDir, "stt_settings.json");
    // Changes made while provisional, kept at exit instead of written over
    // a settings file that may yet reappear (KeepProvisionalChangesAtExit).
    private static string PendingPath => SettingsPath + ".pending";

    // Whether a settings file exists at all (the provisional-defaults logic
    // treats "ran before, no file" as a file that is momentarily invisible).
    public static bool FileExists => File.Exists(SettingsPath);

    // Whether the data folder was there when the process started — the
    // host records it first thing (Program), because the instance lock, the
    // boot sentinel and the error log create the folder before the settings
    // are loaded and would otherwise hide a folder the user deleted to reset
    // the app. Unset (tests, or a host that never records it): looked up at
    // load.
    public static bool? DataDirExistedAtBoot { get; set; }

    // Load, waiting up to `budget` for a "missing" file to show up when this
    // user has run the app before (see ProvisionalDefaults). First runs
    // never wait.
    public static SttSettings LoadWithRetry(TimeSpan budget)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // "Ran before" only counts when the data folder itself existed at
        // boot: a folder deleted to reset the app is a first run again, not
        // a momentarily unmounted disk.
        bool dataDirExisted = DataDirExistedAtBoot ?? Directory.Exists(Path.GetDirectoryName(SettingsPath)!);
        bool ranBefore = HasRunBefore() && dataDirExisted;
        while (true)
        {
            var s = Load();
            if (!_lastLoadMissing || !ranBefore)
            {
                ProvisionalDefaults = false;
                LastLoadWaitMs = (int)sw.ElapsedMilliseconds;
                return s;
            }
            if (sw.Elapsed >= budget)
            {
                ProvisionalDefaults = true;
                LastLoadWaitMs = (int)sw.ElapsedMilliseconds;
                LastLoadSource = $"PROVISIONAL defaults — this user has run the app before, but the settings file was not visible for {sw.ElapsedMilliseconds} ms after start; still watching for it";
                ErrorLog.WriteNote("SttSettings.Load", LastLoadSource);
                return s;
            }
            Thread.Sleep(250);
        }
    }

    // While provisional: if the real file is readable now, adopt it — with
    // the fields explicitly set since boot applied on top — and write it
    // back only if something changed.
    public bool TryRecoverFromDisk()
    {
        if (!ProvisionalDefaults) return false;
        var path = SettingsPath;
        if (!File.Exists(path)) return false;
        SttSettings disk;
        try
        {
            disk = Parse(File.ReadAllText(path), out var problem)
                   ?? throw new InvalidDataException(problem ?? "settings file is not usable");
        }
        catch (Exception ex) { ErrorLog.WriteEntry("SttSettings.TryRecoverFromDisk", ex); return false; }

        var touched = Touched;
        bool changed = ApplyTouched(this, disk, touched);
        CopyFrom(disk);
        ClearTouched();
        ProvisionalDefaults = false;
        LastLoadSource = "settings file (recovered after boot — it was not visible at start)";
        ErrorLog.WriteNote("SttSettings",
            $"settings file became readable after boot; reloaded ({AutoStartFriends.Count} auto-start player(s))" +
            (changed ? ", kept the changes made meanwhile" : ""));
        if (changed) Save();
        Recovered?.Invoke();
        return true;
    }

    // Puts every field `from` had explicitly set onto `into`. The watch list
    // is a union: while provisional it started empty, so whatever is in it
    // was added by the user and must not erase the real file's players.
    // Returns whether anything was applied.
    private static bool ApplyTouched(SttSettings from, SttSettings into, IReadOnlyCollection<string> touched)
    {
        bool changed = false;
        foreach (var name in touched)
        {
            changed = true;
            switch (name)
            {
                case nameof(InputDeviceIndex): into.InputDeviceIndex = from.InputDeviceIndex; break;
                case nameof(InputDeviceName): into.InputDeviceName = from.InputDeviceName; break;
                case nameof(Engine): into.Engine = from.Engine; break;
                case nameof(WhisperModel): into.WhisperModel = from.WhisperModel; break;
                case nameof(IntervalMs): into.IntervalMs = from.IntervalMs; break;
                case nameof(TypingIndicator): into.TypingIndicator = from.TypingIndicator; break;
                case nameof(NameBoost): into.NameBoost = from.NameBoost; break;
                case nameof(NewLineGapMs): into.NewLineGapMs = from.NewLineGapMs; break;
                case nameof(ClearGapMs): into.ClearGapMs = from.ClearGapMs; break;
                case nameof(AutoStartEnabled): into.AutoStartEnabled = from.AutoStartEnabled; break;
                case nameof(CheckUpdatesAtStartup): into.CheckUpdatesAtStartup = from.CheckUpdatesAtStartup; break;
                case nameof(TranslateEnabled): into.TranslateEnabled = from.TranslateEnabled; break;
                case nameof(TranslateTarget): into.TranslateTarget = from.TranslateTarget; break;
                case nameof(TranslateShowOriginal): into.TranslateShowOriginal = from.TranslateShowOriginal; break;
                case nameof(AutoStartFriends): break;   // below
                default: changed = false; break;
            }
        }
        // The list can also change in place (Add) without its setter.
        foreach (var f in from.AutoStartFriends ?? new List<AutoFriend>())
            if (!into.AutoStartFriends.Any(d => d.Id == f.Id && d.Name == f.Name))
            { into.AutoStartFriends.Add(f); changed = true; }
        return changed;
    }

    // Provisional state has lasted long enough to be trusted as real: the
    // file is genuinely gone (or never existed — a first run that changed
    // nothing). Write what we have, so the next start finds a file instead
    // of waiting again. (Not for exit: see KeepProvisionalChangesAtExit.)
    public void GiveUpProvisional()
    {
        if (!ProvisionalDefaults) return;
        ProvisionalDefaults = false;
        LastLoadSource = "defaults — settings file never became visible after boot";
        Save();
    }

    // At exit while still provisional. The real file may only be late (a
    // sync tool restoring the folder): writing defaults now would bury it.
    // So the real file is adopted if it has appeared; otherwise only the
    // fields the user actually set are kept, in stt_settings.json.pending,
    // which the next Load applies over whatever file it finds. Nothing set
    // means nothing written.
    public void KeepProvisionalChangesAtExit()
    {
        if (!ProvisionalDefaults) return;
        if (TryRecoverFromDisk()) return;
        var touched = Touched;
        if (touched.Count == 0 && AutoStartFriends.Count == 0) return;
        try
        {
            var pending = new Pending { Fields = touched.ToList(), Values = this };
            Directory.CreateDirectory(Path.GetDirectoryName(PendingPath)!);
            File.WriteAllText(PendingPath, JsonSerializer.Serialize(pending, OnDisk));
        }
        catch (Exception ex) { ErrorLog.WriteEntry("SttSettings.KeepProvisionalChangesAtExit", ex); }
    }

    private sealed class Pending
    {
        public List<string> Fields { get; set; } = new();
        public SttSettings? Values { get; set; }
    }

    // Applies (and removes) changes a provisional run kept at exit.
    private static void ApplyPending(SttSettings s)
    {
        var path = PendingPath;
        if (!File.Exists(path)) return;
        try
        {
            var pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(path), OnDisk);
            if (pending?.Values is { } v)
            {
                v.Normalize();
                if (ApplyTouched(v, s, pending.Fields ?? new List<string>()))
                {
                    ErrorLog.WriteNote("SttSettings", "applied the changes a previous run made while its settings file was not visible");
                    s.Save();
                }
            }
        }
        catch (Exception ex) { ErrorLog.WriteEntry("SttSettings.ApplyPending", ex); }
        try { File.Delete(path); } catch { }
    }

    // Every persisted property — a new setting must be added here AND to
    // ApplyTouched, or a provisional boot silently drops it.
    private void CopyFrom(SttSettings o)
    {
        InputDeviceIndex = o.InputDeviceIndex; InputDeviceName = o.InputDeviceName;
        Engine = o.Engine; WhisperModel = o.WhisperModel; IntervalMs = o.IntervalMs;
        TypingIndicator = o.TypingIndicator; NameBoost = o.NameBoost;
        NewLineGapMs = o.NewLineGapMs; ClearGapMs = o.ClearGapMs;
        AutoStartEnabled = o.AutoStartEnabled; AutoStartFriends = o.AutoStartFriends;
        CheckUpdatesAtStartup = o.CheckUpdatesAtStartup;
        TranslateEnabled = o.TranslateEnabled; TranslateTarget = o.TranslateTarget;
        TranslateShowOriginal = o.TranslateShowOriginal;
    }

    // Validation after a load. A file that parses but whose shape is wrong
    // (the watch list null or holding nulls — a consumer would throw on it)
    // is as unusable as a truncated one: the caller falls back to the
    // backup. Values merely out of range are repaired in place: clamped to
    // the ranges the settings screen itself enforces, null strings emptied,
    // an unknown engine reset. Returns the structural problem, or null.
    internal string? Normalize()
    {
        string? problem = null;
        if (_autoStartFriends == null) { problem = "the auto-start list is null"; _autoStartFriends = new(); }
        else if (_autoStartFriends.Any(f => f == null)) { problem = "the auto-start list holds empty entries"; _autoStartFriends.RemoveAll(f => f == null); }
        foreach (var f in _autoStartFriends) { f.Id ??= ""; f.Name ??= ""; }
        _inputDeviceName ??= "";
        _whisperModel ??= "";
        if (_engine is not ("parakeet" or "whisper")) _engine = "parakeet";
        if (string.IsNullOrWhiteSpace(_translateTarget)) _translateTarget = "ja";
        if (_inputDeviceIndex < 0) _inputDeviceIndex = 0;
        _intervalMs = Math.Clamp(_intervalMs, 1000, 10_000);
        _newLineGapMs = Math.Clamp(_newLineGapMs, 500, 10_000);
        _clearGapMs = Math.Clamp(_clearGapMs, 5_000, 120_000);
        if (_clearGapMs <= _newLineGapMs) _clearGapMs = _newLineGapMs + 1000;
        return problem;
    }

    // Deserialize + validate. Null with the reason when the text is not a
    // usable settings file. The result has no fields marked as set.
    private static SttSettings? Parse(string json, out string? problem)
    {
        SttSettings? s;
        try { s = JsonSerializer.Deserialize<SttSettings>(json, OnDisk); }
        catch (Exception ex) { problem = ex.Message; return null; }
        if (s == null) { problem = "settings file deserialized to null"; return null; }
        problem = s.Normalize();
        if (problem != null) return null;
        s.ClearTouched();
        return s;
    }

    internal static void ResetForTests()
    {
        ProvisionalDefaults = false; _lastLoadMissing = false; _primaryUntrusted = false; LastLoadWaitMs = 0;
        LastLoadSource = "not loaded"; HasRunBeforeOverride = null; DataDirExistedAtBoot = null; Recovered = null;
    }

    public static SttSettings Load()
    {
        var s = LoadCore();
        if (!_lastLoadMissing) ApplyPending(s);
        s.ClearTouched();
        return s;
    }

    private static SttSettings LoadCore()
    {
        var path = SettingsPath;
        var bak = path + ".bak";
        _primaryUntrusted = false;
        _lastLoadMissing = !File.Exists(path);
        if (_lastLoadMissing)
        {
            // The primary gone but its backup there: the previous good copy
            // beats defaults (an interrupted replace, a tool that removed
            // only the one file). Deleting the data folder still resets.
            if (File.Exists(bak) && TryBackup(bak, "the settings file was missing") is { } fromBak)
            {
                _lastLoadMissing = false;
                return fromBak;
            }
            LastLoadSource = "defaults (no settings file yet)";
            return new SttSettings();
        }
        string? problem;
        SttSettings? loaded;
        try { loaded = Parse(File.ReadAllText(path), out problem); }
        catch (Exception ex) { loaded = null; problem = ex.Message; }
        if (loaded != null)
        {
            LastLoadSource = "settings file";
            return loaded;
        }

        // A damaged file must never silently become the new truth (the
        // next Save would then persist empty defaults over the user's
        // auto-start list). Log it, keep a copy for diagnosis, and fall
        // back to the previous good save that Save() leaves as .bak.
        ErrorLog.WriteEntry("SttSettings.Load", new InvalidDataException("settings file is unusable: " + problem));
        try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { }
        _primaryUntrusted = true;
        if (File.Exists(bak) && TryBackup(bak, "the settings file was unreadable") is { } restored)
            return restored;
        LastLoadSource = "defaults - the settings file was unreadable and no backup exists";
        return new SttSettings();
    }

    private static SttSettings? TryBackup(string bak, string why)
    {
        try
        {
            var restored = Parse(File.ReadAllText(bak), out var problem);
            if (restored != null)
            {
                ErrorLog.WriteNote("SttSettings.Load",
                    $"{why}; restored the previous good copy (stt_settings.json.bak)");
                LastLoadSource = $"backup (stt_settings.json.bak) - {why}";
                return restored;
            }
            ErrorLog.WriteEntry("SttSettings.Load(backup)", new InvalidDataException("backup is unusable: " + problem));
        }
        catch (Exception ex) { ErrorLog.WriteEntry("SttSettings.Load(backup)", ex); }
        return null;
    }

    // Atomic: the content lands in a temp file, then File.Replace swaps it
    // in and keeps the previous file as .bak. A process kill mid-write
    // (a launcher may stop us with SIGKILL) can therefore
    // never truncate the live file, and Load() always has a fallback.
    // The last failure's reason ("" after a successful save) — a full disk
    // or a read-only data folder must not be a silent "Saved".
    public static string LastSaveError { get; private set; } = "";

    public bool Save()
    {
        // Provisional defaults are never written: the real file may be
        // sitting right there, momentarily invisible. Recovery merges and
        // flushes; GiveUpProvisional writes what we have if it never shows up.
        if (ProvisionalDefaults)
        {
            TryRecoverFromDisk();
            return true;
        }
        try
        {
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, OnDisk));
            if (_primaryUntrusted && File.Exists(path))
            {
                // The primary is the damaged file (its copy is in .corrupt):
                // replace it without letting it become the backup, so the
                // last good copy survives until a good save follows.
                File.Delete(path);
                File.Move(tmp, path);
            }
            else if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
            else File.Move(tmp, path);
            _primaryUntrusted = false;
            LastSaveError = "";
            return true;
        }
        catch (Exception ex)
        {
            LastSaveError = ex.Message;
            ErrorLog.WriteEntry("SttSettings.Save", ex);
            return false;
        }
    }
}
