using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using NUnit.Framework;
using Porta.Pty;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// The view tells a program whether anybody can see it: the answer to <c>CSI ? 998 n</c>, and the
/// reports DEC private mode 2033 asks for.
/// </summary>
/// <remarks>
/// <para>Every assertion counts reports in what reached the pty, rather than reading the emulator's
/// <c>Visible</c>: a value that changed and was never sent, or was sent twice, is exactly the failure
/// a program would see. Nothing here waits on a clock. Changes are settled by running the dispatcher,
/// which is where the view queues its one recompute.</para>
/// <para>Hidden means nobody can possibly see the view: off the tree, it or an ancestor not visible,
/// or its window minimised or hidden. Anything else reports visible.</para>
/// </remarks>
[TestFixture]
public class VisibilityReportTests
{
    private const string Esc = "\u001b";
    private const string ShownReport = "\u001b[?999;1n";
    private const string HiddenReport = "\u001b[?999;2n";

    /// <summary>A view inside two borders inside a shown window, driving a recording connection.</summary>
    private sealed class Rig
    {
        public TerminalView View { get; } = new() { Process = "" };
        public Border Inner { get; }
        public Border Outer { get; }
        public Window Window { get; }
        public RecordingConnection Pty { get; } = new();

        public Rig(bool attach = true)
        {
            Inner = new Border { Child = View };
            Outer = new Border { Child = Inner };
            Window = new Window { Width = 800, Height = 600, Content = Outer };
            Window.Show();
            Window.UpdateLayout();
            Settle();
            if (attach)
                View.AttachConnection(Pty);
        }

        public int Shown => Count(Pty.Written, ShownReport);
        public int Hidden => Count(Pty.Written, HiddenReport);

        /// <summary>Turns mode 2033 on and checks the report it owes on being set.</summary>
        public void EnableReports()
        {
            View.Terminal.Write($"{Esc}[?2033h");
            Assert.That(Pty.Written, Is.EqualTo(ShownReport), "sanity: setting the mode reports the current state at once");
        }

        public void Close() => Window.Close();
    }

    private static void Settle() => Dispatcher.UIThread.RunJobs();

