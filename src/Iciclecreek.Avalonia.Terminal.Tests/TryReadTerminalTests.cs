using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using XTerm.Common;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// <see cref="TerminalView.TryReadTerminal"/> runs a host's read under the lock the PTY reader
/// writes under, so what it reads comes from one moment.
/// </summary>
[TestFixture]
public class TryReadTerminalTests
{
    // Hang guards only. Every wait below ends on a signal long before this.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [AvaloniaTest]
    public void Output_waits_until_the_read_returns()
    {
        using var view = new TerminalView { Process = "" };
        var host = TerminalHost.Show(view);
        var pty = new PushConnection();
        using var reaching = new ManualResetEventSlim();
        using var wrote = new ManualResetEventSlim();
        Thread? reader = null;
        try
        {
            view.AttachConnection(pty);
            // Raised on the reader's thread just before it takes the lock to write the chunk.
            view.BeforeChunkConsumed = () =>
            {
                Volatile.Write(ref reader, Thread.CurrentThread);
                reaching.Set();
            };
            // Raised from inside Terminal.Write, so only once the reader holds the lock.
            view.Terminal.BellRang += (_, _) => wrote.Set();

            bool reached = false, blocked = false, wroteDuringRead = true;
            Assert.That(view.TryReadTerminal(_ =>
            {
                pty.Push("\a");
                reached = reaching.Wait(HangGuard);
                // Nothing between the signal and the lock waits, so the reader can only be asleep
                // here because it is blocked on the lock this read holds.
                blocked = reached && SpinWait.SpinUntil(() => wrote.IsSet
                    || (Volatile.Read(ref reader)!.ThreadState & ThreadState.WaitSleepJoin) != 0, HangGuard);
                wroteDuringRead = wrote.IsSet;
                return 0;
            }, out _), Is.True);

            Assert.That(reached, Is.True, "the reader never reached the chunk");
            Assert.That(wroteDuringRead, Is.False, "output was written while the read was running");
            Assert.That(blocked, Is.True, "the reader never blocked on the read");
            Assert.That(wrote.Wait(HangGuard), Is.True, "output did not resume after the read returned");
        }
        finally
        {
            view.BeforeChunkConsumed = null;
            pty.Done();
            host.Close();
        }
    }

    [AvaloniaTest]
    public void Cursor_rows_marks_and_shell_state_read_together_agree_while_output_streams()
    {
        const int prompts = 300, holdAt = 150;
        using var view = new TerminalView { Process = "" };
        var host = TerminalHost.Show(view);
        var pty = new PushConnection();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var chunks = 0;
        try
        {
            view.AttachConnection(pty);
            // One push is one read, so this stops the reader, outside the lock, before chunk holdAt:
            // a read part way through is certain rather than left to scheduling.
            view.BeforeChunkConsumed = () =>
            {
                if (Interlocked.Increment(ref chunks) == holdAt + 1)
                {
                    held.Set();
                    release.Wait(HangGuard);
                }
            };
            // Each chunk passes through states where the shell is running and the cursor sits on an
            // unmarked output line, and ends with the cursor after a new marked prompt, waiting for input.
            var writer = Task.Run(() =>
            {
                for (int i = 0; i < prompts; i++)
                    pty.Push($"\u001b]133;C\u0007\r\nout {i}\r\n\u001b]133;D;0\u0007\u001b]133;A\u0007P{i}\u001b]133;B\u0007");
            });

            var expectedMarks = new[]
            {
                ShellIntegrationMark.CommandFinished, ShellIntegrationMark.PromptStart, ShellIntegrationMark.CommandStart,
            };
            var reads = 0;

            // The prompt the cursor is after, once every part of the read agrees.
            int ReadPrompt()
            {
                Assert.That(view.TryReadTerminal(t =>
                {
                    var buffer = t.Buffer;
                    var line = buffer.GetLine(buffer.YBase + buffer.Y);
                    return (Text: line?.TranslateToString(true) ?? "", buffer.X,
                        Marks: line?.Marks.Select(m => m.Kind).ToArray() ?? [], t.ShellIntegrationState);
                }, out var read), Is.True);

                reads++;
                Assert.That(read.Text, Does.Match(@"^P\d+$"), $"cursor row at read {reads}");
                Assert.That(read.X, Is.EqualTo(read.Text.Length), $"cursor column on '{read.Text}'");
                Assert.That(read.Marks, Is.EqualTo(expectedMarks), $"marks on '{read.Text}'");
                Assert.That(read.ShellIntegrationState, Is.EqualTo(ShellIntegrationMark.CommandStart),
                    $"shell state on '{read.Text}'");
                return int.Parse(read.Text[1..]);
            }

            // Chunks before holdAt are written and the rest are waiting.
            Assert.That(held.Wait(HangGuard), Is.True, "the reader never reached the held chunk");
            Assert.That(ReadPrompt(), Is.EqualTo(holdAt - 1), "the read part way through");
            release.Set();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = holdAt - 1;
            while (last < prompts - 1)
            {
                Assert.That(clock.Elapsed, Is.LessThan(HangGuard), $"output stopped at prompt {last}");
                var prompt = ReadPrompt();
                Dispatcher.UIThread.RunJobs();
                Assert.That(prompt, Is.GreaterThanOrEqualTo(last));
                last = prompt;
            }
            Assert.That(writer.Wait(HangGuard), Is.True);
        }
        finally
        {
            // Never leave the reader held, whatever failed above.
            view.BeforeChunkConsumed = null;
            release.Set();
            pty.Done();
            host.Close();
        }
    }

