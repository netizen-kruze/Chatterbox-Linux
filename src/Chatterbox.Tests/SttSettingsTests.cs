using Chatterbox;
using Chatterbox.Stt;
using Xunit;

namespace Chatterbox.Tests;

// Settings durability: saves are atomic with a .bak of the previous good
// file, and a damaged file is recovered from that backup instead of
// silently becoming empty defaults (which the next save would persist —
// the way an auto-start list gets lost for good).
public class SttSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public SttSettingsTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "stt_settings.json");
        SttSettings.PathOverride = _path;
        ErrorLog.PathOverride = Path.Combine(_dir, "error.log");
    }

    public void Dispose()
    {
        SttSettings.PathOverride = null;
        ErrorLog.PathOverride = null;
        SttSettings.ResetForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ── provisional defaults (data folder momentarily invisible at boot) ──

    [Fact]
    public void FirstRun_NeverWaits_NotProvisional()
    {
        SttSettings.HasRunBeforeOverride = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = SttSettings.LoadWithRetry(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 1000);
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.Empty(s.AutoStartFriends);
    }

    // A data folder deleted to reset the app is a first run, even though the
    // host recreated the folder (instance lock, boot sentinel, error log)
    // before the settings were loaded: the host records at the very start
    // whether it existed, and that is what counts.
    [Fact]
    public void DataFolderDeletedToReset_IsAFirstRun_EvenWhenRecreatedBeforeLoad()
    {
        SttSettings.HasRunBeforeOverride = true;    // the marker outside the folder says "ran before"
        SttSettings.DataDirExistedAtBoot = false;   // ...but the folder was gone when the process started
        Assert.True(Directory.Exists(_dir));         // and has been recreated since
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = SttSettings.LoadWithRetry(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 1000);
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.Empty(s.AutoStartFriends);
    }

    [Fact]
    public void ReturningUser_FileAppearsDuringWait_IsLoadedNormally()
    {
        SttSettings.HasRunBeforeOverride = true;
        var writer = new Thread(() => { Thread.Sleep(400); WithFriends("alice", "bob").Save(); });
        writer.Start();
        var s = SttSettings.LoadWithRetry(TimeSpan.FromSeconds(5));
        writer.Join();
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.Equal("settings file", SttSettings.LastLoadSource);
        Assert.Equal(new[] { "alice", "bob" }, s.AutoStartFriends.Select(f => f.Name));
    }

    [Fact]
    public void ReturningUser_FileStillMissing_GoesProvisional_NeverWritesDefaults_ThenRecoversAndMerges()
    {
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.FromMilliseconds(300));
        Assert.True(SttSettings.ProvisionalDefaults);

        // A change made while provisional must not hit the disk...
        s.IntervalMs = 2000;
        s.Save();
        Assert.False(File.Exists(_path));
        Assert.False(s.TryRecoverFromDisk());      // nothing to recover from yet

        // ...the real file "becomes visible" (written behind the app's back —
        // Save() itself is deferred while provisional): adopt it, keep the change.
        bool recoveredEvent = false;
        SttSettings.Recovered += () => recoveredEvent = true;
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(WithFriends("alice", "bob")));
        Assert.True(s.TryRecoverFromDisk());
        Assert.True(recoveredEvent);
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.Equal(new[] { "alice", "bob" }, s.AutoStartFriends.Select(f => f.Name));
        Assert.True(s.AutoStartEnabled);
        Assert.Equal(2000, s.IntervalMs);
        var onDisk = SttSettings.Load();
        Assert.Equal(2000, onDisk.IntervalMs);       // merged and written
        Assert.Equal(2, onDisk.AutoStartFriends.Count);
    }

    [Fact]
    public void ProvisionalRecovery_KeepsEveryPersistedFieldFromDisk()
    {
        // The translation and update settings used to be missing from the
        // merge: a provisional boot silently reset them, then wrote the
        // defaults over the file.
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.FromMilliseconds(200));
        Assert.True(SttSettings.ProvisionalDefaults);
        s.IntervalMs = 2000;                          // a change made meanwhile, to force the write-back
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(new SttSettings
        {
            TranslateEnabled = true, TranslateTarget = "de", TranslateShowOriginal = true,
            CheckUpdatesAtStartup = false, Engine = "whisper",
        }));
        Assert.True(s.TryRecoverFromDisk());
        Assert.True(s.TranslateEnabled);
        Assert.Equal("de", s.TranslateTarget);
        Assert.True(s.TranslateShowOriginal);
        Assert.False(s.CheckUpdatesAtStartup);
        Assert.Equal("whisper", s.Engine);
        var onDisk = SttSettings.Load();              // merged and written back, nothing reset
        Assert.True(onDisk.TranslateEnabled);
        Assert.Equal("de", onDisk.TranslateTarget);
        Assert.True(onDisk.TranslateShowOriginal);
        Assert.False(onDisk.CheckUpdatesAtStartup);
        Assert.Equal(2000, onDisk.IntervalMs);

        // And a choice made while provisional wins over the file, like every other field.
        SttSettings.ResetForTests();
        SttSettings.HasRunBeforeOverride = true;
        File.Delete(_path);
        File.Delete(_path + ".bak");                  // the whole folder "invisible": no backup either
        var t = SttSettings.LoadWithRetry(TimeSpan.FromMilliseconds(200));
        t.TranslateTarget = "fr";                     // not the default ("ja"): a real change
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(new SttSettings { TranslateTarget = "de" }));
        Assert.True(t.TryRecoverFromDisk());
        Assert.Equal("fr", t.TranslateTarget);
        Assert.Equal("fr", SttSettings.Load().TranslateTarget);
    }

    [Fact]
    public void GiveUpProvisional_FlushesPendingChanges()
    {
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.FromMilliseconds(200));
        s.Engine = "whisper";
        s.Save();                                    // deferred
        Assert.False(File.Exists(_path));
        s.GiveUpProvisional();
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.Equal("whisper", SttSettings.Load().Engine);
    }

    private static SttSettings WithFriends(params string[] names)
    {
        var s = new SttSettings { AutoStartEnabled = true };
        foreach (var n in names) s.AutoStartFriends.Add(new SttSettings.AutoFriend { Id = "usr_" + n, Name = n });
        return s;
    }

    [Fact]
    public void SaveThenLoad_RoundTrips_AndKeepsBackupOfPreviousSave()
    {
        WithFriends("alice").Save();
        Assert.False(File.Exists(_path + ".bak"));   // nothing to back up yet
        WithFriends("alice", "bob").Save();
        Assert.True(File.Exists(_path + ".bak"));    // previous good file kept

        var loaded = SttSettings.Load();
        Assert.Equal("settings file", SttSettings.LastLoadSource);
        Assert.Equal(new[] { "alice", "bob" }, loaded.AutoStartFriends.Select(f => f.Name));
        Assert.False(File.Exists(_path + ".tmp"));   // temp file never left behind
    }

    [Fact]
    public void DamagedFile_RecoversFromBackup_AndKeepsCorruptCopy()
    {
        WithFriends("alice", "bob").Save();
        WithFriends("alice", "bob", "carol").Save(); // .bak now = alice+bob
        File.WriteAllText(_path, "{ \"AutoStartFriends\": [ {");   // truncated mid-write

        var loaded = SttSettings.Load();
        Assert.StartsWith("backup", SttSettings.LastLoadSource);
        Assert.Equal(new[] { "alice", "bob" }, loaded.AutoStartFriends.Select(f => f.Name));
        Assert.True(File.Exists(_path + ".corrupt"));
        Assert.Contains("restored the previous good copy", File.ReadAllText(ErrorLog.PathOverride!));
    }

    [Fact]
    public void DamagedFile_NoBackup_FallsBackToDefaults_ButNeverSilently()
    {
        File.WriteAllText(_path, "not json at all");
        var loaded = SttSettings.Load();
        Assert.StartsWith("defaults", SttSettings.LastLoadSource);
        Assert.Empty(loaded.AutoStartFriends);
        Assert.True(File.Exists(_path + ".corrupt"));
        Assert.Contains("SttSettings.Load", File.ReadAllText(ErrorLog.PathOverride!));
    }

    [Fact]
    public void MissingFile_IsDefaults_WithoutLoggingAnError()
    {
        var loaded = SttSettings.Load();
        Assert.Equal("defaults (no settings file yet)", SttSettings.LastLoadSource);
        Assert.Empty(loaded.AutoStartFriends);
        Assert.False(File.Exists(ErrorLog.PathOverride!));
    }

    [Fact]
    public void GivingUpProvisionalWritesTheDefaultsSoTheNextStartFindsAFile()
    {
        SttSettings.HasRunBeforeOverride = true;           // the marker says "ran before"
        var s = SttSettings.LoadWithRetry(TimeSpan.Zero);   // but there is no file: provisional
        Assert.True(SttSettings.ProvisionalDefaults);
        s.GiveUpProvisional();
        Assert.False(SttSettings.ProvisionalDefaults);
        Assert.True(File.Exists(_path));
        Assert.Equal("settings file", (SttSettings.Load(), SttSettings.LastLoadSource).LastLoadSource);
    }

    // ── validation and last-known-good (Codex audit C14) ──

    [Fact]
    public void NullWatchList_IsTreatedAsDamaged_AndRecoversFromBackup()
    {
        WithFriends("alice").Save();
        WithFriends("alice", "bob").Save();          // .bak = alice
        File.WriteAllText(_path, "{ \"AutoStartEnabled\": true, \"AutoStartFriends\": null }");
        var loaded = SttSettings.Load();
        Assert.StartsWith("backup", SttSettings.LastLoadSource);
        Assert.Equal(new[] { "alice" }, loaded.AutoStartFriends.Select(f => f.Name));
    }

    [Fact]
    public void NullWatchList_NoBackup_BecomesEmptyList_NotNull()
    {
        File.WriteAllText(_path, "{ \"AutoStartFriends\": null, \"InputDeviceName\": null }");
        var loaded = SttSettings.Load();
        Assert.NotNull(loaded.AutoStartFriends);
        Assert.Equal("", loaded.InputDeviceName);
    }

    [Fact]
    public void OutOfRangeValues_AreClamped_NotRejected()
    {
        File.WriteAllText(_path, "{ \"IntervalMs\": 5, \"NewLineGapMs\": 99999, \"ClearGapMs\": 1, \"Engine\": \"bogus\", \"InputDeviceIndex\": -4 }");
        var s = SttSettings.Load();
        Assert.Equal("settings file", SttSettings.LastLoadSource);
        Assert.Equal(1000, s.IntervalMs);
        Assert.Equal(10_000, s.NewLineGapMs);
        Assert.True(s.ClearGapMs > s.NewLineGapMs);
        Assert.Equal("parakeet", s.Engine);
        Assert.Equal(0, s.InputDeviceIndex);
    }

    [Fact]
    public void MissingPrimary_WithBackup_UsesTheBackup()
    {
        WithFriends("alice").Save();
        WithFriends("alice", "bob").Save();          // .bak = alice
        File.Delete(_path);
        var loaded = SttSettings.Load();
        Assert.StartsWith("backup", SttSettings.LastLoadSource);
        Assert.Equal(new[] { "alice" }, loaded.AutoStartFriends.Select(f => f.Name));
    }

    [Fact]
    public void SaveAfterRecoveringFromBackup_KeepsTheGoodBackup()
    {
        WithFriends("alice").Save();
        WithFriends("alice", "bob").Save();          // .bak = alice
        File.WriteAllText(_path, "garbage");
        var s = SttSettings.Load();                  // from .bak
        s.Engine = "whisper";
        Assert.True(s.Save());
        // The damaged primary must not have become the backup.
        var bak = System.Text.Json.JsonSerializer.Deserialize<SttSettings>(File.ReadAllText(_path + ".bak"));
        Assert.NotNull(bak);
        Assert.Equal(new[] { "alice" }, bak!.AutoStartFriends.Select(f => f.Name));
        Assert.Equal("whisper", SttSettings.Load().Engine);
    }

    [Fact]
    public void ProvisionalEditBackToDefault_SurvivesRecovery()
    {
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.Zero);
        Assert.True(SttSettings.ProvisionalDefaults);
        s.Engine = "parakeet";                       // explicitly chosen, and equal to the default
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(new SttSettings { Engine = "whisper" }));
        Assert.True(s.TryRecoverFromDisk());
        Assert.Equal("parakeet", s.Engine);
        Assert.Equal("parakeet", SttSettings.Load().Engine);
    }

    [Fact]
    public void ExitWhileProvisional_NeverWritesTheSettingsFile_ButKeepsChangesForNextLoad()
    {
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.Zero);
        s.TranslateTarget = "fr";
        s.KeepProvisionalChangesAtExit();
        Assert.False(File.Exists(_path));             // no defaults over a file that may reappear
        Assert.True(File.Exists(_path + ".pending"));

        // Next start: the real file is back; the kept change lands on it.
        SttSettings.ResetForTests();
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(WithFriends("alice")));
        var next = SttSettings.Load();
        Assert.Equal("fr", next.TranslateTarget);
        Assert.Equal(new[] { "alice" }, next.AutoStartFriends.Select(f => f.Name));
        Assert.False(File.Exists(_path + ".pending"));
        Assert.Equal("fr", SttSettings.Load().TranslateTarget);
    }

    [Fact]
    public void ExitWhileProvisional_NothingChanged_WritesNothing()
    {
        SttSettings.HasRunBeforeOverride = true;
        var s = SttSettings.LoadWithRetry(TimeSpan.Zero);
        s.KeepProvisionalChangesAtExit();
        Assert.False(File.Exists(_path));
        Assert.False(File.Exists(_path + ".pending"));
    }
}
