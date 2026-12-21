using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using XTerm.Selection;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class TerminalSnapshotTests
{
    [AvaloniaTest]
    public void An_unrealised_control_has_no_emulator_to_capture_or_reset()
    {
        using var control = new TerminalControl { Process = "" };
        Assert.That(control.CaptureSnapshot(), Is.Null);
        Assert.DoesNotThrow(control.ResetEmulator);
    }

    [AvaloniaTest]
    public void Selection_and_colours_stay_with_the_original_live_cells()
    {
        using var window = new TerminalWindow { Process = "" }.Realise();
        try
        {
            var terminal = window.Terminal;
            Assert.That(window.CaptureSnapshot(TerminalSnapshotScope.Selection), Is.Null);
            terminal.Options.KeyboardActionModeAllowed = true;
            terminal.Write("one\r\ntwo\u001b[2h");
            terminal.Selection.StartSelection(1, 0);
            terminal.Selection.UpdateSelection(2, 1);
            terminal.Selection.EndSelection();
            terminal.Colors.SetColor(7, 0x123456);
            terminal.Colors.SetForeground(0xabcdef);

            var state = window.CaptureSnapshot(TerminalSnapshotScope.Metadata)!;
            Assert.That(state.RowCount, Is.Zero);
            Assert.That(state.KeyboardLocked, Is.True);
            var snapshot = window.CaptureSnapshot(TerminalSnapshotScope.Selection)!;
            terminal.Selection.ClearSelection();
            terminal.Colors.SetColor(7, 0);
            terminal.Colors.SetForeground(0);
            terminal.Write("\rnew");

            Assert.That(snapshot.Selection, Is.EqualTo(new SelectionRange(1, 0, 2, 1)));
            Assert.That(snapshot.Colors[7], Is.EqualTo(0x123456));
            Assert.That(snapshot.Colors.Foreground, Is.EqualTo(0xabcdef));
            Assert.That(snapshot.Cols, Is.EqualTo(terminal.Cols));
            Assert.That(snapshot.RowCount, Is.EqualTo(2));
            Assert.That(snapshot.GetLine(1)!.TranslateToString(true), Is.EqualTo("two"));
            Assert.That(snapshot.GetLine(2), Is.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Scrolling_keeps_the_original_order_but_recycling_expires_the_affected_line()
    {
        using var control = new TerminalControl { Process = "", BufferSize = 5 };
        var host = TerminalHost.Show(control);
        try
        {
            var terminal = control.Terminal;
            var buffer = terminal.Buffer;
            for (int i = 0; i < terminal.Rows + 4; i++)
                terminal.Write($"row{i}\r\n");
            Assert.That(buffer.BaseY, Is.EqualTo(5));
            control.ViewportY = 1;
            var viewport = control.CaptureSnapshot()!;
            Assert.That(viewport.FirstRow, Is.EqualTo(1));
            Assert.That(viewport.RowCount, Is.EqualTo(terminal.Rows));
            Assert.That(viewport.GetLine(0), Is.Null);

            var snapshot = control.CaptureSnapshot(TerminalSnapshotScope.Buffer)!;
            var original = buffer.GetLine(1)!;
            original.IsWrapped = true;
            terminal.Write("another\r\n");

            Assert.That(buffer.GetLine(0), Is.SameAs(original));
            Assert.That(snapshot.GetLine(0), Is.Null, "the first history line was recycled");
            var copy = snapshot.GetLine(1)!;
            Assert.That(copy, Is.Not.SameAs(original));
            Assert.That(copy.IsWrapped, Is.False);
            Assert.That(copy.TranslateToString(true), Is.EqualTo("row1"));
            terminal.Reset();
            Assert.That(snapshot.GetLine(1), Is.Null, "the reset rewrote the history line");
            Assert.That(copy.TranslateToString(true), Is.EqualTo("row1"));
            Assert.That(snapshot.GetLine(5)!.TranslateToString(true), Is.EqualTo("row5"));
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void Reset_drops_the_normal_screen_selection_and_search()
    {
        using var control = new TerminalControl { Process = "" };
        var host = TerminalHost.Show(control);
        try
        {
            control.Terminal.Write("selected");
            control.Terminal.Selection.SelectAll();
            Assert.That(control.CaptureSnapshot(TerminalSnapshotScope.Selection), Is.Not.Null);
            Assert.That(control.FindInBuffer("selected"), Is.EqualTo(1));

            control.ResetEmulator();

            Assert.That(control.CaptureSnapshot(TerminalSnapshotScope.Selection), Is.Null);
            Assert.That(control.FindNext(), Is.False);
            Assert.That(control.CurrentLineText, Is.Empty);
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void Reset_leaves_the_alternate_screen_and_resumes_following()
    {
        using var window = new TerminalWindow { Process = "" }.Realise();
        try
        {
            var terminal = window.Terminal;
            for (int i = 0; i < terminal.Rows + 2; i++)
                terminal.Write("line\r\n");
            window.ViewportY = 0;
            terminal.Write("\u001b[?1049h\u001b[?2004hfull screen");
            Dispatcher.UIThread.RunJobs();
            Assert.That(window.IsAlternateBuffer, Is.True);
            window.ResetEmulator();
            Dispatcher.UIThread.RunJobs();

            Assert.That(window.IsAlternateBuffer, Is.False);
            Assert.That(terminal.BracketedPasteMode, Is.False);
            Assert.That(window.IsFollowingTail, Is.True);
            Assert.That(window.ViewportY, Is.EqualTo(window.MaxScrollback));
            Assert.That(window.CurrentLineText, Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Reset_waits_for_the_whole_output_chunk() =>
        DuringOutput("after", (view, _) =>
        {
            view.ResetEmulator();
            Assert.That(view.CurrentLineText, Is.Empty);
        });

    [AvaloniaTest]
    public void Capture_waits_for_the_whole_output_chunk() =>
        DuringOutput("after", (view, _) =>
        {
            var snapshot = view.CaptureSnapshot()!;
            Assert.That(snapshot.GetLine(snapshot.FirstRow + snapshot.RowCount - 1)!.TranslateToString(true),
                Is.EqualTo("after"));
        });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Capture_omits_the_previous_selection_before_switch_cleanup_runs(bool returnToNormal)
    {
        var switches = returnToNormal ? "\u001b[?1049h\u001b[?1049l" : "\u001b[?1049h";
        DuringOutput(switches + "\u001b[2;1Hnew", (view, before) =>
        {
            Assert.That(before.Selection, Is.Not.Null);
            Assert.That(view.CaptureSnapshot(TerminalSnapshotScope.Selection), Is.Null);
            Assert.That(view.Terminal.IsAlternateBufferActive, Is.EqualTo(!returnToNormal));
            Assert.That(view.CaptureSnapshot(TerminalSnapshotScope.Metadata)!.Selection, Is.Null);
            Assert.That(view.CaptureSnapshot()!.Selection, Is.Null);

            Dispatcher.UIThread.RunJobs();
            Assert.That(view.Terminal.Selection.HasSelection, Is.False);
            SelectRow(view);
            Assert.That(view.CaptureSnapshot(TerminalSnapshotScope.Selection), Is.Not.Null);
        }, SelectRow);

        static void SelectRow(TerminalView view)
        {
            view.Terminal.Selection.StartSelection(0, 0);
            view.Terminal.Selection.UpdateSelection(2, 0);
            view.Terminal.Selection.EndSelection();
        }
    }

    [AvaloniaTest]
    public void History_validation_waits_for_the_whole_output_chunk() =>
        DuringOutput("\u001bc", (_, snapshot) => Assert.That(snapshot.GetLine(0), Is.Null));

    // BellRang runs inside the reader's Write. Hold it until the UI thread tries
    // the operation, then let the rest of the same chunk change the answer.
    private static void DuringOutput(string suffix, Action<TerminalView, TerminalSnapshot> operation,
        Action<TerminalView>? prepare = null)
    {
        using var view = new TerminalView { Process = "" };
        var host = TerminalHost.Show(view);
        var pty = new PushConnection();
        using var entered = new ManualResetEventSlim();
        using var starting = new ManualResetEventSlim();
        var ui = Thread.CurrentThread;
        var timeout = TimeSpan.FromSeconds(5);
        bool returned = false, blocked = false;
        try
        {
            view.AttachConnection(pty);
            for (int i = 0; i < view.Terminal.Rows; i++)
                view.Terminal.Write("before\r\n");
            view.ViewportY = view.MaxScrollback;
            prepare?.Invoke(view);
            var before = view.CaptureSnapshot(TerminalSnapshotScope.Buffer)!;
            view.Terminal.BellRang += (_, _) =>
            {
                entered.Set();
                if (starting.Wait(timeout))
                    blocked = SpinWait.SpinUntil(() => Volatile.Read(ref returned)
                        || (ui.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout) && !Volatile.Read(ref returned);
            };
            pty.Push("\a" + suffix);
            Assert.That(entered.Wait(timeout), Is.True, "the reader did not reach the bell");
            starting.Set();
            operation(view, before);
            Volatile.Write(ref returned, true);
            Assert.That(blocked, Is.True, "the operation must wait for the PTY reader");
        }
        finally
        {
            Volatile.Write(ref returned, true);
            starting.Set();
            pty.Done();
            host.Close();
        }
    }
}
