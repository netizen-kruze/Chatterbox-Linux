using System.Globalization;
using System.Text;

namespace Chatterbox;

// Whether VRChat's log can show presence at all. VRChat's own Settings →
// Debug → Logging can be switched off; the game then still creates each
// session's output_log file but never writes to it. Under Proton the log
// folder can also sit somewhere VrchatLogLocator never looked. Either way
// a watcher that only reacts to lines would sit at "nobody here" with no
// hint why.
public enum VrchatLogHealth
{
    Unknown,   // VRChat is not running, or was seen running less than LogGraceMs ago
    Writing,   // the session's log has lines — presence works
    Empty,     // VRChat seen running for LogGraceMs, and its log file is still empty
    Missing,   // VRChat seen running for LogGraceMs; the log folder exists but holds no log file
    NoFolder,  // VRChat seen running for LogGraceMs, and the log folder was not found
}

// Knows who is in the current VRChat instance by tailing the game's output
// log — written against the observed format in docs/LOG_FORMAT.md. The
// VRChat process is the authority on liveness: log files outlive the game,
// so a roster parsed from disk is only the present while the game runs.
public sealed class PresenceWatcher : IDisposable
{
    public sealed class PlayerInfo
    {
        public string DisplayName { get; set; } = "";
        public string UserId { get; set; } = "";
        public DateTime JoinedAt { get; set; } = DateTime.Now;
    }

    public event Action<string>? DebugLog;
    public event Action<string, string>? WorldChanged;   // (worldId, location)
    public event Action<string>? InstanceClosed;         // (location)
    public event Action<string, string>? PlayerJoined;   // (uid, displayName)
    public event Action<string, string>? PlayerLeft;     // (uid, displayName)
    public event Action<bool>? GameRunningChanged;
    public event Action<VrchatLogHealth>? LogHealthChanged;

    public bool SelfLeftRoom { get; private set; }
    public string? CurrentWorldId { get; private set; }
    public string PendingWorldName { get; private set; } = "";
    public bool GameRunning { get; private set; }
    public int PlayerCount { get { lock (_gate) return _roster.Count; } }
    public VrchatLogHealth LogHealth { get; private set; }
    public string? LogFileName => _logPath == null ? null : Path.GetFileName(_logPath);

    // How long VRChat must be seen running with nothing in its log before
    // the log counts as empty. A logging game writes its first lines within
    // seconds of creating the file; the margin covers slow starts on weak
    // machines and Proton's prefix setup. The clock starts when this watcher
    // first sees the game with the current file, so a late Chatterbox start
    // waits the full margin.
    public const int LogGraceMs = 30_000;

    // Injectable so tests run on machines without VRChat installed.
    internal Func<bool> IsGameRunning = VrchatProcessExists;
    internal Func<long> NowMs = () => Environment.TickCount64;

    private string _logDir;
    private readonly bool _logDirFixed;   // --vrchat-log-dir / tests: never re-resolved
    private long _lastLocateAt;
    private readonly Dictionary<string, PlayerInfo> _roster = new();
    private readonly object _gate = new();
    private readonly object _pollGate = new();

    private string? _logPath;
    private (ulong Volume, ulong Index)? _logId; // which file _logPath named when it was opened (see LogFileId)
    private long _offset;
    private byte[] _carryBytes = Array.Empty<byte>();   // the trailing partial line, kept for the next read
    private bool _skipToNewline;      // an oversized line is being thrown away up to its end
    private long _leftRoomAt = -1;    // NowMs of an OnLeftRoom no world join has followed yet; -1 = none
    private long _logLines;           // timestamped lines read from the current file
    private long _healthSince = -1;   // NowMs when VRChat was first seen running with this file; -1 = not running
    private string? _location;        // full instance string from the Joining line
    private System.Threading.Timer? _timer;
    private bool _started;
    private bool _disposed;

    // logDirectory override exists for tests and --vrchat-log-dir; null = the
    // game's log dir inside its Proton prefix (VrchatLogLocator; see
    // docs/LOG_FORMAT.md).
    public PresenceWatcher(string? logDirectory = null)
    {
        _logDir = logDirectory ?? VrchatLogLocator.Find();
        _logDirFixed = logDirectory != null;
    }