    private static int Count(string text, string what)
    {
        var count = 0;
        for (var at = text.IndexOf(what, StringComparison.Ordinal); at >= 0; at = text.IndexOf(what, at + what.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static Window ShowIn(Control content)
    {
        var window = new Window { Width = 800, Height = 600, Content = content };
        window.Show();
        window.UpdateLayout();
        Settle();
        return window;
    }

    // ---- the query ----------------------------------------------------------------------------

    [AvaloniaTest]
    public void CSI_998_n_is_answered_visible_while_shown_and_hidden_while_an_ancestor_is_hidden()
    {
        var rig = new Rig();
        try
        {
            rig.View.Terminal.Write($"{Esc}[?998n");
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport));

            rig.Outer.IsVisible = false;
            Settle();
            rig.View.Terminal.Write($"{Esc}[?998n");
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport),
                "mode 2033 is off, so the only reports are the two answers");
        }
        finally { rig.Close(); }
    }

    // ---- mode 2033 ----------------------------------------------------------------------------

    [AvaloniaTest]
    public void Mode_2033_reports_once_per_real_change_and_never_while_the_mode_is_off()
    {
        var rig = new Rig();
        try
        {
            rig.Outer.IsVisible = false;
            Settle();
            rig.Outer.IsVisible = true;
            Settle();
            Assert.That(rig.Pty.Written, Is.Empty, "the mode is off: no reports for a hide and a show");

            rig.EnableReports();

            rig.Outer.IsVisible = false;
            Settle();
            Assert.That((rig.Shown, rig.Hidden), Is.EqualTo((1, 1)), "hidden once");

            // A second hidden ancestor, and showing one of the two again, change nothing anybody can see.
            rig.Inner.IsVisible = false;
            Settle();
            rig.Outer.IsVisible = true;
            Settle();
            Assert.That((rig.Shown, rig.Hidden), Is.EqualTo((1, 1)), "still hidden: no report");

            rig.Inner.IsVisible = true;
            Settle();
            Assert.That((rig.Shown, rig.Hidden), Is.EqualTo((2, 1)), "shown once");

            // Hidden and shown again before the dispatcher gets to it: the final state is what it was.
            rig.Outer.IsVisible = false;
            rig.Outer.IsVisible = true;
            Settle();
            Assert.That((rig.Shown, rig.Hidden), Is.EqualTo((2, 1)), "a hide undone in the same turn sends nothing");

            rig.View.Terminal.Write($"{Esc}[?2033l");
            rig.Outer.IsVisible = false;
            Settle();
            Assert.That((rig.Shown, rig.Hidden), Is.EqualTo((2, 1)), "the mode is off again: no report");
        }
        finally { rig.Close(); }
    }

    [AvaloniaTest]
    public void A_program_that_sets_the_mode_while_hidden_is_told_hidden_and_then_shown()
    {
        var rig = new Rig();
        try
        {
            rig.Inner.IsVisible = false;
            Settle();
            Assert.That(rig.Pty.Written, Is.Empty, "sanity: the mode is off");

            rig.View.Terminal.Write($"{Esc}[?2033h");
            Assert.That(rig.Pty.Written, Is.EqualTo(HiddenReport), "setting the mode reports the state it finds");

            rig.Inner.IsVisible = true;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(HiddenReport + ShownReport));
        }
        finally { rig.Close(); }
    }

    // ---- what counts as hidden ----------------------------------------------------------------

    [AvaloniaTest]
    public void An_ancestor_hidden_and_shown_reports_hidden_and_then_shown()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();

            rig.Outer.IsVisible = false;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport));

            rig.Outer.IsVisible = true;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport + ShownReport));
        }
        finally { rig.Close(); }
    }

    [AvaloniaTest]
    public void Switching_to_another_tab_reports_hidden_and_switching_back_reports_shown()
    {
        var view = new TerminalView { Process = "" };
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "terminal", Content = view });
        tabs.Items.Add(new TabItem { Header = "other", Content = new TextBlock { Text = "other" } });
        var window = ShowIn(tabs);
        var pty = new RecordingConnection();
        try
        {
            view.AttachConnection(pty);
            view.Terminal.Write($"{Esc}[?2033h");
            Assert.That(pty.Written, Is.EqualTo(ShownReport), "sanity: the selected tab is visible");

            tabs.SelectedIndex = 1;
            Settle();
            Assert.That(pty.Written, Is.EqualTo(ShownReport + HiddenReport), "a background tab is hidden");
            Assert.That(view.IsLive, Is.True, "sanity: switching tabs kept the session");

            tabs.SelectedIndex = 0;
            Settle();
            Assert.That(pty.Written, Is.EqualTo(ShownReport + HiddenReport + ShownReport));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Minimising_the_window_reports_hidden_and_restoring_it_reports_shown()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();

            rig.Window.WindowState = WindowState.Minimized;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport));

            rig.Window.WindowState = WindowState.Normal;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport + ShownReport));

            // Maximised is still on screen.
            rig.Window.WindowState = WindowState.Maximized;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport + ShownReport));
        }
        finally { rig.Close(); }
    }

    [AvaloniaTest]
    public void Hiding_the_window_reports_hidden_and_showing_it_reports_shown()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();

            rig.Window.Hide();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport));

            rig.Window.Show();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport + ShownReport));
        }
        finally { rig.Close(); }
    }

    // ---- moves ----------------------------------------------------------------------------------

    [AvaloniaTest]
    public void Moving_to_another_window_sends_nothing_and_the_old_window_no_longer_counts()
    {
        var rig = new Rig();
        var other = ShowIn(new Border());
        try
        {
            rig.EnableReports();

            // A host that awaits between taking the view out and putting it back: the dispatcher runs
            // while the view is off the tree.
            rig.View.BeginReparent();
            rig.Inner.Child = null;
            Settle();
            ((Border)other.Content!).Child = rig.View;
            rig.View.EndReparent();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "visible before and after the move: nothing to report");
            Assert.That(rig.View.IsLive, Is.True, "sanity: the reparent kept the session");

            rig.Window.WindowState = WindowState.Minimized;
            Settle();
            rig.Window.Hide();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "the window the view left is not its window any more");

            other.WindowState = WindowState.Minimized;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport), "the window it moved to is");
        }
        finally { rig.Close(); other.Close(); }
    }

    [AvaloniaTest]
    public void Detaching_and_reattaching_sends_no_report()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();

            // In one turn, the way a template re-realisation or a synchronous move does it.
            rig.View.BeginReparent();
            rig.Inner.Child = null;
            rig.Inner.Child = rig.View;
            rig.View.EndReparent();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "detached and back in one turn");

            // And across turns.
            rig.View.BeginReparent();
            rig.Inner.Child = null;
            Settle();
            Settle();
            rig.Inner.Child = rig.View;
            rig.View.EndReparent();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "detached and back across turns");
        }
        finally { rig.Close(); }
    }

    [AvaloniaTest]
    public void Reattaching_somewhere_hidden_sends_one_report()
    {
        var rig = new Rig();
        var hiddenHost = new Border { IsVisible = false };
        var other = ShowIn(hiddenHost);
        try
        {
            rig.EnableReports();

            rig.View.BeginReparent();
            rig.Inner.Child = null;
            Settle();
            hiddenHost.Child = rig.View;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "held until the host says the move is over");

            rig.View.EndReparent();
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport));
        }
        finally { rig.Close(); other.Close(); }
    }

    [AvaloniaTest]
    public void A_session_attached_to_another_view_is_answered_for_that_view()
    {
        var rig = new Rig();
        var target = new TerminalView { Process = "" };
        var hiddenHost = new Border { Child = target, IsVisible = false };
        var other = ShowIn(hiddenHost);
        try
        {
            rig.View.Terminal.Write($"{Esc}[?998n");
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "sanity: the first view is visible");

            target.AttachConnection(rig.View.DetachConnection()!);
            target.Terminal.Write($"{Esc}[?998n");
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport));
        }
        finally { rig.Close(); other.Close(); }
    }

    [AvaloniaTest]
    public void Attaching_a_session_answers_from_the_current_state_before_a_queued_recompute_runs()
    {
        var rig = new Rig(attach: false);
        try
        {
            rig.Outer.IsVisible = false;   // queued, deliberately not settled
            rig.View.AttachConnection(rig.Pty);
            rig.View.Terminal.Write($"{Esc}[?998n");
            Assert.That(rig.Pty.Written, Is.EqualTo(HiddenReport));
        }
        finally { rig.Close(); }
    }

    /// <summary>
    /// A program the view starts itself, and that asks at once, is answered for where the view is now.
    /// </summary>
    /// <remarks>
    /// The question is already in the pty's output when the reader starts, so it is parsed the moment
    /// the reader does. The dispatcher is pumped only at Normal priority and above: the launch goes on
    /// after its spawn, and the recompute queued at Background for the hidden ancestor never gets to run.
    /// What the program hears is then whatever the launch set before starting the reader.
    /// </remarks>
    [AvaloniaTest]
    public void A_launched_session_is_answered_from_the_current_state_before_a_queued_recompute_runs()
    {
        var rig = new Rig(attach: false);
        var output = new PushStream();
        var pty = new RecordingConnection(output);
        output.Push($"{Esc}[?998n");
        rig.View.PtySpawnOverride = (_, _) => Task.FromResult<IPtyConnection>(pty);
        try
        {
            rig.Outer.IsVisible = false;   // queued at Background, deliberately never settled below
            _ = rig.View.LaunchProcess(null, "sh");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (pty.Written.Length == 0 && DateTime.UtcNow < deadline)
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);

            Assert.That(pty.Written, Is.EqualTo(HiddenReport));
        }
        finally { rig.Close(); output.Done(); }
    }

    /// <summary>
    /// A process the view launches does not inherit mode 2033 from the one before it in the same view.
    /// </summary>
    /// <remarks>
    /// The view is hidden while the relaunch is in flight and the dispatcher pumped only at Normal
    /// priority, so the only thing that can bring the emulator into line with it is the launch itself,
    /// before the new reader starts. With the old program's mode still set, that would send the new
    /// program a report it never asked for.
    /// </remarks>
    [AvaloniaTest]
    public void A_relaunched_process_is_not_sent_reports_the_previous_one_asked_for()
    {
        var rig = new Rig(attach: false);
        var firstOutput = new PushStream();
        var first = new RecordingConnection(firstOutput);
        var secondOutput = new PushStream();
        var second = new RecordingConnection(secondOutput);
        var spawns = new Queue<IPtyConnection>(new IPtyConnection[] { first, second });
        rig.View.PtySpawnOverride = (_, _) => Task.FromResult(spawns.Dequeue());
        try
        {
            var launch = rig.View.LaunchProcess(null, "sh");
            PumpUntil(() => launch.IsCompleted);
            firstOutput.Push($"{Esc}[?2033h");
            PumpUntil(() => first.Written.Length > 0);
            Assert.That(first.Written, Is.EqualTo(ShownReport), "sanity: the first program turned the mode on");

            rig.Outer.IsVisible = false;   // queued at Background, not settled while the relaunch runs
            var relaunch = rig.View.LaunchProcess(null, "sh");
            PumpUntil(() => relaunch.IsCompleted, DispatcherPriority.Normal);
            Settle();
            Assert.That(second.Written, Is.Empty, "the new program never asked for reports");
            Assert.That(first.Written, Is.EqualTo(ShownReport), "and the old one is gone");

            secondOutput.Push($"{Esc}[?2033h");
            PumpUntil(() => second.Written.Length > 0);
            rig.Outer.IsVisible = true;
            Settle();
            Assert.That(second.Written, Is.EqualTo(HiddenReport + ShownReport),
                "once it sets the mode itself it is told the state, then each change");
        }
        finally { rig.Close(); firstOutput.Done(); secondOutput.Done(); }
    }

    /// <summary>
    /// A view built inside a hidden ancestor, with its connection attached before it had an emulator,
    /// answers hidden from the start.
    /// </summary>
    /// <remarks>
    /// The question is already in the pty's output, so the reader answers it as soon as initialisation
    /// starts it, and the dispatcher is pumped only at Normal priority: what the emulator was given when
    /// it was built is the only thing that can have set the answer.
    /// </remarks>
    [AvaloniaTest]
    public void A_view_initialised_inside_a_hidden_ancestor_answers_hidden_before_a_queued_recompute_runs()
    {
        var hiddenHost = new Border { IsVisible = false };
        var window = ShowIn(hiddenHost);
        var output = new PushStream();
        var pty = new RecordingConnection(output);
        output.Push($"{Esc}[?998n");
        var view = new TerminalView { Process = "" };
        try
        {
            view.AttachConnection(pty);   // no emulator yet: the reader waits for one
            hiddenHost.Child = view;      // initialised here, and the reader started
            PumpUntil(() => pty.Written.Length > 0, DispatcherPriority.Normal);

            Assert.That(pty.Written, Is.EqualTo(HiddenReport));
        }
        finally { window.Close(); output.Done(); }
    }

    /// <summary>
    /// Runs the dispatcher until <paramref name="done"/>, at <paramref name="priority"/> and above only
    /// when given, so a test can keep a Background recompute queued. Bounded, so a regression fails
    /// the assertion after it rather than hanging the run.
    /// </summary>
    private static void PumpUntil(Func<bool> done, DispatcherPriority? priority = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline)
            Dispatcher.UIThread.RunJobs(priority);
    }

    // ---- where the report goes ----------------------------------------------------------------

    [AvaloniaTest]
    public void A_read_only_view_sends_no_report()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();
            rig.View.IsReadOnly = true;

            rig.Outer.IsVisible = false;
            Settle();
            rig.View.IsReadOnly = false;
            Settle();
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport), "a report raised while read-only expires with it");
        }
        finally { rig.Close(); }
    }

    /// <summary>
    /// A report raised while a reply with a stale permit is being sent goes out, and the stale replies
    /// still do not.
    /// </summary>
    /// <remarks>
    /// The view drops any reply raised on the UI thread under a permit a read-only toggle has retired.
    /// The visibility report is kept before that check, so it is not swallowed by it; and only what the
    /// view's own assignment raises is kept, so nothing else gets past it. Driven from inside the
    /// clipboard reply's own InputSent, which is where the stale permit is in force.
    /// </remarks>
    [AvaloniaTest]
    public async Task A_report_raised_under_a_stale_reply_permit_is_sent_and_the_stale_replies_are_not()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();
            rig.View.Terminal.Options.ClipboardReadEnabled = true;
            await rig.Window.Clipboard!.SetTextAsync("text");

            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.View.InputSent += (_, data) =>
            {
                if (ran.Task.IsCompleted || !data.StartsWith($"{Esc}]52", StringComparison.Ordinal))
                    return;
                ran.SetResult();

                rig.View.IsReadOnly = true;
                rig.View.IsReadOnly = false;       // the clipboard reply's permit is stale from here
                rig.Outer.IsVisible = false;
                rig.View.SyncVisibility();         // report raised with the stale permit in force
                rig.View.Terminal.Write($"{Esc}[6n");   // a reply raised under it: still dropped
            };

            // The clipboard is read on the dispatcher, which runs while this awaits.
            rig.View.Terminal.Write($"{Esc}]52;c;?\a");
            await ran.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Settle();

            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport + HiddenReport),
                "the report went out; the clipboard reply and the cursor report raised under the stale permit did not");
        }
        finally { rig.Close(); }
    }

    // ---- lifetime -----------------------------------------------------------------------------

    [AvaloniaTest]
    public void A_recompute_queued_before_dispose_does_nothing_after_it()
    {
        var rig = new Rig();
        try
        {
            rig.EnableReports();
            rig.Outer.IsVisible = false;   // queued
            rig.View.Dispose();

            Assert.DoesNotThrow(Settle);
            Assert.That(rig.Pty.Written, Is.EqualTo(ShownReport));
        }
        finally { rig.Close(); }
    }

    [AvaloniaTest]
    public void A_queued_recompute_does_not_keep_the_view_alive()
    {
        var view = QueueRecomputeAndDrop();

        // Deliberately no dispatcher run until the end: the queued job is what is under test.
        for (var i = 0; i < 5 && view.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(view.IsAlive, Is.False, "the queued recompute is keeping the view alive");
        Assert.DoesNotThrow(Settle, "and runs harmlessly once its view is gone");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference QueueRecomputeAndDrop()
    {
        // Never shown, so nothing but the queued job could be holding it.
        var view = new TerminalView { Process = "" };
        view.BeginReparent();
        view.EndReparent();   // queues one recompute
        return new WeakReference(view);
    }
}
