using System;
using System.Threading;

namespace Chatterbox.Stt;

// When the chatbox was last sent text. VRChat's rate limit is per client,
// not per relay: a relay that is recreated (a restart of captions, an
// engine switch) or a Stop's clear must not reset it. So every sender of
// /chatbox/input marks one process-wide clock (Shared), and the throttle
// that paces captions reads the same clock. Tests that need isolation make
// their own instance. Thread-safe.
public sealed class ChatboxSendClock
{
    public static readonly ChatboxSendClock Shared = new();

    private long _lastSendAt = long.MinValue / 2;

    // Environment.TickCount64 of the last send.
    public long LastSendAt => Interlocked.Read(ref _lastSendAt);

    public void MarkSent() => Interlocked.Exchange(ref _lastSendAt, Environment.TickCount64);

    // Milliseconds until a send keeps `intervalMs` from the last one; 0 = now.
    public int MsUntilFree(int intervalMs)
    {
        long elapsed = Environment.TickCount64 - LastSendAt;
        return elapsed >= intervalMs ? 0 : (int)Math.Min(int.MaxValue, intervalMs - elapsed);
    }

    // Blocks until a send would respect the interval, or `maxWaitMs` has
    // passed. Returns whether the interval is now respected. For a one-off
    // send outside the throttle (a Stop's clear) — never on the UI thread.
    public bool WaitUntilFree(int intervalMs, int maxWaitMs)
    {
        long deadline = Environment.TickCount64 + Math.Max(0, maxWaitMs);
        while (true)
        {
            int wait = MsUntilFree(intervalMs);
            if (wait == 0) return true;
            long left = deadline - Environment.TickCount64;
            if (left <= 0) return false;
            // The tick count moves in ~15 ms steps: sleep at least a step.
            Thread.Sleep((int)Math.Max(1, Math.Min(wait, left)));
        }
    }
}