    // The game's first launch (or a new Proton prefix, or a Flatpak Steam)
    // can create the log folder after this app started: while the folder
    // is missing, look again every ten seconds.
    private void RelocateLogDirIfMissing()
    {
        if (_logDirFixed || Directory.Exists(_logDir)) return;
        long now = Environment.TickCount64;
        if (now - _lastLocateAt < 10_000) return;
        _lastLocateAt = now;
        var found = VrchatLogLocator.Find();
        if (found == _logDir || !Directory.Exists(found)) return;
        _logDir = found;
        Say($"VRChat log folder appeared at {found}");
    }

    public string LogDirectory => _logDir;

    public List<PlayerInfo> GetCurrentPlayers()
    {
        lock (_gate) return new List<PlayerInfo>(_roster.Values);
    }

    public void Start() => Start(poll: true);

    // poll:false lets tests drive PollOnce deterministically.
    internal void Start(bool poll)
    {
        if (_started) return;
        _started = true;

        // Boot catch-up: absorb the whole current file so the roster and
        // world reflect an in-progress session, but raise nothing — the
        // caller reconciles from GetCurrentPlayers() instead of replaying
        // hours of history as live events. A log that cannot be read is a
        // Players-screen problem, never a failed start.
        try { Drain(live: false); }
        catch (Exception ex) { Say($"catch-up error: {ex.Message}"); }
        Say($"catch-up: {PlayerCount} player(s), world {CurrentWorldId ?? "none"}, file {Path.GetFileName(_logPath ?? "none")}");

        // A log alone can describe a session that already ended.
        GameRunning = true;
        ReconcileGameState(live: false);
        UpdateLogHealth();

        if (poll)
            _timer = new System.Threading.Timer(_ => PollOnce(), null, 1000, 1000);
    }

    // Waits for a poll that is in flight (bounded), so no event reaches an
    // owner that is being disposed right after this returns.
    public void Stop()
    {
        var t = _timer;
        _timer = null;
        if (t == null) return;
        try
        {
            using var done = new ManualResetEvent(false);
            if (t.Dispose(done)) done.WaitOne(3000);
        }
        catch { t.Dispose(); }
    }
    public void Dispose() { _disposed = true; Stop(); }

    internal void PollOnce()
    {
        if (_disposed || !System.Threading.Monitor.TryEnter(_pollGate)) return;
        try
        {
            RelocateLogDirIfMissing();
            Drain(live: true);
            ReconcileGameState(live: true);
            ExpireLeftRoom();
            UpdateLogHealth();
        }
        catch (Exception ex) { Say($"poll error: {ex.Message}"); }
        finally { System.Threading.Monitor.Exit(_pollGate); }
    }

    // ── log tailing ────────────────────────────────────────────────

    private const int ReadBlockBytes = 1 << 20;
    private byte[]? _block;   // reused: a fresh megabyte per poll is needless large-object churn

    // No real VRChat line comes near this. A file with no line breaks (a
    // corrupt log, or one pointed at by hand) must not grow the kept partial
    // line without end, nor be copied whole on every read.
    internal const int MaxLineBytes = 64 * 1024;
    // A live poll reads at most this much; the rest waits for the next poll,
    // a second later. A log that grows very fast then cannot hold the poll
    // callback (and the presence lock) for long. Boot catch-up reads all of
    // the file, since the roster must describe the end of it.
    internal const int MaxLiveBytesPerPoll = 8 << 20;

    private void Drain(bool live)
    {
        var newest = NewestLogFile();
        if (newest == null)
        {
            if (_logPath == null) { Say("no output_log_*.txt found"); return; }
            // The file being followed is gone (deleted by hand, or the folder
            // was cleared): whatever it said about the room no longer stands.
            _logPath = null;
            _logId = null;
            ResetFileState(live, "log file is gone");
            return;
        }

        if (newest != _logPath)
        {
            // A new game session writes a new file; start it from zero.
            _logPath = newest;
            _logId = null;
            ResetFileState(live, null);
            _healthSince = GameRunning ? NowMs() : -1;   // a new session gets its own grace period
            Say($"following {Path.GetFileName(newest)}");
        }

        // Read in bounded blocks: a VRChat log can be tens of megabytes
        // after a long session, and boot catch-up used to load all of it
        // into one string. Lines are split on the raw bytes and decoded one
        // at a time, so a multi-byte character straddling two blocks still
        // decodes correctly.
        try
        {
            using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The same name can now be a different file (deleted and written
            // again, or copied over). Its offset means nothing in the new one,
            // and a new file at least as long would otherwise be read from the
            // middle while the old room's roster stayed.
            var id = LogFileId(fs);
            if (_logId != null && id != null && id != _logId)
                ResetFileState(live, "log file was replaced");
            else if (fs.Length < _offset)
                ResetFileState(live, "log file was truncated");   // truncated in place — start over
            if (id != null) _logId = id;
            if (fs.Length == _offset) return;
            fs.Position = _offset;
            var block = _block ??= new byte[ReadBlockBytes];
            long budget = live ? MaxLiveBytesPerPoll : long.MaxValue;
            int got;
            while (budget > 0 && (got = fs.Read(block, 0, (int)Math.Min(block.Length, budget))) > 0)
            {
                _offset += got;
                budget -= got;
                ConsumeBytes(block, got, live);
            }
        }
        // Mid-write, rotated away, or not readable by this user (a log dir
        // the user pointed at by hand): the next poll tries again, and the
        // reason is said once rather than every second.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is not IOException) SayOnce($"cannot read {Path.GetFileName(_logPath)}: {ex.Message}");
            return;
        }
    }

