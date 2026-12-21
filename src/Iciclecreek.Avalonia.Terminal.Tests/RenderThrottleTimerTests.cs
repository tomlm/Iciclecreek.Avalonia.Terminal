using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// The render throttle across a replaced UI dispatcher. A timer, a post and a scheduled frame all belong to
/// the dispatcher they were made on, so when Dispatcher.UIThread is replaced (Avalonia.Headless replaces it
/// between tests unless an assembly opts out) none of them run again. The throttle has to notice, or a
/// stale frame stays "scheduled" and no terminal repaints for the rest of the process.
/// </summary>
/// <remarks>
/// This suite shares one dispatcher across the assembly, so a replaced dispatcher is simulated with the one
/// a background thread gets: <c>Dispatcher.CurrentDispatcher</c> creates one per thread, and it never runs.
/// The throttle is static state shared by every test, so each test puts it back whatever happens.
/// </remarks>
[TestFixture]
public class RenderThrottleTimerTests
{
    private static FieldInfo Field(string name)
        => typeof(TerminalRenderThrottle).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    private static HashSet<Control> Pending => (HashSet<Control>)Field("Pending").GetValue(null)!;

    private static bool FrameScheduled => (bool)Field("_frameScheduled").GetValue(null)!;

    private static Dispatcher? FrameDispatcher => (Dispatcher?)Field("_frameDispatcher").GetValue(null);

    private static DispatcherTimer? CachedTimer
    {
        get => (DispatcherTimer?)Field("_delayTimer").GetValue(null);
        set => Field("_delayTimer").SetValue(null, value);
    }

    /// <summary>
    /// A frame interval of one second, the last frame 100 ms ago: the next request waits about 900 ms on the
    /// timer, so a slow machine would have to stall 900 ms before the request to push it onto the immediate
    /// path instead.
    /// </summary>
    private static void NextRequestTakesTheDelayedPath()
    {
        TerminalRenderThrottle.TargetFrameRate = 1;
        Field("_lastFrame").SetValue(null, DateTime.UtcNow - TimeSpan.FromMilliseconds(100));
    }

    private static Dispatcher AnotherThreadsDispatcher()
    {
        Dispatcher other = null!;
        var thread = new Thread(() => other = Dispatcher.CurrentDispatcher);
        thread.Start();
        thread.Join();
        Assert.That(other, Is.Not.SameAs(Dispatcher.UIThread), "sanity: a different dispatcher");
        return other;
    }

    private static void RunPostedWork() => Dispatcher.UIThread.RunJobs();

