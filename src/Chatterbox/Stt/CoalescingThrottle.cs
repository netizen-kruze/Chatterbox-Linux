using System;
using System.Threading;

namespace Chatterbox.Stt;

// Rate-limits chatbox text updates: at most one send per interval, and rapid
// updates coalesce so the latest text wins (a trailing send fires when the
// interval elapses). Identical consecutive texts are not re-sent. Thread-safe;
// the send callback runs under the internal lock (keep it fast — a UDP send).
// The time of the last send lives in a ChatboxSendClock: pass
// ChatboxSendClock.Shared so a new throttle (relay restart) and sends made
// outside it (a Stop's clear) count against the same interval. Without
// one, the throttle keeps its own clock (tests).
public sealed class CoalescingThrottle : IDisposable
{
    private readonly Action<string> _send;
    private readonly int _intervalMs;
    private readonly object _lock = new();
    private readonly System.Threading.Timer _timer;
    private readonly ChatboxSendClock _clock;

    private string? _pending;
    private string? _lastSentText;
    private bool _scheduled;
    private bool _disposed;

    public CoalescingThrottle(Action<string> send, int intervalMs, ChatboxSendClock? clock = null)
    {
        _send = send;
        _intervalMs = Math.Max(1, intervalMs);
        _clock = clock ?? new ChatboxSendClock();
        _timer = new System.Threading.Timer(OnTimer);
    }

    public void Update(string text)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (text == _lastSentText)
            {
                // Latest state already matches what was sent — drop any stale
                // pending update (latest wins).
                _pending = null;
                return;
            }

            int wait = _clock.MsUntilFree(_intervalMs);
            if (!_scheduled && wait == 0)
            {
                SendLocked(text);
                return;
            }

            _pending = text;
            if (!_scheduled)
            {
                _scheduled = true;
                _timer.Change(wait, Timeout.Infinite);
            }
        }
    }

    private void OnTimer(object? _)
    {
        lock (_lock)
        {
            _scheduled = false;
            if (_disposed || _pending == null) return;
            var text = _pending;
            _pending = null;
            if (text == _lastSentText) return;
            // Another sender used the shared clock meanwhile: wait it out.
            int wait = _clock.MsUntilFree(_intervalMs);
            if (wait > 0)
            {
                _pending = text;
                _scheduled = true;
                _timer.Change(wait, Timeout.Infinite);
                return;
            }
            SendLocked(text);
        }
    }

    private void SendLocked(string text)
    {
        _clock.MarkSent();
        _lastSentText = text;
        try { _send(text); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _pending = null;
        }
        _timer.Dispose();
    }
}
