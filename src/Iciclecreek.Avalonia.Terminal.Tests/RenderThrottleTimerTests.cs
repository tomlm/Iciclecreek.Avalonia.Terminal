using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// The render throttle's delayed frame, which waits out the rest of the frame interval on a cached
/// <see cref="DispatcherTimer"/>. A timer belongs to the dispatcher it was created on, so one cached under a
/// dispatcher that has since been replaced (Avalonia.Headless replaces Dispatcher.UIThread between tests
/// unless an assembly opts out) never ticks: the frame never flushes and no terminal repaints again.
/// </summary>
/// <remarks>
/// This suite shares one dispatcher across the assembly, so a replaced dispatcher is simulated: a timer is
/// created on a background thread, which binds it to that thread's dispatcher, one that never runs. The
/// throttle is static state shared by every test, so each test puts it back whatever happens.
/// </remarks>
[TestFixture]
public class RenderThrottleTimerTests
{
    private static FieldInfo Field(string name)
        => typeof(TerminalRenderThrottle).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    private static bool FrameScheduled => (bool)Field("_frameScheduled").GetValue(null)!;

    private static DispatcherTimer? CachedTimer
    {
        get => (DispatcherTimer?)Field("_delayTimer").GetValue(null);
        set => Field("_delayTimer").SetValue(null, value);
    }

    /// <summary>A frame "just happened", so the next request has to wait out the interval on the timer.</summary>
    private static void FrameJustFlushed() => Field("_lastFrame").SetValue(null, DateTime.UtcNow);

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

    /// <summary>Leaves nothing stuck for the rest of the suite, which renders through the same throttle.</summary>
    private static void Restore()
    {
        CachedTimer = null;
        if (FrameScheduled)
        {
            var pending = (System.Collections.Generic.HashSet<Control>)Field("Pending").GetValue(null)!;
            lock (pending)
            {
                pending.Clear();
                Field("_frameScheduled").SetValue(null, false);
            }
        }
    }

    [AvaloniaTest]
    public void A_delayed_frame_is_flushed_by_a_timer_on_the_current_dispatcher()
    {
        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");

            FrameJustFlushed();
            new Border().RequestInvalidate();
            Assert.That(FrameScheduled, Is.True, "sanity: the request is waiting on the delayed path");

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "the delayed frame never flushed");
            Assert.That(CachedTimer?.Dispatcher, Is.SameAs(Dispatcher.UIThread));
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
        Assert.That(stale.Dispatcher, Is.Not.SameAs(Dispatcher.UIThread),
            "sanity: the planted timer must belong to some other dispatcher");

        try
        {
            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True, "sanity: no frame left in flight");
            CachedTimer = stale;

            FrameJustFlushed();
            new Border().RequestInvalidate();

            Assert.That(PumpUntilFlushed(TimeSpan.FromSeconds(2)), Is.True,
                "a frame scheduled on a timer from a replaced dispatcher never flushes");
            Assert.That(CachedTimer, Is.Not.SameAs(stale));
            Assert.That(CachedTimer?.Dispatcher, Is.SameAs(Dispatcher.UIThread));
        }
        finally { Restore(); }
    }
}
