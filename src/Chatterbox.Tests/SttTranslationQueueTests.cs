using System.Collections.Concurrent;
using Chatterbox.Stt;
using Xunit;

// The translation backlog: in order, bounded, never translating stale
// speech, and a Stop whose task says when the model may be freed.
public class SttTranslationQueueTests
{
    private sealed class Sink
    {
        public readonly ConcurrentQueue<(string Original, string? Translated)> Items = new();
        public void Commit(string o, string? t, bool _) => Items.Enqueue((o, t));
        public async Task WaitForAsync(int count)
        {
            for (int i = 0; i < 200 && Items.Count < count; i++) await Task.Delay(10);
            Assert.True(Items.Count >= count, $"expected {count} commits, got {Items.Count}");
        }
    }

    [Fact]
    public async Task TranslatesInArrivalOrder()
    {
        var sink = new Sink();
        var q = new SttTranslationQueue(sink.Commit) { Translator = (t, _) => Task.FromResult<string?>(t.ToUpperInvariant()) };
        q.Start();
        q.Enqueue("a", false); q.Enqueue("b", false); q.Enqueue("c", false);
        await sink.WaitForAsync(3);
        Assert.Equal(new[] { "A", "B", "C" }, sink.Items.Select(i => i.Translated));
        await q.Stop();
    }

    [Fact]
    public async Task BacklogBeyondTheLimitGoesOutUntranslatedInOrder()
    {
        var sink = new Sink();
        var release = new TaskCompletionSource();
        var q = new SttTranslationQueue(sink.Commit) { MaxWaiting = 2 };
        q.Translator = async (t, ct) => { if (t == "first") await release.Task; return t + "!"; };
        q.Start();
        q.Enqueue("first", false);
        await Task.Delay(50);                 // "first" is now in flight
        q.Enqueue("w1", false); q.Enqueue("w2", false); q.Enqueue("w3", false);   // w1 is marked untranslated
        release.SetResult();
        await sink.WaitForAsync(4);
        Assert.Equal(new[] { "first", "w1", "w2", "w3" }, sink.Items.Select(i => i.Original));
        Assert.Equal(new string?[] { "first!", null, "w2!", "w3!" }, sink.Items.Select(i => i.Translated));
        await q.Stop();
    }

    [Fact]
    public async Task StaleUtteranceIsNotTranslatedLate()
    {
        var sink = new Sink();
        long now = 0;
        int calls = 0;
        var q = new SttTranslationQueue(sink.Commit, clock: () => Interlocked.Read(ref now)) { MaxAgeMs = 1000 };
        var gate = new TaskCompletionSource();
        q.Translator = async (t, _) => { Interlocked.Increment(ref calls); if (t == "slow") await gate.Task; return t + "!"; };
        q.Start();
        q.Enqueue("slow", false);
        await Task.Delay(50);
        q.Enqueue("old", false);
        Interlocked.Exchange(ref now, 5000);   // "old" has waited 5 s
        gate.SetResult();
        await sink.WaitForAsync(2);
        Assert.Equal((string?)null, sink.Items.Last().Translated);
        Assert.Equal(1, calls);
        await q.Stop();
    }

    [Fact]
    public async Task StopCompletesOnlyAfterTheInferenceInFlight()
    {
        var sink = new Sink();
        var inFlight = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var q = new SttTranslationQueue(sink.Commit);
        q.Translator = async (t, ct) => { inFlight.SetResult(); await finish.Task; return t; };   // ignores cancellation, like a native call
        q.Start();
        q.Enqueue("x", false);
        await inFlight.Task;
        var done = q.Stop();
        await Task.Delay(50);
        Assert.False(done.IsCompleted);      // the model must not be freed yet
        finish.SetResult();
        await done.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(sink.Items);            // a stopped session commits nothing
    }

    [Fact]
    public async Task IdleWaitsForTheCurrentPassAndLaterWorkSeesTheNewTranslator()
    {
        var sink = new Sink();
        var inFlight = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var q = new SttTranslationQueue(sink.Commit);
        q.Translator = async (t, _) => { inFlight.TrySetResult(); await finish.Task; return "old:" + t; };
        q.Start();
        q.Enqueue("1", false);
        await inFlight.Task;
        q.Translator = null;
        var idle = q.IdleAsync();
        Assert.False(idle.IsCompleted);
        finish.SetResult();
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        q.Enqueue("2", false);
        await sink.WaitForAsync(2);
        Assert.Equal(new string?[] { "old:1", null }, sink.Items.Select(i => i.Translated));
        await q.Stop();
    }

    [Fact]
    public async Task AFailedTranslationFallsBackToTheOriginal()
    {
        var sink = new Sink();
        var errors = 0;
        var q = new SttTranslationQueue(sink.Commit, _ => Interlocked.Increment(ref errors))
        { Translator = (_, _) => throw new InvalidOperationException("boom") };
        q.Start();
        q.Enqueue("hello", false);
        await sink.WaitForAsync(1);
        Assert.Equal(("hello", (string?)null), sink.Items.Single());
        Assert.Equal(1, errors);
        await q.Stop();
    }
}
