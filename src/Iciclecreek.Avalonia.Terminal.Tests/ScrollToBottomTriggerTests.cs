using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using NUnit.Framework;
using static Iciclecreek.Terminal.ScrollToBottomTriggers;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class ScrollToBottomTriggerTests
{
    [AvaloniaTest]
    [TestCase("together", Output, true, true)]
    [TestCase("separate", Output, true, true)]
    [TestCase("split", Output, true, true)]
    [TestCase("bare", Output, true, false)]
    [TestCase("bare-split", Output, true, false)]
    [TestCase("alternate-only", Output, true, false)]
    [TestCase("together", Keystroke, true, false)]
    [TestCase("together", Output, false, false)]
    public async Task Normal_output_before_alternate_round_trip_obeys_policy(
        string delivery, ScrollToBottomTriggers triggers, bool autoScroll, bool jump)
    {
        using var session = new Session(triggers);
        var view = session.View;
        view.AutoScrollToBottom = autoScroll;
        var parked = view.MaxScrollback - 10;
        view.ViewportY = parked;
        var normal = delivery is "bare" or "bare-split" or "alternate-only" ? "" : "normal";
        const string enter = "\x1b[?1049h";
        const string exit = "\x1b[?1049l";
        if (delivery == "separate")
        {
            await session.Push(normal);
            await session.Push(enter + exit);
        }
        else if (delivery is "split" or "bare-split")
        {
            await session.Push(normal + enter);
            await session.Push(exit);
        }
        else
            await session.Push(normal + enter + (delivery == "alternate-only" ? "alt" : "") + exit);

        Assert.That(view.Terminal.IsAlternateBufferActive, Is.False);
        Assert.That(view.ViewportY, Is.EqualTo(jump ? view.MaxScrollback : parked));
        Assert.That(view.IsFollowingTail, Is.EqualTo(jump));
    }

    [AvaloniaTest]
    public void Win32_commit_stays_with_its_session_when_following_reenters_the_view()
    {
        using var session = new Session(Keystroke);
        var view = session.View;
        view.Terminal.Write("\x1b[?9001h");
        view.ScrollToTop();
        var original = view.SessionId;
        Stream? writer = null;
        view.PropertyChanged += (_, e) =>
        {
            if (e.Property == TerminalView.ViewportYProperty && view.SessionId == original)
            {
                var connection = view.DetachConnection()!;
                writer = connection.WriterStream;
                view.AttachConnection(connection);
            }
        };
        session.Type("é");
        Assert.That(view.SessionId, Is.Not.EqualTo(original));
        Assert.That(writer!.Length, Is.Zero);
        Assert.That(session.Input, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(Keystroke, true, true)]
    [TestCase(Output, true, false)]
    [TestCase(Keystroke, false, false)]
    public void Win32_text_commits_follow_the_keystroke_policy_once(
        ScrollToBottomTriggers triggers, bool autoScroll, bool jump)
    {
        using var session = new Session(triggers);
        var view = session.View;
        view.Terminal.Write("\x1b[?9001h");
        view.AutoScrollToBottom = autoScroll;
        var parked = view.MaxScrollback - 10;
        view.ViewportY = parked;
        session.Type("é");
        Assert.That(session.Input, Is.EqualTo("\x1b[231;0;233;1;0;1_\x1b[231;0;233;0;0;1_"));
        Assert.That(view.ViewportY, Is.EqualTo(jump ? view.MaxScrollback : parked));

        session.Press(Key.A);
        var sent = session.Input;
        Assert.That(sent, Does.Contain("\x1b[65;"));
        view.ViewportY = parked;
        session.Type("a");
        Assert.That(view.ViewportY, Is.EqualTo(parked), "a duplicate is not a new keystroke");
        Assert.That(session.Input, Is.EqualTo(sent));
    }

    [AvaloniaTest]
    [TestCase("together", Output, true, true)]
    [TestCase("twice", Output, true, true)]
    [TestCase("separate", Output, true, true)]
    [TestCase("split", Output, true, true)]
    [TestCase("bare", Output, true, false)]
    [TestCase("bare-split", Output, true, false)]
    [TestCase("together", Keystroke, true, false)]
    [TestCase("together", Output, false, false)]
    public async Task Normal_output_after_alternate_exit_obeys_policy(
        string delivery, ScrollToBottomTriggers triggers, bool autoScroll, bool jump)
    {
        using var session = new Session(triggers);
        var view = session.View;
        view.AutoScrollToBottom = autoScroll;
        var parked = view.MaxScrollback - 10;
        view.ViewportY = parked;
        await session.Push("\x1b[?1049halternate");
        Assert.That(view.Terminal.IsAlternateBufferActive, Is.True);
        var exit = "\x1b[?1049l";
        if (delivery is "split" or "bare-split")
        {
            await session.Push(exit[..^1]);
            exit = exit[^1..];
        }
        if (delivery == "separate")
        {
            await session.Push(exit);
            Assert.That(view.ViewportY, Is.EqualTo(parked));
            exit = "";
        }
        var bare = delivery is "bare" or "bare-split";
        var after = delivery == "twice" ? "\x1b[?1049h\x1b[?1049l" : "";
        await session.Push(exit + (bare ? "" : "normal") + after);
        Assert.That(view.Terminal.IsAlternateBufferActive, Is.False);
        if (!bare)
        {
            var buffer = view.Terminal.Buffer;
            Assert.That(buffer.GetLine(buffer.YBase + buffer.Y)!.TranslateToString(true), Does.Contain("normal"));
        }
        Assert.That(view.ViewportY, Is.EqualTo(jump ? view.MaxScrollback : parked));
        Assert.That(view.IsFollowingTail, Is.EqualTo(jump));
    }

    [AvaloniaTest]
    public async Task Disabled_follow_uses_the_normal_top_when_exit_and_scroll_share_a_read()
    {
        using var session = new Session(Output);
        var view = session.View;
        view.AutoScrollToBottom = false;
        var top = view.MaxScrollback;
        await session.Push("\x1b[?1049h");
        await session.Push("\x1b[?1049lmore\r\n");
        Assert.That(view.MaxScrollback, Is.GreaterThan(top));
        Assert.That(view.ViewportY, Is.EqualTo(top));
        Assert.That(view.IsFollowingTail, Is.False);
    }

    [AvaloniaTest]
    [TestCase("pending")]
    [TestCase("returned")]
    [TestCase("arrived")]
    public async Task Select_all_only_deletes_at_the_requested_column(string response)
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("$ \x1b]133;B\ahello\x1b[D");
        Assert.That(await view.SelectInputAsync(), Is.True);
        if (response != "pending")
            await session.Push("\x1b[C");
        if (response == "returned")
            await session.Push("\x1b[D");
        var before = session.Input;
        session.Type("z");
        var count = response == "arrived" ? 5 : 0;
        Assert.That(session.Input[before.Length..], Is.EqualTo(new string('\x7f', count) + "z")
            .Or.EqualTo(new string('\b', count) + "z"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Cursor_motion_on_the_same_row_retires_a_keyboard_selection(bool keyDown)
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("$ \x1b]133;B\ahello");
        session.Press(Key.Left, KeyModifiers.Shift);
        Assert.That(view.Terminal.Selection.GetSelectionText(), Is.EqualTo("o"));
        view.Terminal.Write("\x1b[D");
        if (keyDown) session.Press(Key.Z);
        else session.Type("z");
        Assert.That(session.Input, Is.EqualTo("z"));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Wrapped_select_all_accepts_the_End_response(bool delayed, bool cut)
    {
        using var session = new Session(None);
        var view = session.View;
        var command = WrappedInput(view);
        if (!delayed)
            view.InputSent += Respond;
        void Respond(object? sender, string text)
        {
            view.InputSent -= Respond;
            view.Terminal.Write("\x1b[B");
        }

        Assert.That(await view.SelectInputAsync(), Is.True);
        if (delayed)
            await session.Push("\x1b[B");
        Assert.That(view.Terminal.Selection.GetSelectionText(), Is.EqualTo(command));
        var before = session.Input;
        Assert.That(before, Is.Not.Empty);
        if (cut) Assert.That(await view.CutAsync(), Is.True);
        else session.Type("z");
        var suffix = cut ? "" : "z";
        Assert.That(session.Input[before.Length..], Is.EqualTo(new string('\x7f', command.Length) + suffix)
            .Or.EqualTo(new string('\b', command.Length) + suffix));
    }

    [AvaloniaTest]
    [TestCase("column", false)]
    [TestCase("column", true)]
    [TestCase("prompt", false)]
    [TestCase("prompt", true)]
    [TestCase("viewport", false)]
    [TestCase("viewport", true)]
    [TestCase("session", false)]
    [TestCase("session", true)]
    public async Task Wrapped_select_all_rejects_a_different_context(string change, bool delayed)
    {
        using var session = new Session(None);
        var view = session.View;
        WrappedInput(view);
        var next = new PushConnection();
        try
        {
            void Respond(object? sender, string text)
            {
                view.InputSent -= Respond;
                view.Terminal.Write("\x1b[B");
                switch (change)
                {
                    case "column": view.Terminal.Write("\x1b[D"); break;
                    case "prompt": view.Terminal.Write("\x1b]133;B\a"); break;
                    case "viewport": view.ScrollToTop(); break;
                    case "session": view.AttachConnection(next); break;
                }
            }
            if (!delayed)
                view.InputSent += Respond;
            var selected = await view.SelectInputAsync();
            if (delayed)
                Respond(null, "");
            Assert.That(selected, Is.EqualTo(delayed));
            var before = session.Input;
            session.Type("z");
            Assert.That(session.Input, Is.EqualTo(before + "z"));
        }
        finally { next.Done(); }
    }

    private static string WrappedInput(TerminalView view)
    {
        // End must move down a row to column 3. Start directly above that cell.
        var command = new string('a', view.Terminal.Cols - 2) + "end";
        view.Terminal.Write("$ \x1b]133;B\a" + command + "\x1b[A");
        Assert.That(view.Terminal.Buffer.X, Is.EqualTo(3));
        return command;
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Offscreen_shift_selection_cannot_delete_live_input(bool keyDown)
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("$ \x1b]133;B\ahello");
        view.ScrollToTop();
        session.Press(Key.Left, KeyModifiers.Shift);
        if (keyDown) session.Press(Key.Z);
        else session.Type("z");
        Assert.That(session.Input, Is.EqualTo("z"));
        Assert.That(view.ViewportY, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Reset_relearns_an_unmarked_prompt_on_the_same_row()
    {
        using var session = new Session(None);
        var view = session.View;
        await session.Push("\u001b[Hlong$ \u001b]133;B\aold");
        var row = view.Terminal.Buffer.YBase;
        Assert.That(view.InputStart, Is.EqualTo((row, 6)));

        view.ResetEmulator();
        Assert.That(view.InputStart, Is.EqualTo((-1, 0)));
        await session.Push("> ");
        session.Type("n");
        Assert.That(view.InputStart, Is.EqualTo((row, 2)));
        await session.Push("next");
        session.Press(Key.Home, KeyModifiers.Shift);
        Assert.That(view.Terminal.Selection.GetSelectionText(), Is.EqualTo("next"));
    }

    [AvaloniaTest]
    public async Task Reset_invalidates_a_pending_select_even_when_the_cursor_is_reused()
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("\u001b[H$ \u001b]133;B\ahello");
        view.InputSent += Reset;
        void Reset(object? sender, string text)
        {
            view.InputSent -= Reset;
            view.ResetEmulator();
            view.Terminal.Write("changed"); // Same session, row and column as "$ hello".
        }

        Assert.That(await view.SelectInputAsync(), Is.False);
        Assert.That(view.CurrentLineText, Is.EqualTo("changed"));
        Assert.That(view.Terminal.Selection.HasSelection, Is.False);
    }

    /// <summary>
    /// With the cursor already on the first row, ClearAboveCursor moves the scrollback's rows into the trim
    /// count and the viewport to zero, so every value a pending select compares comes out the same. The
    /// select must still give up rather than bring back a selection the clear removed.
    /// </summary>
    [AvaloniaTest]
    public async Task ClearAboveCursor_invalidates_a_pending_select_with_the_cursor_on_the_first_row()
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("\u001b[H$ \u001b]133;B\ahello");
        Assert.That(view.MaxScrollback, Is.GreaterThan(0), "sanity: scrollback above the cursor");
        view.InputSent += Clear;
        void Clear(object? sender, string text)
        {
            view.InputSent -= Clear;
            view.ClearAboveCursor();
        }

        Assert.That(await view.SelectInputAsync(), Is.False);
        Assert.That(view.MaxScrollback, Is.Zero, "sanity: the clear ran");
        Assert.That(view.Terminal.Selection.HasSelection, Is.False);
        Assert.That(view.CurrentLineText, Is.EqualTo("$ hello"));
        Assert.That(view.InputStart, Is.EqualTo((0, 2)), "the input start still points at the prompt's row");
    }

    [AvaloniaTest]
    public void A_new_prompt_on_the_same_row_retires_the_old_keyboard_selection()
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("$ \x1b]133;B\ahello");
        session.Press(Key.Left, KeyModifiers.Shift);
        Assert.That(view.Terminal.Selection.GetSelectionText(), Is.EqualTo("o"));
        view.Terminal.Write("\r$ \x1b]133;B\aworld");
        session.Type("z");
        Assert.That(session.Input, Is.EqualTo("z"));
    }

    [AvaloniaTest]
    public async Task Select_input_does_not_edit_an_offscreen_prompt()
    {
        using var session = new Session(None);
        session.View.Terminal.Write("$ \x1b]133;B\ahello");
        session.View.ScrollToTop();
        var selected = await session.View.SelectInputAsync();
        session.Type("z");
        Assert.That(session.Input, Is.EqualTo("z"));
        Assert.That(selected, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_live_selection_cannot_delete_after_its_row_becomes_history(bool replacement)
    {
        using var session = new Session(None);
        var view = session.View;
        view.Terminal.Write("$ \x1b]133;B\ahello");
        session.Press(Key.Left, KeyModifiers.Shift);
        Assert.That(view.Terminal.Selection.GetSelectionText(), Is.EqualTo("o"));
        var next = new PushConnection();
        try
        {
            if (replacement)
                view.AttachConnection(next);
            else
                view.Terminal.Write("\r\n$ \x1b]133;B\aworld");
            session.Type("z");
            Assert.That(session.Input, Is.EqualTo("z"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public async Task Disabled_follow_preserves_the_parked_line_when_the_ring_trims()
    {
        using var session = new Session(Output);
        var view = session.View;
        view.BufferSize = 120;
        view.Terminal.Write(string.Concat(Enumerable.Range(0, 240).Select(i => $"row {i}\r\n")));
        view.AutoScrollToBottom = false;
        view.ViewportY = view.MaxScrollback - 20;
        var parked = view.ViewportY;
        string Top() => view.Terminal.Buffer.GetLine(view.ViewportY)!.TranslateToString(true);
        var before = Top();
        Assert.That(before, Does.StartWith("row "));
        await session.Push("more\r\nnext\r\n");
        Assert.That(view.ViewportY, Is.EqualTo(parked - 2));
        Assert.That(Top(), Is.EqualTo(before));
        Assert.That(view.IsFollowingTail, Is.False);
    }

    [AvaloniaTest]
    [TestCase(None, false, false)]
    [TestCase(Keystroke, true, false)]
    [TestCase(Output, false, true)]
    [TestCase(Keystroke | Output, true, true)]
    public async Task Keyboard_and_output_resume_independently(ScrollToBottomTriggers triggers,
        bool onKey, bool onOutput)
    {
        using var session = new Session(triggers);
        var view = session.View;
        var tail = view.MaxScrollback;
        var parked = tail - 10;
        view.ViewportY = parked;
        session.Press(Key.LeftShift);
        Assert.That(view.ViewportY, Is.EqualTo(parked));

        session.Press(Key.Up);
        Assert.That(view.ViewportY, Is.EqualTo(onKey ? tail : parked));
        view.ViewportY = parked;
        session.Type("é");
        Assert.That(view.ViewportY, Is.EqualTo(onKey ? tail : parked));
        Assert.That(session.Input, Is.EqualTo("\x1b[Aé"), "both keyboard paths sent input");

        view.ViewportY = parked;
        await session.Push("prompt without newline");
        Assert.That(view.MaxScrollback, Is.EqualTo(tail));
        Assert.That(view.ViewportY, Is.EqualTo(onOutput ? tail : parked));
        Assert.That(view.IsFollowingTail, Is.EqualTo(onOutput));
    }

    [AvaloniaTest]
    public async Task A_parked_view_only_resumes_after_output_is_written()
    {
        using var session = new Session(Output);
        var view = session.View;
        view.ScrollToTop();
        bool? followingDuringWrite = null;
        view.Terminal.LineFed += (_, _) => followingDuringWrite = view.IsFollowingTail;

        await session.Push("another line\r\n");

        Assert.That(followingDuringWrite, Is.False);
        Assert.That(view.IsFollowingTail, Is.True);
        Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));
    }

    [AvaloniaTest]
    public async Task None_preserves_manual_jumps_and_following_at_the_bottom()
    {
        using var session = new Session(None);
        var view = session.View;
        view.ScrollToTop();
        await session.Push("more\r\n");
        Assert.That(view.ViewportY, Is.Zero);

        view.FollowTail();
        var tail = view.MaxScrollback;
        Assert.That(view.ViewportY, Is.EqualTo(tail));
        await session.Push("next\r\n");
        Assert.That(view.MaxScrollback, Is.GreaterThan(tail));
        Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));

        view.ScrollToTop();
        var jump = TerminalKeyGestures.ScrollToBottom[0];
        session.Press(jump.Key, jump.KeyModifiers);
        Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));
        Assert.That(session.Input, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Master_switch_blocks_both_triggers_but_allows_explicit_scrolling()
    {
        using var session = new Session(Keystroke | Output);
        var view = session.View;
        view.AutoScrollToBottom = false;
        view.ScrollToTop();
        session.Press(Key.Up);
        session.Type("a");
        await session.Push("output\r\n");
        view.FollowTail();
        Assert.That(view.ViewportY, Is.Zero);
        view.ScrollToBottom();
        var tail = view.MaxScrollback;
        Assert.That(view.ViewportY, Is.EqualTo(tail));
        await session.Push("another\r\n");
        Assert.That(view.MaxScrollback, Is.GreaterThan(tail));
        Assert.That(view.ViewportY, Is.EqualTo(tail));
    }

    [AvaloniaTest]
    public async Task Alternate_screen_activity_leaves_normal_scrollback_parked()
    {
        using var session = new Session(Keystroke | Output);
        var view = session.View;
        var parked = view.MaxScrollback - 10;
        view.ViewportY = parked;
        await session.Push("\x1b[?1049h");
        Assert.That(view.Terminal.IsAlternateBufferActive, Is.True);
        session.Press(Key.Up);
        session.Type("x");
        await session.Push("alternate");
        await session.Push("\x1b[?1049l");
        Assert.That(view.Terminal.IsAlternateBufferActive, Is.False);
        Assert.That(view.ViewportY, Is.EqualTo(parked));
        Assert.That(view.IsFollowingTail, Is.False);
        await session.Push("normal");
        Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));
    }

    [AvaloniaTest]
    public async Task Output_applies_to_the_views_exit_notice_but_not_raw_emulator_writes()
    {
        using var session = new Session(None);
        var view = session.View;
        view.ScrollToTop();
        view.ScrollToBottomTriggers = Output;
        Assert.That(view.ViewportY, Is.Zero, "changing policy alone must not jump");
        view.Terminal.WriteLine("raw");
        Assert.That(view.ViewportY, Is.Zero);
        await session.Exit();
        Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));
        Assert.That(view.IsFollowingTail, Is.True);
    }

    [AvaloniaTest]
    public void FollowTail_is_safe_before_initialization()
    {
        using var view = new TerminalView { Process = "", AutoScrollToBottom = false };
        Assert.DoesNotThrow(view.FollowTail);
        view.AutoScrollToBottom = true;
        Assert.DoesNotThrow(view.FollowTail);
    }

    [AvaloniaTest]
    public void Window_and_control_forward_the_default_and_live_changes()
    {
        Assert.That(new TerminalView().ScrollToBottomTriggers, Is.EqualTo(Keystroke));
        Assert.That(new TerminalControl().ScrollToBottomTriggers, Is.EqualTo(Keystroke));
        var window = new TerminalWindow { Process = "" };
        Assert.That(window.ScrollToBottomTriggers, Is.EqualTo(Keystroke));
        window.ScrollToBottomTriggers = Output;
        window.Realise();
        try
        {
            var control = window.Control();
            Assert.That(control.ScrollToBottomTriggers, Is.EqualTo(Output));
            Assert.That(control.View().ScrollToBottomTriggers, Is.EqualTo(Output));
            window.ScrollToBottomTriggers = None;
            Assert.That(control.View().ScrollToBottomTriggers, Is.EqualTo(None));
        }
        finally { window.Close(); }
    }

    private sealed class Session : IDisposable
    {
        private readonly Window _window;
        private readonly PushConnection _connection = new();
        public TerminalView View { get; }
        public string Input { get; private set; } = "";

        public Session(ScrollToBottomTriggers triggers)
        {
            View = new TerminalView { Process = "", ScrollToBottomTriggers = triggers, OutputReceivedOnReadTask = true };
            _window = TerminalHost.Show(View);
            _window.UpdateLayout();
            View.Terminal.Write(string.Concat(Enumerable.Repeat("line\r\n", View.Terminal.Rows + 30)));
            View.AttachConnection(_connection);
            View.Focus();
            View.InputSent += (_, text) => Input += text;
            Assert.That(View.MaxScrollback, Is.GreaterThan(10));
        }

        public void Press(Key key, KeyModifiers modifiers = default) =>
            View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

        public void Type(string text) =>
            View.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });

        public async Task Push(string text)
        {
            // Read-task delivery runs after parsing, even for a chunk that never advances YBase.
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOutput(object? sender, OutputReceivedEventArgs args) => received.TrySetResult(args.Output);
            View.OutputReceived += OnOutput;
            try
            {
                _connection.Push(text);
                Assert.That(await received.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(text));
            }
            finally { View.OutputReceived -= OnOutput; }
        }

        public async Task Exit()
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            View.ProcessExited += (_, _) => exited.TrySetResult();
            _connection.Done();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public void Dispose()
        {
            _connection.Done();
            _window.Close();
        }
    }
}