    // Complete lines go to the classifier; a trailing partial line waits
    // for the next read.
    private void ConsumeBytes(byte[] block, int count, bool live)
    {
        int first = 0;
        if (_skipToNewline)
        {
            // Still inside a line that was too long to keep: drop it through
            // its line break, then carry on with the next line.
            int lf = Array.IndexOf(block, (byte)10, 0, count);
            if (lf < 0) return;
            _skipToNewline = false;
            first = lf + 1;
        }

        byte[] data;
        int start, length;
        if (_carryBytes.Length > 0)
        {
            data = new byte[_carryBytes.Length + count - first];
            Buffer.BlockCopy(_carryBytes, 0, data, 0, _carryBytes.Length);
            Buffer.BlockCopy(block, first, data, _carryBytes.Length, count - first);
            start = 0;
            length = data.Length;
        }
        else
        {
            data = block;
            start = first;
            length = count;
        }

        for (int i = start; i < length; i++)
        {
            if (data[i] != 10) continue;                       // LF
            int end = i;
            if (end > start && data[end - 1] == 13) end--;     // CR
            // A completed line can still be over the cap when it arrived in
            // one block; it is not a VRChat line either way.
            if (end - start <= MaxLineBytes)
                Classify(Encoding.UTF8.GetString(data, start, end - start), live);
            start = i + 1;
        }
        if (length - start > MaxLineBytes)
        {
            _carryBytes = Array.Empty<byte>();
            _skipToNewline = true;
            SayOnce("skipping an over-long log line");
        }
        else
            _carryBytes = start < length ? data[start..length] : Array.Empty<byte>();
    }

    // Everything learned from a file that no longer describes this session
    // (a new file, the same name replaced, truncated, or gone): the room,
    // the roster, the read position. When the room held anything, the owner
    // hears InstanceClosed, as after a dropped connection, so a session it
    // started for someone in that room is re-judged.
    private void ResetFileState(bool live, string? reason)
    {
        _offset = 0;
        _carryBytes = Array.Empty<byte>();
        _skipToNewline = false;
        _logLines = 0;
        bool hadState = _location != null || PlayerCount > 0;
        var closed = _location ?? "";
        _location = null;
        CurrentWorldId = null;
        PendingWorldName = "";
        SelfLeftRoom = false;
        _leftRoomAt = -1;
        ClearRoster();
        if (reason != null) Say(reason + " — roster cleared");
        if (live && hadState) InstanceClosed?.Invoke(closed);
    }