    [AvaloniaTest]
    public void Reads_nest()
    {
        using var view = new TerminalView { Process = "" };
        var host = TerminalHost.Show(view);
        try
        {
            view.Terminal.Write("abc");
            Assert.That(view.TryReadTerminal(outer =>
            {
                var innerRead = view.TryReadTerminal(inner => inner.Buffer.X, out var innerX);
                var snapshot = view.CaptureSnapshot(TerminalSnapshotScope.Metadata);
                return (innerRead, innerX, outer.Buffer.X, snapshot?.Cols);
            }, out var result), Is.True);
            Assert.That(result, Is.EqualTo((true, 3, 3, (int?)view.Terminal.Cols)));
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void An_exception_from_the_read_reaches_the_caller_with_output_free_to_continue()
    {
        using var view = new TerminalView { Process = "" };
        var host = TerminalHost.Show(view);
        var pty = new PushConnection();
        using var wrote = new ManualResetEventSlim();
        try
        {
            view.AttachConnection(pty);
            view.Terminal.BellRang += (_, _) => wrote.Set();
            var thrown = new InvalidOperationException("from the read");

            Assert.That(() => view.TryReadTerminal<int>(_ => throw thrown, out _), Throws.Exception.SameAs(thrown));

            // The lock is reentrant, so only another thread can show it was released.
            pty.Push("\a");
            Assert.That(wrote.Wait(HangGuard), Is.True, "the reader could not write after the read threw");
        }
        finally
        {
            pty.Done();
            host.Close();
        }
    }

    [AvaloniaTest]
    public void Nothing_to_read_before_initialisation_or_after_disposal()
    {
        var called = false;
        Func<XTerm.Terminal, int> read = _ => { called = true; return 1; };
        var view = new TerminalView { Process = "" };
        try
        {
            Assert.That(view.TryReadTerminal(read, out var before), Is.False);
            Assert.That(before, Is.Zero);
            Assert.That(called, Is.False);

            var host = TerminalHost.Show(view);
            Assert.That(view.TryReadTerminal(t => t.Cols, out var cols), Is.True);
            Assert.That(cols, Is.EqualTo(view.Terminal.Cols).And.GreaterThan(0));
            host.Close();
        }
        finally { view.Dispose(); }

        Assert.That(view.TryReadTerminal(read, out var after), Is.False);
        Assert.That(after, Is.Zero);
        Assert.That(called, Is.False);
    }

    [AvaloniaTest]
    public void A_read_off_the_ui_thread_is_refused()
    {
        var called = false;
        Func<XTerm.Terminal, int> read = _ => { called = true; return 1; };
        using var realised = new TerminalControl { Process = "" };
        var host = TerminalHost.Show(realised);
        using var unrealised = new TerminalControl { Process = "" };
        var window = new TerminalWindow { Process = "" };
        try
        {
            var view = realised.View();
            var calls = new (string Name, Func<bool> Call)[]
            {
                ("view", () => view.TryReadTerminal(read, out _)),
                ("realised control", () => realised.TryReadTerminal(read, out _)),
                ("unrealised control", () => unrealised.TryReadTerminal(read, out _)),
                ("unrealised window", () => window.TryReadTerminal(read, out _)),
            };
            foreach (var (name, call) in calls)
                Assert.That(OnAnotherThread(call), Is.InstanceOf<InvalidOperationException>(), name);
            Assert.That(called, Is.False);
        }
        finally
        {
            host.Close();
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Control_and_window_disposed_before_their_template_have_nothing_to_read_once_shown()
    {
        var called = false;
        Func<XTerm.Terminal, int> read = _ => { called = true; return 1; };
        var control = new TerminalControl { Process = "" };
        var window = new TerminalWindow { Process = "" };
        control.Dispose();
        window.Dispose();
        var host = TerminalHost.Show(control);
        try
        {
            window.Realise();
            Assert.That(control.View().Terminal, Is.Not.Null, "showing the control gave it a fresh view");
            Assert.That(control.TryReadTerminal(read, out var fromControl), Is.False);
            Assert.That(fromControl, Is.Zero);
            Assert.That(window.TryReadTerminal(read, out var fromWindow), Is.False);
            Assert.That(fromWindow, Is.Zero);
            Assert.That(called, Is.False);
        }
        finally
        {
            host.Close();
            window.Close();
            control.Dispose();
        }
    }

    // A thread of its own: under the headless test dispatcher, Task.Run can run on the UI thread.
    private static Exception? OnAnotherThread(Func<bool> call)
    {
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try { call(); }
            catch (Exception e) { thrown = e; }
        });
        thread.Start();
        Assert.That(thread.Join(HangGuard), Is.True, "the call did not return");
        return thrown;
    }

    [AvaloniaTest]
    public void Control_and_window_forward_the_read_and_answer_false_before_their_template()
    {
        using var control = new TerminalControl { Process = "" };
        using var window = new TerminalWindow { Process = "" };
        Window? host = null;
        try
        {
            Assert.That(control.TryReadTerminal(_ => 1, out var fromControl), Is.False);
            Assert.That(fromControl, Is.Zero);
            Assert.That(window.TryReadTerminal(_ => 1, out var fromWindow), Is.False);
            Assert.That(fromWindow, Is.Zero);

            host = TerminalHost.Show(control);
            window.Realise();
            control.Terminal.Write("control");
            window.Terminal.Write("window!!");

            Assert.That(control.TryReadTerminal(t => (ReferenceEquals(t, control.View().Terminal), t.Buffer.X),
                out var controlRead), Is.True);
            Assert.That(controlRead, Is.EqualTo((true, 7)));
            Assert.That(window.TryReadTerminal(t => (ReferenceEquals(t, window.Terminal), t.Buffer.X),
                out var windowRead), Is.True);
            Assert.That(windowRead, Is.EqualTo((true, 8)));
        }
        finally
        {
            host?.Close();
            window.Close();
        }
    }
}