    private static bool PumpUntilFlushed(TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (FrameScheduled && DateTime.UtcNow < deadline)
        {
            // RunJobs promotes due timers only after it executes a job, so give it one to execute.
            Dispatcher.UIThread.Post(static () => { });
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        return !FrameScheduled;
    }

    private int _rate;

    [SetUp]
    public void CaptureRate() => _rate = TerminalRenderThrottle.TargetFrameRate;

    /// <summary>Leaves nothing armed or stuck for the rest of the suite, which renders through the same throttle.</summary>
    private void Restore()
    {
        // An armed timer on the current dispatcher would otherwise tick later and drain another test's frame.
        var timer = CachedTimer;
        if (timer != null && timer.Dispatcher == Dispatcher.UIThread)
            timer.Stop();
        CachedTimer = null;

        lock (Pending)
        {
            Pending.Clear();
            Field("_frameScheduled").SetValue(null, false);
            Field("_frameDispatcher").SetValue(null, null);
        }
        TerminalRenderThrottle.TargetFrameRate = _rate;
    }

    [AvaloniaTest]
    public void A_delayed_frame_is_flushed_by_a_timer_on_the_current_dispatcher()
    {
        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");

            NextRequestTakesTheDelayedPath();
            new Border().RequestInvalidate();
            RunPostedWork();
            Assert.That(CachedTimer?.IsEnabled, Is.True, "sanity: the request armed the delay timer");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "the delayed frame never flushed");
            var first = CachedTimer!;
            Assert.That(first.Dispatcher, Is.SameAs(Dispatcher.UIThread));

            // The point of the cache: the next delayed frame re-arms the same timer, not a new one.
            NextRequestTakesTheDelayedPath();
            new Border().RequestInvalidate();
            RunPostedWork();
            Assert.That(CachedTimer, Is.SameAs(first), "a second delayed frame built a new timer");
            Assert.That(first.IsEnabled, Is.True, "sanity: the second request re-armed it");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "the second delayed frame never flushed");
        }
        finally { Restore(); }
    }

    [AvaloniaTest]
    public void A_timer_cached_under_a_replaced_dispatcher_is_rebuilt_on_the_current_one()
    {
        DispatcherTimer stale = null!;
        var thread = new Thread(() => stale = new DispatcherTimer(DispatcherPriority.Input));
        thread.Start();
        thread.Join();
        Assert.That(stale.Dispatcher, Is.Not.SameAs(Dispatcher.UIThread), "sanity: the planted timer is stale");

        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");
            CachedTimer = stale;

            NextRequestTakesTheDelayedPath();
            new Border().RequestInvalidate();
            RunPostedWork();
            Assert.That(CachedTimer, Is.Not.SameAs(stale), "the stale timer was reused");
            Assert.That(CachedTimer?.IsEnabled, Is.True, "sanity: the request armed the rebuilt timer");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True,
                "a frame scheduled on a timer from a replaced dispatcher never flushes");
            Assert.That(CachedTimer!.Dispatcher, Is.SameAs(Dispatcher.UIThread));
        }
        finally { Restore(); }
    }

    [AvaloniaTest]
    public void A_frame_left_pending_on_a_replaced_dispatcher_does_not_block_new_frames()
    {
        var other = AnotherThreadsDispatcher();
        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");

            // A frame was scheduled on a dispatcher that was then replaced: its post never runs.
            lock (Pending)
            {
                Field("_frameScheduled").SetValue(null, true);
                Field("_frameDispatcher").SetValue(null, other);
            }

            new Border().RequestInvalidate();
            Assert.That(FrameDispatcher, Is.SameAs(Dispatcher.UIThread), "the request did not schedule a fresh frame");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "no frame ever flushed after the switch");
        }
        finally { Restore(); }
    }

    [AvaloniaTest]
    public void A_flush_for_a_replaced_dispatcher_leaves_the_current_frame_alone()
    {
        var other = AnotherThreadsDispatcher();
        var flush = typeof(TerminalRenderThrottle).GetMethod("Flush", BindingFlags.NonPublic | BindingFlags.Static)!;
        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");

            NextRequestTakesTheDelayedPath();
            new Border().RequestInvalidate();
            RunPostedWork();
            Assert.That(CachedTimer?.IsEnabled, Is.True, "sanity: the current frame is waiting on its timer");

            // The old dispatcher's callback turns up after all.
            flush.Invoke(null, new object[] { other });
            Assert.That(FrameScheduled, Is.True, "a stale flush cleared the current frame's flag");
            Assert.That(Pending, Has.Count.EqualTo(1), "a stale flush drained the current frame's batch");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "the current frame never flushed");
        }
        finally { Restore(); }
    }

    [AvaloniaTest]
    public void A_flush_is_not_starved_by_sustained_default_priority_work()
    {
        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");

            Field("_lastFrame").SetValue(null, DateTime.MinValue);   // the immediate path: a posted flush
            new Border().RequestInvalidate();

            // Sustained output: Default-priority work that keeps re-posting itself, as the view's per-chunk
            // scrollbar update and OutputReceived do. A flush below Default waits until it stops.
            var runs = 0;
            int? flushedAt = null;
            void Chunk()
            {
                runs++;
                if (flushedAt == null && !FrameScheduled)
                    flushedAt = runs;
                if (runs < 50)
                    Dispatcher.UIThread.Post(Chunk, DispatcherPriority.Default);
            }
            Dispatcher.UIThread.Post(Chunk, DispatcherPriority.Default);
            Dispatcher.UIThread.RunJobs();

            Assert.That(flushedAt, Is.Not.Null, "the flush waited until the output stopped");
        }
        finally { Restore(); }
    }
}
