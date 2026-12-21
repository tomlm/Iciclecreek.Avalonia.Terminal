using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using NUnit.Framework;
using Porta.Pty;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class LaunchInputTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [AvaloniaTest]
    public async Task Removing_a_control_before_its_first_template_discards_pending_bytes()
    {
        using var child = new Child();
        using var control = new TerminalControl { Process = "" };
        var panel = new StackPanel();
        var window = TerminalHost.Show(panel);
        try
        {
            panel.Children.Add(control);
            control.SetNextLaunchInput([255]);
            Assert.That(control.IsLoaded, Is.False);
            panel.Children.Remove(control);
            control.Template = Template(new TerminalView { Process = "", SpawnOverride = child.Spawn });
            panel.Children.Add(control);
            window.UpdateLayout();
            await control.LaunchProcess(null, "new-child").WaitAsync(Timeout);
            await control.SendInputAsync("x").WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_silent_child_gets_a_snapshot_before_keys_with_no_input_event()
    {
        using var child = new Child();
        using var view = new TerminalView { Process = "", SpawnOverride = child.Spawn };
        var window = TerminalHost.Show(view);
        try
        {
            var sent = "";
            view.InputSent += (_, text) => sent += text;
            byte[] bytes = [0, 255, 128, 13, 27];
            view.SetNextLaunchInput([1]);
            view.SetNextLaunchInput(bytes);
            Array.Clear(bytes);
            await view.LaunchProcess().WaitAsync(Timeout);
            view.Focus();
            Type(view, "k");
            await view.SendInputAsync("!").WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.EqualTo(new byte[] { 0, 255, 128, 13, 27, 107, 33 }));
            Assert.That(sent, Is.EqualTo("k!"));

            view.BeginReparent();
            window.Content = null;
            window.Content = view;
            window.UpdateLayout();
            view.EndReparent();
            using var next = new Child();
            view.SpawnOverride = next.Spawn;
            await view.LaunchProcess().WaitAsync(Timeout);
            await view.SendInputAsync("x").WaitAsync(Timeout);
            Assert.That(next.Writer.ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Window_hands_off_before_automatic_launch_once_even_across_templates(bool early)
    {
        using var first = new Child();
        using var second = new Child();
        var window = new TerminalWindow { Process = "" };
        try
        {
            window.SetNextLaunchInput([255, 0]);
            var control = window.Control();
            var view = new TerminalView { Process = "fake", LaunchBeforeLoaded = early };
            bool? loaded = null;
            view.SpawnOverride = (options, token) =>
            {
                loaded = view.IsLoaded;
                return first.Spawn(options, token);
            };
            control.Template = Template(view);
            window.Realise();
            Dispatcher.UIThread.RunJobs();
            await first.Writer.Started.Task.WaitAsync(Timeout);
            await control.SendInputAsync("a").WaitAsync(Timeout);
            Assert.That(loaded, Is.EqualTo(!early));
            Assert.That(first.Writer.ToArray(), Is.EqualTo(new byte[] { 255, 0, 97 }));

            control.Template = Template(new TerminalView { Process = "", SpawnOverride = second.Spawn });
            control.ApplyTemplate();
            window.UpdateLayout();
            await control.LaunchProcess().WaitAsync(Timeout);
            await control.SendInputAsync("b").WaitAsync(Timeout);
            Assert.That(second.Writer.ToArray(), Is.EqualTo("b"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_delayed_explicit_launch_takes_only_the_bytes_pending_at_spawn()
    {
        using var control = new TerminalControl { Process = "" };
        using var first = new Child();
        using var second = new Child();
        var pending = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.SetNextLaunchInput([1]);
        var window = TerminalHost.Show(control);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var view = control.View();
            view.SpawnOverride = (_, _) => pending.Task;
            var launching = control.LaunchProcess(null, "fake");
            control.SetNextLaunchInput([2]);
            pending.SetResult(first);
            await launching.WaitAsync(Timeout);
            await control.SendInputAsync("a").WaitAsync(Timeout);
            view.SpawnOverride = second.Spawn;
            await control.LaunchProcess().WaitAsync(Timeout);
            await control.SendInputAsync("b").WaitAsync(Timeout);

            Assert.That(first.Writer.ToArray(), Is.EqualTo(new byte[] { 1, 97 }));
            Assert.That(second.Writer.ToArray(), Is.EqualTo(new byte[] { 2, 98 }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task An_attach_before_templating_discards_the_snapshot()
    {
        using var attached = new Child();
        using var next = new Child();
        using var control = new TerminalControl { Process = "" };
        control.SetNextLaunchInput([1]);
        control.Template = Template(new TerminalView { Process = "", SpawnOverride = next.Spawn });
        control.AttachConnection(attached);
        var window = TerminalHost.Show(control);
        try
        {
            await control.SendInputAsync("a").WaitAsync(Timeout);
            await control.LaunchProcess().WaitAsync(Timeout);
            await control.SendInputAsync("b").WaitAsync(Timeout);
            Assert.That(attached.Writer.ToArray(), Is.EqualTo("a"u8.ToArray()));
            Assert.That(next.Writer.ToArray(), Is.EqualTo("b"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("default")]
    [TestCase("clear")]
    [TestCase("dispose")]
    [TestCase("failed")]
    [TestCase("reparent")]
    public async Task No_implicit_input_or_retry(string scenario)
    {
        using var control = new TerminalControl { Process = "" };
        using var child = new Child();
        if (scenario != "default")
            control.SetNextLaunchInput([1]);
        switch (scenario)
        {
            case "clear": control.SetNextLaunchInput([]); break;
            case "dispose": control.Dispose(); break;
            case "reparent": control.BeginReparent(); control.EndReparent(); break;
        }

        var window = TerminalHost.Show(control);
        try
        {
            var view = control.View();
            if (scenario == "failed")
            {
                view.SpawnOverride = (_, _) => Task.FromException<IPtyConnection>(new IOException());
                await view.LaunchProcess().WaitAsync(Timeout);
            }

            view.SpawnOverride = child.Spawn;
            await view.LaunchProcess().WaitAsync(Timeout);
            await view.SendInputAsync("a").WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.EqualTo("a"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_superseded_spawn_cannot_write_to_either_connection()
    {
        using var late = new Child();
        using var attached = new Child();
        using var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            var pending = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.SpawnOverride = (_, _) => pending.Task;
            view.SetNextLaunchInput([255]);
            var launch = view.LaunchProcess();
            view.AttachConnection(attached);
            pending.SetResult(late);
            await launch.WaitAsync(Timeout);
            await view.SendInputAsync("x").WaitAsync(Timeout);
            Assert.That(late.Killed, Is.True);
            Assert.That(late.Writer.ToArray(), Is.Empty);
            Assert.That(attached.Writer.ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_failed_first_write_does_not_retry_or_block_following_input()
    {
        using var child = new Child { Writer = { FailFirst = true } };
        using var view = new TerminalView { Process = "", SpawnOverride = child.Spawn };
        var window = TerminalHost.Show(view);
        try
        {
            var sent = "";
            view.InputSent += (_, text) => sent += text;
            view.SetNextLaunchInput([255]);
            await view.LaunchProcess().WaitAsync(Timeout);
            await view.SendInputAsync("k").WaitAsync(Timeout);
            Assert.That(sent, Is.EqualTo("k"));
            Assert.That(child.Writer.ToArray(), Is.EqualTo("k"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_stuck_writer_blocks_neither_its_reader_nor_the_next_sessions_input()
    {
        using var first = new Child { Writer = { Block = true, IgnoreCancellation = true } };
        using var second = new Child();
        using var view = new TerminalView { Process = "", SpawnOverride = first.Spawn, OutputReceivedOnReadTask = true };
        var window = TerminalHost.Show(view);
        try
        {
            var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.OutputReceived += (_, _) => output.TrySetResult();
            view.SetNextLaunchInput(new byte[256 * 1024]);
            await view.LaunchProcess().WaitAsync(Timeout);
            await first.Writer.Started.Task.WaitAsync(Timeout);
            first.Reader.Push("still reading");
            await output.Task.WaitAsync(Timeout);
            var stale = view.SendInputAsync("old");
            Assert.That(stale.IsCompleted, Is.False);

            view.SpawnOverride = second.Spawn;
            view.SetNextLaunchInput([255, 0]);
            await view.LaunchProcess().WaitAsync(Timeout);
            await first.Writer.Cancelled.Task.WaitAsync(Timeout);
            view.Focus();
            Type(view, "k");
            await view.SendInputAsync("!").WaitAsync(Timeout);
            Assert.That(second.Writer.ToArray(), Is.EqualTo(new byte[] { 255, 0, 107, 33 }));
            Assert.That(first.Writer.Length, Is.Zero);

            first.Writer.Release.TrySetResult();
            await stale.WaitAsync(Timeout);
            Assert.That(first.Writer.Length, Is.EqualTo(256 * 1024));
        }
        finally { first.Writer.Release.TrySetResult(); window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Exit_or_disposal_cancels_a_pending_write_and_drops_queued_keys(bool dispose)
    {
        using var child = new Child { Writer = { Block = true } };
        using var view = new TerminalView { Process = "", SpawnOverride = child.Spawn };
        var window = TerminalHost.Show(view);
        try
        {
            view.SetNextLaunchInput([1]);
            await view.LaunchProcess().WaitAsync(Timeout);
            await child.Writer.Started.Task.WaitAsync(Timeout);
            var queued = view.SendInputAsync("k");
            if (dispose) view.Dispose();
            else child.Reader.Done();
            await child.Writer.Cancelled.Task.WaitAsync(Timeout);
            await queued.WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.Empty);
        }
        finally { child.Writer.Release.TrySetResult(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task Reattaching_the_same_connection_serializes_writes_and_drops_stale_waiters()
    {
        using var external = new Child { Writer = { Block = true } };
        using var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            view.AttachConnection(external);
            var active = view.SendInputAsync("a");
            await external.Writer.Started.Task.WaitAsync(Timeout);
            var stale = view.SendInputAsync("s");
            view.DetachConnection();
            view.AttachConnection(external);
            external.Writer.Block = false;
            var current = view.SendInputAsync("b");
            Assert.That(current.IsCompleted, Is.False);
            external.Writer.Release.TrySetResult();
            await Task.WhenAll(active, stale, current).WaitAsync(Timeout);
            Assert.That(external.Writer.ToArray(), Is.EqualTo("ab"u8.ToArray()));
        }
        finally { external.Writer.Release.TrySetResult(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task Read_only_retires_waiters_even_when_unlocked_before_the_stream_resumes()
    {
        using var child = new Child { Writer = { Block = true } };
        using var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            view.AttachConnection(child);
            var inFlight = view.SendInputAsync("a");
            await child.Writer.Started.Task.WaitAsync(Timeout);
            var queued = view.SendInputAsync("stale");
            view.Terminal.Write("\x1b[6n");
            Assert.That(queued.IsCompleted, Is.False);
            view.IsReadOnly = true;
            await view.SendInputAsync("locked").WaitAsync(Timeout);
            view.IsReadOnly = false;
            var fresh = view.SendInputAsync("b");
            child.Writer.Release.TrySetResult();
            await Task.WhenAll(inFlight, queued, fresh).WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.EqualTo("ab"u8.ToArray()));
        }
        finally { child.Writer.Release.TrySetResult(); window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("before-template")]
    [TestCase("locked")]
    [TestCase("during-spawn")]
    public async Task Read_only_discards_startup_input_across_unlock(string timing)
    {
        using var child = new Child();
        using var control = new TerminalControl { Process = "" };
        if (timing == "before-template")
            control.SetNextLaunchInput([255]);
        control.IsReadOnly = true;
        if (timing == "locked")
            control.SetNextLaunchInput([254]);
        var window = TerminalHost.Show(control);
        try
        {
            Assert.That(control.View().IsReadOnly, Is.True);
            control.IsReadOnly = false;
            var pending = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            control.View().SpawnOverride = (_, _) => pending.Task;
            if (timing == "during-spawn")
                control.SetNextLaunchInput([253]);
            var launching = control.LaunchProcess(null, "fake");
            if (timing == "during-spawn")
            {
                control.IsReadOnly = true;
                control.IsReadOnly = false;
            }
            pending.SetResult(child);
            await launching.WaitAsync(Timeout);
            await control.SendInputAsync("x").WaitAsync(Timeout);
            Assert.That(child.Writer.ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Read_only_applies_to_a_replacement_template_without_bindings()
    {
        using var child = new Child();
        using var control = new TerminalControl { Process = "" };
        var window = TerminalHost.Show(control);
        try
        {
            control.IsReadOnly = true;
            var replacement = new TerminalView { Process = "" };
            control.Template = Template(replacement);
            control.ApplyTemplate();
            window.UpdateLayout();
            control.AttachConnection(child);
            await control.SendInputAsync("locked");
            await replacement.SendInputAsync("locked");
            Assert.That(replacement.IsReadOnly, Is.True);
            replacement.Terminal.Write("\x1b[?2048h");
            var before = replacement.Terminal.Cols;
            window.Width = 640;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.That(replacement.Terminal.Cols, Is.Not.EqualTo(before));
            Assert.That(child.LastResize, Is.EqualTo((replacement.Terminal.Cols, replacement.Terminal.Rows)));
            Assert.That(child.Writer.Length, Is.Zero);
            control.IsReadOnly = false;
            await control.SendInputAsync("x");
            Assert.That(child.Writer.ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); }
    }

    private static FuncControlTemplate Template(TerminalView view) => new((_, scope) =>
    {
        view.Name = "PART_TerminalView";
        view.RegisterInNameScope(scope);
        return view;
    });

    private static void Type(TerminalView view, string text) =>
        view.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });

    private sealed class Child : IPtyConnection
    {
        public Task<IPtyConnection> Spawn(PtyOptions options, CancellationToken token) =>
            Task.FromResult<IPtyConnection>(this);

        public PushStream Reader { get; } = new();
        public ProbeWriter Writer { get; } = new();
        public Stream ReaderStream => Reader;
        public Stream WriterStream => Writer;
        public bool Killed { get; private set; }
        public int Pid => -1;
        public int ExitCode => 0;
        public bool WaitForExit(int milliseconds) => true;
        public (int, int) LastResize { get; private set; }
        public void Resize(int columns, int rows) => LastResize = (columns, rows);
        public void Kill() { Killed = true; Reader.Done(); }
        public void Dispose() => Reader.Done();
        public event EventHandler<PtyExitedEventArgs>? ProcessExited { add { } remove { } }
    }

    private sealed class ProbeWriter : MemoryStream
    {
        public bool FailFirst { get; set; }
        public bool Block { get; set; }
        public bool IgnoreCancellation { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            using var registration = token.Register(() =>
            {
                Cancelled.TrySetResult();
                if (!IgnoreCancellation)
                    Release.TrySetCanceled(token);
            });
            if (Started.TrySetResult() && FailFirst)
                throw new IOException();
            if (Block)
                await Release.Task.ConfigureAwait(false);
            Write(buffer, offset, count);
        }
    }
}
