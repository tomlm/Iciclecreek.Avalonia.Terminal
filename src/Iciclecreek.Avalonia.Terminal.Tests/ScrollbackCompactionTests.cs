using System.Collections.Concurrent;
using System.Text;
using Avalonia.Controls;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Porta.Pty;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// Once output goes quiet the view finishes packing its scrollback, in bounded steps under the
/// terminal lock, and then stops.
/// </summary>
/// <remarks>
/// <para>The emulator packs by itself only inside Write -- the first write after a pause packs up to
/// 1,024 rows -- so a terminal that floods and then falls silent would keep nearly all its history
/// unpacked. The view's pass is what finishes it.</para>
/// <para>The quiet period runs on <see cref="TerminalView.CompactionClock"/>, a fake clock here, so
/// nothing sleeps: a test delivers output, steps the clock, and counts the steps that ran. The pass
/// then runs on the test's thread, inside <c>Advance</c>. One test leaves the real clock in place to
/// show the pass runs on its own thread without the UI thread.</para>
/// </remarks>
[TestFixture]
public class ScrollbackCompactionTests
{
    private static readonly TimeSpan Quiet = TerminalView.CompactionQuietPeriod;
    /// <summary>A hang guard, not a timing: every wait ends on its condition long before this on any machine.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The most rows the emulator packs by itself, in the first write after a real 50 ms pause.
    /// Whether that happened depends on the machine's speed, so no assertion may depend on it.
    /// </summary>
    private const int EmulatorPacksAtMost = 1024;

    /// <summary>
    /// A connection the test feeds, which says when the read loop has come back for more -- that is,
    /// when the chunk before has been through ConsumeOutputChunk completely, arming included.
    /// </summary>
    private sealed class QuietConnection : IPtyConnection
    {
        private readonly FeedStream _stream = new();
        public Stream ReaderStream => _stream;
        public Stream WriterStream { get; } = new MemoryStream();
        public int ExitCode => 0;
        public int Pid => -1;
        public bool WaitForExit(int milliseconds) => false;
        public void Kill() { }
        public void Resize(int columns, int rows) { }
        public void Dispose() => _stream.Close();
        public event EventHandler<PtyExitedEventArgs>? ProcessExited { add { } remove { } }

        private int _fed;

        /// <summary>Queues <paramref name="text"/> as one read and waits until it has been delivered.</summary>
        /// <remarks>Each read returns one chunk, so the loop starts read N+1 only once chunk N has been
        /// through ConsumeOutputChunk completely.</remarks>
        public void Say(string text)
        {
            var fed = ++_fed;
            _stream.Feed(Encoding.UTF8.GetBytes(text));
            Wait(() => _stream.Reads > fed, "the read loop to deliver the chunk and come back for the next");
        }

        private sealed class FeedStream : Stream
        {
            private readonly BlockingCollection<byte[]> _queue = new();
            private int _reads;

            /// <summary>Reads started: one more than the chunks fully delivered, while the loop waits.</summary>
            public int Reads => Volatile.Read(ref _reads);

            public void Feed(byte[] bytes) => _queue.Add(bytes);

            public override int Read(byte[] buffer, int offset, int count)
            {
                Interlocked.Increment(ref _reads);
                try
                {
                    var chunk = _queue.Take();
                    Assert.That(chunk.Length, Is.LessThanOrEqualTo(count), "sanity: a chunk is one read");
                    chunk.CopyTo(buffer, offset);
                    return chunk.Length;
                }
                catch (InvalidOperationException) { return 0; }
            }

            public override void Close() { _queue.CompleteAdding(); base.Close(); }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private static void Wait(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition() && DateTime.UtcNow < deadline)
            Thread.Sleep(1);
        Assert.That(condition(), Is.True, $"timed out waiting for {what}");
    }

    private static (TerminalView View, Window Window, QuietConnection Pty) Attached(FakeTimeProvider clock, TerminalView? view = null)
    {
        view ??= new TerminalView { Process = "", BufferSize = 20_000, CompactionClock = clock };
        var window = TerminalHost.Show(view);
        window.UpdateLayout();
        var pty = new QuietConnection();
        view.AttachConnection(pty);
        return (view, window, pty);
    }

