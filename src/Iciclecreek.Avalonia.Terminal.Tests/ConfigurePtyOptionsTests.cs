using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using Porta.Pty;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class ConfigurePtyOptionsTests
{
    [AvaloniaTest]
    public async Task A_directory_observer_can_retire_an_early_launch_through_Loaded()
    {
        var child = new PushConnection();
        var calls = 0;
        var view = new TerminalView
        {
            Process = "fake", LaunchBeforeLoaded = true,
            ConfigurePtyOptions = options => options.Cwd = "configured",
            PtySpawnOverride = (_, _) =>
            {
                calls++;
                return Task.FromResult<IPtyConnection>(child);
            }
        };
        view.SetNextLaunchInput([255]);
        var detached = false;
        view.PropertyChanged += (_, e) =>
        {
            if (e.Property != TerminalView.CurrentDirectoryProperty || view.CurrentDirectory != "configured")
                return;
            detached = true;
            view.DetachConnection();
        };
        var window = TerminalHost.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(detached, Is.True);
            Assert.That(view.IsLoaded, Is.True);
            Assert.That(calls, Is.Zero);
            await view.LaunchProcess();
            Assert.That(calls, Is.EqualTo(1));
            await view.SendInputAsync("x");
            Assert.That(((MemoryStream)child.WriterStream).ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); child.Done(); }
    }

    [AvaloniaTest]
    public async Task A_directory_observer_can_supersede_the_configured_launch()
    {
        using var view = new TerminalView { Process = "", ConfigurePtyOptions = o => o.Cwd = "configured" };
        var window = TerminalHost.Show(view);
        var external = new PushConnection();
        var attempted = false;
        try
        {
            view.SpawnOverride = (_, _) =>
            {
                attempted = true;
                return Task.FromException<IPtyConnection>(new IOException());
            };
            view.PropertyChanged += (_, e) =>
            {
                if (e.Property == TerminalView.CurrentDirectoryProperty && view.CurrentDirectory == "configured")
                    view.AttachConnection(external);
            };
            view.SetNextLaunchInput([255]);
            await view.LaunchProcess();
            Assert.That(attempted, Is.False);
            await view.SendInputAsync("x");
            Assert.That(((MemoryStream)external.WriterStream).ToArray(), Is.EqualTo("x"u8.ToArray()));
        }
        finally { window.Close(); external.Done(); }
    }

    [AvaloniaTest]
    public async Task All_hosts_publish_the_directory_passed_to_a_silent_child()
    {
        var window = new TerminalWindow { Process = "", ConfigurePtyOptions = o => o.Cwd = "configured" };
        var child = new PushConnection();
        try
        {
            window.Realise();
            var control = window.Control();
            var view = control.View();
            string? cwd = null;
            view.SpawnOverride = (options, _) =>
            {
                cwd = options.Cwd;
                return Task.FromResult<IPtyConnection>(child);
            };
            await window.LaunchProcess("original", "fake");
            Assert.That(cwd, Is.EqualTo("configured"));
            Assert.That(view.CurrentDirectory, Is.EqualTo(cwd));
            Assert.That(control.CurrentDirectory, Is.EqualTo(cwd));
            Assert.That(window.CurrentDirectory, Is.EqualTo(cwd));
            Assert.That(window.StartingDirectory, Is.EqualTo("original"));
        }
        finally { window.Close(); child.Done(); }
    }

    [AvaloniaTest]
    public async Task Default_is_null_and_the_window_forwards_changes_before_and_after_templating()
    {
        var window = new TerminalWindow { Process = "" };
        var child = new PushConnection();
        try
        {
            Assert.That(window.ConfigurePtyOptions, Is.Null);
            Assert.That(window.Control().ConfigurePtyOptions, Is.Null);
            using var plain = new TerminalView { Process = "" };
            Assert.That(plain.ConfigurePtyOptions, Is.Null);

            window.ConfigurePtyOptions = options => options.App = "first";
            window.Realise();
            var view = window.Control().View();
            Assert.That(view.ConfigurePtyOptions, Is.SameAs(window.ConfigurePtyOptions));
            var apps = new List<string>();
            view.SpawnOverride = (options, _) =>
            {
                apps.Add(options.App);
                return Task.FromResult<IPtyConnection>(child);
            };
            window.ConfigurePtyOptions = options => options.App = "second";
            await window.LaunchProcess(null, "original");
            window.ConfigurePtyOptions = null;
            await window.LaunchProcess();
            Assert.That(apps, Is.EqualTo(new[] { "second", "original" }));
        }
        finally { child.Done(); window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Automatic_launch_passes_the_final_options_once_before_spawn(bool early)
    {
        var configured = new List<PtyOptions>();
        var child = new PushConnection();
        var spawned = new TaskCompletionSource<PtyOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onUiThread = false;
        var view = new TerminalView
        {
            Process = "original",
            ProcessArgs = new[] { "--example" },
            StartingDirectory = Path.GetTempPath(),
            LaunchBeforeLoaded = early,
            InheritEnvironment = false,
            EnvironmentVariables = new Dictionary<string, string> { ["HOST"] = "initial" },
            VerbatimCommandLine = true,
            UseAsyncIo = true,
            ConfigurePtyOptions = options =>
            {
                onUiThread = Dispatcher.UIThread.CheckAccess();
                configured.Add(options);
                options.App = "replacement";
                options.CommandLine[0] += "-changed";
                options.Environment["HOST"] += "-changed";
            },
            PtySpawnOverride = (options, _) =>
            {
                spawned.TrySetResult(options);
                return Task.FromResult<IPtyConnection>(child);
            }
        };
        var window = TerminalHost.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var actual = await spawned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(onUiThread, Is.True);
            Assert.That(configured, Has.Count.EqualTo(1));
            Assert.That(actual, Is.SameAs(configured.Single()));
            Assert.That(actual.App, Is.EqualTo("replacement"));
            Assert.That(actual.Name, Is.EqualTo("original"));
            Assert.That(actual.Cwd, Is.EqualTo(Path.GetTempPath()));
            Assert.That(actual.CommandLine, Is.EqualTo(new[] { "--example-changed" }));
            Assert.That(actual.Cols, Is.Positive);
            Assert.That(actual.Rows, Is.Positive);
            Assert.That(actual.VerbatimCommandLine && actual.UseAsyncIo, Is.True);
            Assert.That(actual.InheritEnvironment, Is.False);
            Assert.That(actual.Environment["TERM"], Is.EqualTo(TerminalView.DefaultTermType));
            Assert.That(actual.Environment["COLORTERM"], Is.EqualTo(TerminalView.DefaultColorTerm));
            Assert.That(actual.Environment["HOST"], Is.EqualTo("initial-changed"));
            Assert.That(view.EnvironmentVariables!["HOST"], Is.EqualTo("initial"));
            Assert.That(view.ProcessArgs.Single(), Is.EqualTo("--example"));
        }
        finally { window.Close(); child.Done(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_failed_early_launch_reports_no_sensitive_details_or_automatic_retry(bool failInProvider)
    {
        const string secret = "private-option-marker";
        var child = new PushConnection();
        var calls = 0;
        var attempts = 0;
        using var view = new TerminalView { Process = "fake", LaunchBeforeLoaded = true };
        view.SetNextLaunchInput([255]);
        view.ConfigurePtyOptions = options =>
        {
            calls++;
            options.Environment["HOST"] = secret;
            view.ConfigurePtyOptions = null;
            if (!failInProvider)
                throw new InvalidOperationException(secret);
        };
        view.SpawnOverride = (options, _) =>
        {
            attempts++;
            if (options.Environment.TryGetValue("HOST", out var value))
                throw new IOException(value);
            return Task.FromResult<IPtyConnection>(child);
        };

        using var writer = new StringWriter();
        using var capture = new TextWriterTraceListener(writer);
        Trace.Listeners.Add(capture);
        try
        {
            var window = TerminalHost.Show(view);
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(attempts, Is.EqualTo(failInProvider ? 1 : 0));
                Assert.That(view.IsLive, Is.False);
                var buffer = view.Terminal.Buffer;
                var text = string.Concat(Enumerable.Range(0, buffer.Length)
                    .Select(i => buffer.GetLine(i)?.TranslateToString(true)));
                Assert.That(text, Does.Contain("Error launching process").And.Not.Contain(secret));
                Assert.That(writer.ToString(), Does.Not.Contain(secret));

                await view.LaunchProcess();
                await view.SendInputAsync("x");
                Assert.That(((MemoryStream)child.WriterStream).ToArray(), Is.EqualTo("x"u8.ToArray()));
            }
            finally { window.Close(); }
        }
        finally { Trace.Listeners.Remove(capture); child.Done(); }
    }

    [AvaloniaTest]
    [TestCase("attach")]
    [TestCase("detach")]
    [TestCase("dispose")]
    [TestCase("recursive")]
    public async Task Host_code_can_retire_the_attempt_before_the_provider_runs(string action)
    {
        using var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        var external = new PushConnection();
        var child = new PushConnection();
        try
        {
            var calls = 0;
            var spawns = 0;
            view.SpawnOverride = (_, _) =>
            {
                spawns++;
                return Task.FromResult<IPtyConnection>(child);
            };
            view.ConfigurePtyOptions = options =>
            {
                calls++;
                if (calls > 1) return;
                switch (action)
                {
                    case "attach": view.AttachConnection(external); break;
                    case "detach": view.DetachConnection(); break;
                    case "dispose": view.Dispose(); break;
                    case "recursive": _ = view.LaunchProcess(); break;
                }
            };
            view.AttachConnection(external);
            Assert.That(calls, Is.Zero);
            view.DetachConnection();
            view.SetNextLaunchInput([255]);
            await view.LaunchProcess();
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(spawns, Is.Zero);
            if (action == "dispose") return;
            if (action == "attach")
            {
                await view.SendInputAsync("a");
                Assert.That(((MemoryStream)external.WriterStream).ToArray(), Is.EqualTo("a"u8.ToArray()));
            }
            view.ConfigurePtyOptions = null;
            await view.LaunchProcess();
            await view.SendInputAsync("b");
            Assert.That(spawns, Is.EqualTo(1));
            Assert.That(((MemoryStream)child.WriterStream).ToArray(), Is.EqualTo("b"u8.ToArray()));
        }
        finally { window.Close(); child.Done(); external.Done(); }
    }
}