    // The device and inode of an open file (fstat): a file deleted and
    // written again under the same name — VRChat under Proton recreating
    // its log — gets a new inode, which neither its length nor its times
    // reliably show. Linux x86-64 only (struct stat: st_dev at offset 0,
    // st_ino at 8; glibc exports fstat since 2.33). The Windows build reads
    // the volume and file index instead. null where it can't be read — the
    // length check below still catches a shorter replacement.
    private static (ulong Volume, ulong Index)? LogFileId(FileStream fs)
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64) return null;
        try
        {
            var st = new byte[256];   // struct stat is 144 bytes on x86-64; room to spare
            int fd = (int)fs.SafeFileHandle.DangerousGetHandle();
            if (fstat(fd, st) != 0) return null;
            return (BitConverter.ToUInt64(st, 0), BitConverter.ToUInt64(st, 8));
        }
        catch { return null; }   // an older glibc without the fstat symbol
    }

    [System.Runtime.InteropServices.DllImport("libc.so.6", SetLastError = true)]
    private static extern int fstat(int fd, [System.Runtime.InteropServices.Out] byte[] buf);


    private string? NewestLogFile()
    {
        try
        {
            if (!Directory.Exists(_logDir)) return null;
            string? best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (var f in Directory.EnumerateFiles(_logDir, "output_log_*.txt"))
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime) { bestTime = t; best = f; }
            }
            return best;
        }
        catch { return null; }
    }

    // ── line classification (docs/LOG_FORMAT.md) ───────────────────

    private const string BehaviourMark = "[Behaviour]";
    private const string ConnLostMark = "Lost connection to realtime network";
    private const string InstanceClosedMark = "Instance closed:";

    private void Classify(string line, bool live)
    {
        // A byte-order mark can only open the file; it must not hide the
        // first line from the timestamp check.
        if (line.Length > 0 && line[0] == '\uFEFF') line = line[1..];
        if (!TryReadMessage(line, out var when, out var message)) return;
        _logLines++;

        // Every marker is matched at the start of the message, never
        // anywhere in the line: a diagnostic or a world's own debug output
        // that merely quotes "[Behaviour] OnPlayerJoined …" or "Lost
        // connection to realtime network" mid-line is not that event.
        if (message.StartsWith(BehaviourMark, StringComparison.Ordinal))
        {
            string body = message[BehaviourMark.Length..].TrimStart();
            if (body.StartsWith("OnPlayerJoined ", StringComparison.Ordinal))
                OnJoin(SplitIdentity(body["OnPlayerJoined ".Length..]), when, live);
            else if (body.StartsWith("OnPlayerLeft ", StringComparison.Ordinal))
                OnLeave(SplitIdentity(body["OnPlayerLeft ".Length..]), live);
            // NOTE: "OnPlayerLeftRoom" exists as a bare marker — the trailing
            // space in the prefix above is what keeps it from parsing as a
            // player named "Room".
            else if (body.StartsWith("OnLeftRoom", StringComparison.Ordinal))
                OnSelfLeftRoom();
            else if (body.StartsWith("Joining wrld_", StringComparison.Ordinal))
                OnRoomJoin(FirstToken(body["Joining ".Length..]), live);
            else if (body.StartsWith("Entering Room: ", StringComparison.Ordinal))
                OnRoomEnter(body["Entering Room: ".Length..].Trim());
            else
                ClassifyUntagged(body, live);
            return;
        }
        // Connection loss and instance close are not always [Behaviour]-
        // tagged in the wild: bare, or behind one other "[Tag]".
        ClassifyUntagged(SkipOneTag(message), live);
    }

    private void ClassifyUntagged(string text, bool live)
    {
        if (text.StartsWith(ConnLostMark, StringComparison.Ordinal))
            OnConnectionLost(live);
        else if (text.StartsWith(InstanceClosedMark, StringComparison.Ordinal))
            OnInstanceClosed(FirstToken(text[InstanceClosedMark.Length..]), live);
    }

    // "[Word] rest" → "rest"; anything else unchanged.
    private static string SkipOneTag(string s)
    {
        if (s.Length < 3 || s[0] != '[') return s;
        int close = s.IndexOf(']');
        if (close < 2) return s;
        for (int i = 1; i < close; i++)
            if (!char.IsAsciiLetterOrDigit(s[i]) && s[i] != '_') return s;
        return s[(close + 1)..].TrimStart();
    }

    // "yyyy.MM.dd HH:mm:ss <level>  -  <message>" (docs/LOG_FORMAT.md).
    // Anything else is not a log line we care about (continuation lines,
    // stack traces, short noise). The message is what follows the dash.
    private static bool TryReadMessage(string line, out DateTime when, out string message)
    {
        when = default;
        message = "";
        if (line.Length <= 34 || !DateTime.TryParseExact(
                line.AsSpan(0, 19), "yyyy.MM.dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
            return false;
        int i = 19;
        if (line[i] != ' ') return false;
        while (i < line.Length && line[i] == ' ') i++;
        int level = i;
        while (i < line.Length && char.IsAsciiLetter(line[i])) i++;
        if (i == level) return false;                       // no level word
        while (i < line.Length && line[i] == ' ') i++;
        if (i >= line.Length || line[i] != '-') return false;
        i++;
        while (i < line.Length && line[i] == ' ') i++;
        message = line[i..];
        return true;
    }

    // "<display name> (usr_…)" — the id suffix is optional; display names
    // themselves may contain parentheses. Only a real VRChat user id counts
    // as the suffix ("usr_" and a GUID), so "Bob (Builder)" stays a name
    // rather than becoming the name "Bob" with the id "Builder" — an id that
    // could then be saved to a name-only auto-start entry.
    private static (string Name, string Uid) SplitIdentity(string s)
    {
        s = s.Trim();
        if (s.EndsWith(')'))
        {
            int open = s.LastIndexOf(" (", StringComparison.Ordinal);
            if (open > 0)
            {
                var candidate = s[(open + 2)..^1];
                if (IsUserId(candidate))
                    return (s[..open].Trim(), candidate);
            }
        }
        return (s, "");
    }

    internal static bool IsUserId(string s) =>
        s.Length == 4 + 36 && s.StartsWith("usr_", StringComparison.Ordinal) &&
        Guid.TryParseExact(s.AsSpan(4), "D", out _);

    private static string FirstToken(string s)
    {
        s = s.TrimStart();
        int end = 0;
        while (end < s.Length && !char.IsWhiteSpace(s[end])) end++;
        return s[..end];
    }

    private static string RosterKey(string uid, string name) =>
        uid.Length > 0 ? "u:" + uid : "n:" + name;

    // ── event handling ─────────────────────────────────────────────

    private void OnJoin((string Name, string Uid) who, DateTime when, bool live)
    {
        bool fresh;
        lock (_gate)
        {
            var key = RosterKey(who.Uid, who.Name);
            fresh = !_roster.ContainsKey(key);
            _roster[key] = new PlayerInfo { DisplayName = who.Name, UserId = who.Uid, JoinedAt = when };
        }
        if (live && fresh)
        {
            Say($"a player joined ({PlayerCount} now)");
            PlayerJoined?.Invoke(who.Uid, who.Name);
        }
    }

    private void OnLeave((string Name, string Uid) who, bool live)
    {
        bool known;
        lock (_gate)
        {
            known = _roster.Remove(RosterKey(who.Uid, who.Name));
            if (!known)
            {
                // Joined uid-less but left with a uid (or the reverse):
                // fall back to matching the display name.
                foreach (var pair in _roster)
                {
                    if (pair.Value.DisplayName != who.Name) continue;
                    _roster.Remove(pair.Key);
                    known = true;
                    break;
                }
            }
        }
        if (live && known)
        {
            Say($"a player left ({PlayerCount} now)");
            PlayerLeft?.Invoke(who.Uid, who.Name);
        }
    }

    private void OnRoomJoin(string location, bool live)
    {
        if (!location.StartsWith("wrld_", StringComparison.Ordinal)) return;
        _location = location;
        int colon = location.IndexOf(':');
        CurrentWorldId = colon > 0 ? location[..colon] : location;
        SelfLeftRoom = false;
        _leftRoomAt = -1;
        ClearRoster();
        if (live)
        {
            Say($"world: {CurrentWorldId}");   // never the instance part: it can carry a user id
            WorldChanged?.Invoke(CurrentWorldId, location);
        }
    }

    private void OnRoomEnter(string worldName)
    {
        PendingWorldName = worldName;
        SelfLeftRoom = false;
        _leftRoomAt = -1;
        ClearRoster();
    }

    // How long after OnLeftRoom a world join may take to show up. Hopping
    // worlds logs the join within seconds of the leave; when none comes
    // (quitting to the menu, a failed join, the game hanging) the old room's
    // roster must not linger as "who is here".
    internal const int LeftRoomGraceMs = 30_000;

    private void OnSelfLeftRoom()
    {
        SelfLeftRoom = true;
        // Timed from when the line is read, also at boot catch-up: a log
        // that ends on a leave gets the same grace from the start.
        if (_leftRoomAt < 0) _leftRoomAt = NowMs();
    }

    // Runs after every live poll.
    private void ExpireLeftRoom()
    {
        if (!SelfLeftRoom || _leftRoomAt < 0 || NowMs() - _leftRoomAt < LeftRoomGraceMs) return;
        _leftRoomAt = -1;
        bool hadState = _location != null || PlayerCount > 0;
        var closed = _location ?? "";
        _location = null;
        CurrentWorldId = null;
        ClearRoster();
        if (!hadState) return;
        Say("left the room and joined no other — roster cleared");
        InstanceClosed?.Invoke(closed);
    }

    // Only the instance the user is in matters: VRChat also logs the close
    // of instances it merely knew of, and that must not empty this room.
    private void OnInstanceClosed(string location, bool live)
    {
        if (!location.StartsWith("wrld_", StringComparison.Ordinal)) return;
        if (_location == null || InstanceKey(location) != InstanceKey(_location)) return;
        _location = null;
        CurrentWorldId = null;
        ClearRoster();
        if (live)
        {
            Say("instance closed — roster cleared");
            InstanceClosed?.Invoke(location);
        }
    }

    // "wrld_…:12345~private(usr_…)~region(eu)" → "wrld_…:12345": the world
    // and instance number name the instance; the tags after "~" may be
    // logged differently from one line to the next.
    private static string InstanceKey(string location)
    {
        int tilde = location.IndexOf('~');
        return tilde >= 0 ? location[..tilde] : location;
    }

    // A dropped connection produces no leave lines — the roster is dead.
    // Treat it as the instance ending; a rejoin logs a fresh world join.
    private void OnConnectionLost(bool live)
    {
        ClearRoster();
        if (live)
        {
            Say("connection lost — roster cleared");
            InstanceClosed?.Invoke(_location ?? "");
        }
    }

    // ── game liveness ──────────────────────────────────────────────

    private static bool VrchatProcessExists()
    {
        if (OperatingSystem.IsLinux()) return LinuxHost.ProcessExists(LinuxHost.VrchatProcessNames);
        try
        {
            var found = System.Diagnostics.Process.GetProcessesByName("VRChat");
            try { return found.Length > 0; }
            finally { foreach (var p in found) p.Dispose(); }
        }
        catch { return true; } // unknowable → trust the log
    }

    private void ReconcileGameState(bool live)
    {
        bool running = IsGameRunning();
        if (running == GameRunning) return;
        GameRunning = running;
        GameRunningChanged?.Invoke(running);
        if (running) return;

        bool hadState = _location != null || PlayerCount > 0;
        var closed = _location ?? "";
        _location = null;
        CurrentWorldId = null;
        PendingWorldName = "";
        SelfLeftRoom = false;
        _leftRoomAt = -1;
        ClearRoster();
        if (hadState)
        {
            Say("VRChat is not running — roster cleared");
            if (live) InstanceClosed?.Invoke(closed);
        }
    }

    // Runs after every poll. Only a running game can be judged: its log
    // either has lines (Writing), or is still empty, absent, or without a
    // folder once the grace period has passed since the game was seen with
    // this file.
    private void UpdateLogHealth()
    {
        VrchatLogHealth next;
        if (!GameRunning)
        {
            _healthSince = -1;
            next = VrchatLogHealth.Unknown;
        }
        else
        {
            long now = NowMs();
            if (_healthSince < 0) _healthSince = now;
            if (_logLines > 0) next = VrchatLogHealth.Writing;
            else if (now - _healthSince < LogGraceMs) next = VrchatLogHealth.Unknown;
            else if (_logPath != null) next = VrchatLogHealth.Empty;
            else next = Directory.Exists(_logDir) ? VrchatLogHealth.Missing : VrchatLogHealth.NoFolder;
        }
        if (next == LogHealth) return;
        LogHealth = next;
        LogHealthChanged?.Invoke(next);
    }

    // One line for last_boot.log, under the "vrchat log dir:" line: the file
    // being followed and what it held at catch-up. Counts only — never
    // player names or instance ids.
    public string DescribeLog()
    {
        if (_logPath == null)
            return Directory.Exists(_logDir) ? "no output_log file in that folder yet" : "none (folder not found)";
        var inv = CultureInfo.InvariantCulture;
        return $"{Path.GetFileName(_logPath)} — {_offset.ToString("N0", inv)} bytes, {_logLines.ToString("N0", inv)} lines, " +
               $"{(CurrentWorldId != null ? "in a world" : "no world")}, {PlayerCount} player(s)";
    }

    private void ClearRoster() { lock (_gate) _roster.Clear(); }
    // These lines end up in last_boot.log, which users attach to bug
    // reports: counts and world ids only — never player names, user ids or
    // instance ids (the same rule as DescribeLog).
    private void Say(string msg) => DebugLog?.Invoke("PresenceWatcher: " + msg);

    // For a condition that repeats every poll: said when it changes, not
    // once a second.
    private string? _lastSaidOnce;
    private void SayOnce(string msg)
    {
        if (msg == _lastSaidOnce) return;
        _lastSaidOnce = msg;
        Say(msg);
    }
}
