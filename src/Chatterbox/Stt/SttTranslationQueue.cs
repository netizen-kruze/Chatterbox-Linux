using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Chatterbox.Stt;

// Finished utterances waiting for translation, and the one worker that
// translates them — in order, one at a time — for SttChatboxRelay.
//
// Bounded two ways, because a translation slower than speech must not pile
// up work that surfaces long after it was said: at most MaxWaiting
// utterances wait for translation (beyond that the oldest waiting one is
// marked to go out untranslated, in its turn — order is never broken), and one that waited longer than MaxAgeMs is committed untranslated
// instead of being translated late. Untranslated, not dropped: nothing said
// is lost, the reader just gets the original words.
//
// Lifetime: Stop() cancels, stops accepting work and returns the worker's
// task, so the owner can free the translation model only once nothing can
// still be using it (a native model disposed under a running inference is
// a process crash, not an exception). IdleAsync() waits out the inference
// in flight — the owner swaps models with it.
public sealed class SttTranslationQueue
{
    public const int DefaultMaxWaiting = 3;
    public const int DefaultMaxAgeMs = 15_000;

    public int MaxWaiting { get; init; } = DefaultMaxWaiting;
    public int MaxAgeMs { get; init; } = DefaultMaxAgeMs;

    // Read per utterance, inside the inference gate: null means "commit the
    // original" (translation switched off, or a model swap in progress).
    public Func<string, CancellationToken, Task<string?>>? Translator { get; set; }

    // (original, translation or null, onNewLine) — called on the worker,
    // never concurrently with itself.
    private readonly Action<string, string?, bool> _commit;
    private readonly Action<Exception>? _onError;
    private readonly Func<long> _clock;

    private readonly object _lock = new();
    private sealed class Item
    {
        public required string Text;
        public required bool OnNewLine;
        public required long At;
        public bool Untranslated;
    }
    private readonly Queue<Item> _waiting = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _inference = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task _worker = Task.CompletedTask;
    private bool _running;

    public SttTranslationQueue(Action<string, string?, bool> commit, Action<Exception>? onError = null, Func<long>? clock = null)
    {
        _commit = commit;
        _onError = onError;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            _running = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _worker = Task.Run(() => RunAsync(ct));
        }
    }

    public void Enqueue(string text, bool onNewLine)
    {
        lock (_lock)
        {
            if (!_running) return;
            int toTranslate = 0;
            foreach (var w in _waiting) if (!w.Untranslated) toTranslate++;
            if (toTranslate >= MaxWaiting)
                foreach (var w in _waiting)
                    if (!w.Untranslated) { w.Untranslated = true; break; }
            _waiting.Enqueue(new Item { Text = text, OnNewLine = onNewLine, At = _clock() });
        }
        _signal.Release();
    }

    // Returns the worker: complete once no translation can run any more.
    public Task Stop()
    {
        lock (_lock)
        {
            if (!_running) return _worker;
            _running = false;
            _waiting.Clear();
            try { _cts?.Cancel(); } catch { }
            _signal.Release();   // wake the worker so it sees the stop
            var worker = _worker;
            var cts = _cts;
            _cts = null;
            worker.ContinueWith(_ => cts?.Dispose(), TaskScheduler.Default);
            return worker;
        }
    }

    // Completes when the inference in flight (if any) has finished; any
    // later utterance reads Translator afresh.
    public async Task IdleAsync()
    {
        await _inference.WaitAsync().ConfigureAwait(false);
        _inference.Release();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            try { await _signal.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            Item item;
            lock (_lock)
            {
                if (!_running || ct.IsCancellationRequested) return;
                if (_waiting.Count == 0) continue;
                item = _waiting.Dequeue();
            }
            string? translated = null;
            bool skip = item.Untranslated || _clock() - item.At > MaxAgeMs;
            if (!skip)
            {
                try { await _inference.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try
                {
                    var translator = Translator;
                    if (translator != null) translated = await translator(item.Text, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { _onError?.Invoke(ex); }
                finally { _inference.Release(); }
            }
            if (ct.IsCancellationRequested) return;
            SafeCommit(item.Text, translated, item.OnNewLine);
        }
    }

    private void SafeCommit(string text, string? translated, bool onNewLine)
    {
        try { _commit(text, translated, onNewLine); }
        catch (Exception ex) { _onError?.Invoke(ex); }
    }
}