    /// <summary><paramref name="count"/> numbered lines in one chunk, each with a red word in it.</summary>
    private static string Lines(int count, string tag = "line")
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
            sb.Append(tag).Append(' ').Append(i).Append(" \u001b[31mred\u001b[0m \u001b[1;44mbold on blue\u001b[0m\r\n");
        return sb.ToString();
    }

    /// <summary>Lets output stay quiet for long enough that any pass armed by it runs to its end.</summary>
    /// <remarks>Two periods: the first look still sees the output that armed it, and waits one more.</remarks>
    private static void StayQuiet(FakeTimeProvider clock)
    {
        clock.Advance(Quiet);
        clock.Advance(Quiet);
    }

    private static int History(TerminalView view) => view.Terminal.Buffer.YBase;

    /// <summary>The number of steps a pass packing <paramref name="rows"/> takes: full ones, then one that finds nothing.</summary>
    private static int StepsFor(long rows) => (int)((rows + TerminalView.CompactionStepRows - 1) / TerminalView.CompactionStepRows) + 1;

    // ---- the pass ------------------------------------------------------------------------------

    [AvaloniaTest]
    public void A_flood_then_silence_ends_with_every_history_row_packed_and_nothing_left_running()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(5000));
            Assert.That(History(view), Is.GreaterThan(4000), "sanity: the flood went into the scrollback");
            Assert.That(view.CompactionArmed, Is.True, "the flood armed a pass");
            Assert.That(view.CompactionSteps, Is.Zero, "and nothing packs while output is still this recent");

            StayQuiet(clock);

            // The emulator packs up to 1,024 rows itself after the write that follows a pause; the
            // view's pass packs the rest.
            var packed = view.CompactionRowsPacked;
            Assert.That(packed, Is.GreaterThanOrEqualTo(History(view) - EmulatorPacksAtMost), "the pass packed the history the flood left");
            Assert.That(view.CompactionSteps, Is.EqualTo(StepsFor(packed)), "full steps, then the one that found nothing left");
            Assert.That(view.CompactionArmed, Is.False, "the pass disarmed once nothing was left");
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");

            var steps = view.CompactionSteps;
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.That(view.CompactionSteps, Is.EqualTo(steps), "an idle terminal does no repeating work");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_pass_with_nothing_to_pack_takes_one_step_and_stops()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say("prompt$ ");
            Assert.That(History(view), Is.Zero, "sanity: no scrollback");

            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.EqualTo(1), "one step, which found nothing");
            Assert.That(view.CompactionArmed, Is.False);

            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.That(view.CompactionSteps, Is.EqualTo(1), "and nothing after it");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_flood_arms_once_and_waits_for_quiet_however_many_chunks_arrive()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            // Output keeps landing inside every quiet period: nothing packs, however long it goes on.
            for (var i = 0; i < 20; i++)
            {
                pty.Say(Lines(100, $"burst{i}"));
                clock.Advance(Quiet / 2);
            }
            Assert.That(view.CompactionSteps, Is.Zero, "no step runs while output keeps coming");

            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.GreaterThan(0), "once it stops, the pass runs");
            Assert.That(view.CompactionArmed, Is.False);
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void New_output_between_steps_stops_the_pass_until_output_goes_quiet_again()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(5000));

            var seamCalls = 0;
            view.BeforeCompactionStep = () =>
            {
                // After the first step: the process speaks again.
                if (++seamCalls == 2)
                    pty.Say("more output\r\n");
            };

            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.EqualTo(1), "the output that arrived after the first step stopped the pass");
            Assert.That(view.CompactionArmed, Is.True, "and left it armed for the next quiet spell");

            view.BeforeCompactionStep = null;
            StayQuiet(clock);
            Assert.That(view.CompactionArmed, Is.False, "the next quiet spell finished it");
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "with nothing left unpacked");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    // ---- the option ----------------------------------------------------------------------------

    [AvaloniaTest]
    public void With_the_option_off_nothing_is_armed_and_turning_it_on_packs_at_the_next_quiet_spell()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            view.Terminal.Options.CompactScrollback = false;
            pty.Say(Lines(4000));
            Assert.That(view.CompactionArmed, Is.False, "the option off arms nothing");

            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.Zero);

            // On while idle: nothing needs to happen until output does.
            view.Terminal.Options.CompactScrollback = true;
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.That(view.CompactionSteps, Is.Zero, "turning it on starts nothing by itself");

            // This write may come after a real pause, in which case the emulator packs up to 1,024 rows
            // itself; 4,000 lines leave the view more than 2,000 to pack either way.
            pty.Say("prompt$ ");
            StayQuiet(clock);
            Assert.That(view.CompactionRowsPacked, Is.GreaterThanOrEqualTo(History(view) - EmulatorPacksAtMost)
                .And.GreaterThan(2000), "the next quiet spell packed what was left");
            Assert.That(view.CompactionArmed, Is.False);
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void Turning_the_option_off_while_armed_ends_the_pass_at_its_first_step()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(3000));
            view.Terminal.Options.CompactScrollback = false;

            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.EqualTo(1), "one step, which the emulator answered with nothing");
            Assert.That(view.CompactionRowsPacked, Is.Zero);
            Assert.That(view.CompactionArmed, Is.False);
        }
        finally { window.Close(); pty.Dispose(); }
    }

    // ---- sessions and views --------------------------------------------------------------------

    [AvaloniaTest]
    public void A_detached_session_is_not_packed()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(3000));
            Assert.That(view.CompactionArmed, Is.True, "sanity");

            view.DetachConnection();
            StayQuiet(clock);

            Assert.That(view.CompactionSteps, Is.Zero, "the pending pass refused a session that is gone");
            Assert.That(view.CompactionArmed, Is.False, "and disarmed");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_disposed_view_is_not_packed()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(3000));
            view.Dispose();

            Assert.DoesNotThrow(() => StayQuiet(clock));
            Assert.That(view.CompactionSteps, Is.Zero);
            Assert.That(view.CompactionArmed, Is.False);
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_view_that_cannot_paint_yet_arms_nothing()
    {
        var clock = new FakeTimeProvider();
        var view = new TerminalView { Process = "", CompactionClock = clock };
        var pty = new PushConnection();
        try
        {
            view.AttachConnection(pty);
            pty.Push(Lines(100));
            Wait(() => Parked(pty), "the reader to refuse the chunk and park it");

            StayQuiet(clock);
            Assert.That(view.CompactionArmed, Is.False);
            Assert.That(view.CompactionSteps, Is.Zero);
        }
        finally { pty.Done(); view.Dispose(); }
    }

    /// <summary>Whether a refused chunk is parked for <paramref name="pty"/>, looked at under the readers' gate.</summary>
    private static bool Parked(IPtyConnection pty)
    {
        var handover = PendingHandoverBytes.For(pty);
        if (!handover.Gate.Wait(0))
            return false;
        try
        {
            if (handover.Claim() is not { } bytes)
                return false;
            handover.Unclaim(bytes);
            return true;
        }
        finally { handover.Gate.Release(); }
    }

    [AvaloniaTest]
    public void Two_views_keep_separate_passes()
    {
        var clock = new FakeTimeProvider();
        var (a, wa, ptyA) = Attached(clock);
        var (b, wb, ptyB) = Attached(clock);
        try
        {
            ptyA.Say(Lines(3000));
            ptyB.Say("prompt$ ");
            Assert.That(a.CompactionArmed && b.CompactionArmed, Is.True, "sanity: both armed");

            StayQuiet(clock);

            Assert.That(a.CompactionRowsPacked, Is.GreaterThan(1500), "A packed its own flood");
            Assert.That(b.CompactionRowsPacked, Is.Zero, "B had nothing to pack");
            Assert.That(b.CompactionSteps, Is.EqualTo(1), "and took the single step that found that out");
            Assert.That(a.CompactionArmed || b.CompactionArmed, Is.False);
        }
        finally { wa.Close(); wb.Close(); ptyA.Dispose(); ptyB.Dispose(); }
    }

    [AvaloniaTest]
    public void A_session_moved_to_another_view_is_packed_there_and_never_by_the_view_it_left()
    {
        var clock = new FakeTimeProvider();
        var (a, wa, pty) = Attached(clock);
        var b = new TerminalView { Process = "", BufferSize = 20_000, CompactionClock = clock };
        var wb = TerminalHost.Show(b);
        try
        {
            pty.Say(Lines(3000, "before"));
            Assert.That(a.CompactionArmed, Is.True, "sanity");

            b.AttachConnection(a.DetachConnection()!);
            pty.Say(Lines(3000, "after"));
            Assert.That(b.CompactionArmed, Is.True, "the new owner's output armed the new owner");

            StayQuiet(clock);

            Assert.That(a.CompactionSteps, Is.Zero, "the view the session left packed nothing");
            Assert.That(a.CompactionArmed, Is.False, "and its pass disarmed");
            Assert.That(b.CompactionRowsPacked, Is.GreaterThan(1500), "the view it moved to packed what it painted");
            Assert.That(b.CompactionArmed, Is.False);

            // Output from B's session later arms B again, and only B.
            pty.Say(Lines(2000, "later"));
            StayQuiet(clock);
            Assert.That(a.CompactionSteps, Is.Zero, "still never touched by the view it left");
        }
        finally { wa.Close(); wb.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_chunk_that_arms_late_for_the_session_it_came_from_does_not_cost_the_newer_session_its_pass()
    {
        var clock = new FakeTimeProvider();
        var (view, window, old) = Attached(clock);
        var newer = new QuietConnection();
        try
        {
            var lost = view.SessionId;

            // The old session's reader writes its last chunk and releases the lock; before it arms, a
            // new session attaches, floods and arms.
            view.AttachConnection(newer);
            newer.Say(Lines(3000, "newer"));
            Assert.That(view.CompactionArmed, Is.True, "sanity: the newer session's output armed a pass");

            // Then the old reader arms, for the session it came from, over the newer session's arming.
            view.ArmCompactionAfterOutput(lost);

            // The first look still sees the flood, the second refuses the old session and re-arms for
            // the newer one, and one more period runs that pass.
            StayQuiet(clock);
            clock.Advance(Quiet);

            Assert.That(view.CompactionRowsPacked, Is.GreaterThan(1500), "the newer session's flood was packed");
            Assert.That(view.CompactionArmed, Is.False, "and its pass ended");
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");

            var steps = view.CompactionSteps;
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.That(view.CompactionSteps, Is.EqualTo(steps), "and nothing runs after it");
        }
        finally { window.Close(); old.Dispose(); newer.Dispose(); }
    }

    /// <remarks>
    /// The case with nothing pending is the control: the same view, the same output, the same detach,
    /// but its pass has already run to the end. If that case stays alive, something other than the
    /// timer holds the view and the pending case proves nothing.
    /// </remarks>
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_pending_pass_does_not_keep_a_closed_view_alive(bool pending)
    {
        var clock = new FakeTimeProvider();
        var pty = new QuietConnection();
        try
        {
            var view = DetachWithAPassPendingOrNot(clock, pty, pending);

            // The paint throttle holds every view that asked for a frame until that frame is drawn.
            Assert.That(PumpUntilFrameFlushed(), Is.True, "sanity: the paint throttle let go of its frame");

            // Collected and pumped until the view goes or patience runs out. Whatever else holds a view
            // for a moment -- a posted job, a dispatcher timer due within a frame -- lets go on its own;
            // the fake clock never advances here, so a pending pass that held the view would hold it
            // for the whole wait.
            var deadline = DateTime.UtcNow + Patience;
            while (view.IsAlive && DateTime.UtcNow < deadline)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Dispatcher.UIThread.Post(static () => { });
                Dispatcher.UIThread.RunJobs();
                if (view.IsAlive)
                    Thread.Sleep(5);
            }

            Assert.That(view.IsAlive, Is.False, pending
                ? "the pending pass is keeping the closed view alive"
                : "control: something other than the pass keeps the view alive, so this test proves nothing");
            Assert.DoesNotThrow(() => StayQuiet(clock), "a timer outliving its view finds nothing to do");
        }
        finally { pty.Dispose(); }
    }

    /// <summary>Pumps the UI thread until the paint throttle has drawn its pending frame, as RenderThrottleTimerTests does.</summary>
    private static bool PumpUntilFrameFlushed()
    {
        var scheduled = typeof(TerminalRenderThrottle).GetField("_frameScheduled",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var deadline = DateTime.UtcNow + Patience;
        while ((bool)scheduled.GetValue(null)! && DateTime.UtcNow < deadline)
        {
            // RunJobs promotes due timers only after it executes a job, so give it one to execute.
            Dispatcher.UIThread.Post(static () => { });
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        return !(bool)scheduled.GetValue(null)!;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference DetachWithAPassPendingOrNot(FakeTimeProvider clock, QuietConnection pty, bool pending)
    {
        // Joined to a logical root that is laid out but never shown, which is what builds the emulator,
        // then taken out again. A shown and closed headless window keeps its content alive by itself.
        var view = new TerminalView { Process = "", BufferSize = 20_000, CompactionClock = clock };
        var root = new Window { Content = view };
        root.Measure(new global::Avalonia.Size(800, 600));
        root.Arrange(new global::Avalonia.Rect(0, 0, 800, 600));
        Assert.That(view.Terminal, Is.Not.Null, "sanity: joining a logical root built the emulator");
        root.Content = null;

        view.AttachConnection(pty);
        pty.Say(Lines(2000));
        if (!pending)
            StayQuiet(clock);
        Assert.That(view.CompactionArmed, Is.EqualTo(pending), "sanity: a pass is pending, or has finished");

        view.DetachConnection();
        Dispatcher.UIThread.RunJobs();
        return new WeakReference(view);
    }

    // ---- resize --------------------------------------------------------------------------------

    [AvaloniaTest]
    public void A_resize_that_restores_packed_rows_arms_a_pass_that_packs_them_again()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(3000));
            StayQuiet(clock);
            Assert.That(view.CompactionArmed, Is.False, "sanity: all packed and idle");
            var before = view.CompactionRowsPacked;

            // Narrower than the lines: reflow re-wraps every one of them, restoring the rows it rewrites.
            var cols = view.Terminal.Cols;
            view.Width = 200;
            window.UpdateLayout();
            Assert.That(view.Terminal.Cols, Is.LessThan(20).And.LessThan(cols), "sanity: narrower than the lines");
            Assert.That(view.CompactionArmed, Is.True, "the re-grid armed a pass");

            StayQuiet(clock);
            Assert.That(view.CompactionRowsPacked - before, Is.GreaterThan(1000), "the rows the reflow restored were packed again");
            Assert.That(view.CompactionArmed, Is.False);
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    // ---- what a view scrolled back into history shows ------------------------------------------

    [AvaloniaTest]
    public void A_view_scrolled_back_into_history_draws_the_same_text_and_styles_after_packing()
    {
        var collection = new InterFontCollection();
        FontManager.Current.AddFontCollection(collection);
        var clock = new FakeTimeProvider();
        var view = new TerminalView { Process = "", BufferSize = 20_000, CompactionClock = clock, FontFamily = RenderingTestHost.Inter };
        var (_, window, pty) = Attached(clock, view);
        try
        {
            view.Terminal.Options.CompactScrollback = false;   // no packing by the emulator on the way in
            pty.Say(Lines(4000));
            view.Terminal.Options.CompactScrollback = true;
            // After a real pause the emulator packs up to 1,024 rows itself in this write, from the oldest
            // row up. The viewport sits above those, so its rows are unpacked when the first frame is drawn
            // whether that happened or not, and 4,000 lines leave the view more than 2,000 to pack.
            pty.Say("prompt$ ");

            view.ViewportY = 2 * EmulatorPacksAtMost;
            Dispatcher.UIThread.RunJobs();
            // Highlighted rows, which keep runs of their own keyed on the row's cache.
            var selection = view.Terminal.Selection;
            selection.StartSelection(2, view.ViewportY + 2);
            selection.UpdateSelection(12, view.ViewportY + 4);
            selection.EndSelection();
            Assert.That(view.ViewportY, Is.EqualTo(2 * EmulatorPacksAtMost), "sanity: the viewport is where it was put");
            Assert.That(view.ViewportY + view.Terminal.Rows, Is.LessThan(History(view)), "sanity: the viewport shows history rows");

            var before = Describe(view);
            Assert.That(before.Count(d => d.StartsWith("glyph")), Is.GreaterThan(view.Terminal.Rows), "sanity: the frame drew text");

            StayQuiet(clock);
            Assert.That(view.CompactionRowsPacked, Is.GreaterThan(2000), "sanity: the view packed the history");
            for (var row = 0; row < view.Terminal.Rows; row++)
                Assert.That(view.Terminal.Buffer.GetLine(view.ViewportY + row)!.Cache, Is.Null,
                    "sanity: packing dropped every visible row's runs, so the next frame reads the packed cells");

            var after = Describe(view);
            Assert.That(after, Is.EqualTo(before), "the same frame, drawn from packed rows");
        }
        finally
        {
            window.Close();
            pty.Dispose();
            FontManager.Current.RemoveFontCollection(collection.Key);
        }
    }

    /// <summary>Every drawing in a frame: its kind, where it goes, its colours and, for text, its characters and glyphs.</summary>
    private static List<string> Describe(TerminalView view) =>
        RenderingTestHost.Frame(view).Select(d => d.Item switch
        {
            GlyphRunDrawing g => $"glyph {d.Matrix} {g.GlyphRun.BaselineOrigin} {Colour(g.Foreground)} '{new string(g.GlyphRun.Characters.Span)}' "
                                 + string.Join(",", g.GlyphRun.GlyphInfos.Select(i => $"{i.GlyphIndex}:{i.GlyphAdvance}")),
            GeometryDrawing s => $"shape {d.Matrix} {s.Geometry?.Bounds} {Colour(s.Brush)} {Colour(s.Pen?.Brush)}",
            var other => $"{other.GetType().Name} {d.Matrix}",
        }).ToList();

    private static string Colour(IBrush? brush) => brush is ISolidColorBrush solid ? $"{solid.Color}@{solid.Opacity}" : brush?.GetType().Name ?? "-";

    // ---- threads -------------------------------------------------------------------------------

    [AvaloniaTest]
    public void A_pass_runs_to_its_end_on_another_thread_without_the_UI_thread()
    {
        // The real clock, and the UI thread never pumped while the pass runs: if a step waited on the
        // UI thread, or ran there, it could not finish.
        var view = new TerminalView { Process = "", BufferSize = 20_000 };
        var window = TerminalHost.Show(view);
        window.UpdateLayout();
        var pty = new QuietConnection();
        try
        {
            // Recording before the output that arms the timer, so no step can run unrecorded.
            var uiThread = Environment.CurrentManagedThreadId;
            var stepThreads = new ConcurrentBag<int>();
            view.BeforeCompactionStep = () => stepThreads.Add(Environment.CurrentManagedThreadId);

            view.AttachConnection(pty);
            pty.Say(Lines(5000));

            Wait(() => !view.CompactionArmed, "the pass to finish");   // deliberately no RunJobs

            Assert.That(view.CompactionSteps, Is.GreaterThan(1));
            Assert.That(stepThreads, Has.Count.GreaterThanOrEqualTo(view.CompactionSteps), "every step was recorded");
            Assert.That(stepThreads, Does.Not.Contain(uiThread), "no step ran on the UI thread");
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    [AvaloniaTest]
    public void A_step_holding_the_lock_never_waits_for_the_UI_thread_while_the_UI_thread_takes_the_lock()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(5000));

            // The pass on a worker, as the timer runs it, while the UI thread keeps taking the terminal
            // lock -- ClearScreen-style -- and is never pumped.
            var done = new ManualResetEventSlim();
            Exception? failure = null;
            var worker = new Thread(() =>
            {
                try { StayQuiet(clock); }
                catch (Exception ex) { failure = ex; }
                finally { done.Set(); }
            }) { IsBackground = true };
            worker.Start();

            // The lock is taken with the hang guard as its timeout, so a step that held it while waiting
            // for the UI thread fails this test instead of hanging the run. CurrentLineText then takes it
            // again, re-entrantly, as the real caller does.
            var terminalLock = typeof(TerminalView)
                .GetField("_terminalLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(view)!;
            var uiTookTheLock = true;
            var deadline = DateTime.UtcNow + Patience;
            while (uiTookTheLock && !done.IsSet && DateTime.UtcNow < deadline)
            {
                uiTookTheLock = Monitor.TryEnter(terminalLock, Patience);
                if (uiTookTheLock)
                {
                    try { _ = view.CurrentLineText; }
                    finally { Monitor.Exit(terminalLock); }
                }
            }
            // Failed: pump so a step waiting on the UI thread can go on and end the pass, and cleanup can
            // take the lock rather than hang.
            for (var pumpUntil = DateTime.UtcNow + Patience; !uiTookTheLock && !done.IsSet && DateTime.UtcNow < pumpUntil; Thread.Sleep(1))
                Dispatcher.UIThread.RunJobs();

            Assert.That(uiTookTheLock, Is.True, "the UI thread waited past the hang guard for a lock a step held");
            Assert.That(done.Wait(Patience), Is.True, "the pass blocked");
            Assert.That(failure, Is.Null);
            Assert.That(view.CompactionArmed, Is.False);
            Assert.That(view.Terminal.CompactScrollback(), Is.Zero, "nothing was left unpacked");
        }
        finally { window.Close(); pty.Dispose(); }
    }

    // ---- failure -------------------------------------------------------------------------------

    [AvaloniaTest]
    public void A_pass_that_throws_after_a_newer_session_armed_still_packs_for_that_session()
    {
        var clock = new FakeTimeProvider();
        var (view, window, old) = Attached(clock);
        var newer = new QuietConnection();
        try
        {
            old.Say(Lines(3000));

            // Mid-pass, a new session takes the view and speaks -- finding a pass pending, it schedules
            // nothing of its own -- and then the pass fails.
            view.BeforeCompactionStep = () =>
            {
                view.BeforeCompactionStep = null;
                view.AttachConnection(newer);
                newer.Say(Lines(3000, "newer"));
                throw new InvalidOperationException("boom");
            };
            Assert.DoesNotThrow(() => StayQuiet(clock));
            Assert.That(view.CompactionSteps, Is.Zero, "sanity: the failed pass packed nothing");

            StayQuiet(clock);
            Assert.That(view.CompactionRowsPacked, Is.GreaterThan(1500), "the newer session's output was packed");
            Assert.That(view.CompactionArmed, Is.False, "and its pass ended");
        }
        finally { window.Close(); old.Dispose(); newer.Dispose(); }
    }

    [AvaloniaTest]
    public void A_pass_that_throws_stops_packing_for_that_session_and_takes_nothing_down()
    {
        var clock = new FakeTimeProvider();
        var (view, window, pty) = Attached(clock);
        try
        {
            pty.Say(Lines(3000));
            view.BeforeCompactionStep = () => throw new InvalidOperationException("boom");

            Assert.DoesNotThrow(() => StayQuiet(clock), "the failure must not escape the timer callback");
            Assert.That(view.CompactionArmed, Is.False, "the failed pass disarmed");

            view.BeforeCompactionStep = null;
            pty.Say(Lines(100));
            Assert.That(view.CompactionArmed, Is.False, "and that session is not armed again");
            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.Zero);

            // A new session gets packing back.
            var failed = pty;
            view.AttachConnection(pty = new QuietConnection());
            failed.Dispose();
            pty.Say(Lines(3000));
            Assert.That(view.CompactionArmed, Is.True, "a new session arms again");
            StayQuiet(clock);
            Assert.That(view.CompactionSteps, Is.GreaterThan(0));
        }
        finally { window.Close(); pty.Dispose(); }
    }
}
