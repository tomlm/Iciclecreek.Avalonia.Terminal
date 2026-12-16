using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using Porta.Pty;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// <see cref="TerminalView.InheritEnvironment"/>: whether <see cref="TerminalView.EnvironmentVariables"/> is
/// merged into the host's environment (the default) or handed over as the child's whole environment.
///
/// <para>It exists for one observable difference. In a merge an empty value removes the variable, so a host
/// passing on a variable the user exported as empty (<c>FOO=</c>) had it arrive unset. Without inheriting, the
/// PTY layer takes the dictionary as given and an empty value is set, empty.</para>
///
/// <para>Two layers of test. The first reads the options at the spawn seam. The second spawns a real child --
/// <c>sh</c>, or <c>cmd.exe</c> through ConPTY on Windows -- and has it list the probe variables it has, which
/// tells "set but empty" apart from "not set": the distinction under test, and one a check for an empty
/// string would miss. Only probe variables are printed, so a failure never shows a value from the machine
/// running it.</para>
/// </summary>
[TestFixture]
public class InheritEnvironmentTests
{
    private const string EmptyProbe = "ICICLE_EMPTY_PROBE";
    private const string ParentOnlyProbe = "ICICLE_PARENT_ONLY_PROBE";
    private const string EndMarker = "probe-end";

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>Hosts <paramref name="content"/> in a window that disposes it on closing, as TerminalWindow does.</summary>
    private static Window Show(Control content)
    {
        var window = new Window { Width = 800, Height = 600, Content = content };
        window.Closed += (_, _) => (content as IDisposable)?.Dispose();
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static async Task WaitUntil(Func<bool> condition, string because, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"timed out after {timeoutMs}ms waiting until {because}");
            await Task.Delay(10);
        }
    }

    /// <summary>Everything the emulator has, as text.</summary>
    private static string BufferText(TerminalView view)
    {
        var sb = new System.Text.StringBuilder();
        for (int y = 0; y < view.Terminal.Buffer.Length; y++)
        {
            var line = view.Terminal.Buffer.GetLine(y);
            if (line == null) continue;
            for (int x = 0; x < line.Length; x++)
                sb.Append(string.IsNullOrEmpty(line[x].Content) ? " " : line[x].Content);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Launches <paramref name="view"/> through the seam that replaces the whole spawn step and returns the
    /// options it was given. An early launch runs that step synchronously inside the first layout pass, so
    /// there is nothing to wait for.
    /// </summary>
    private static PtyOptions OptionsAtSpawn(TerminalView view)
    {
        PtyOptions? captured = null;
        var reader = new PushStream();
        view.LaunchBeforeLoaded = true;
        view.SpawnOverride = (options, _) =>
        {
            captured = options;
            return Task.FromResult<IPtyConnection>(new RecordingConnection(reader));
        };

        var window = Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(captured, Is.Not.Null, "sanity: the view launched");
            return captured!;
        }
        finally
        {
            reader.Done();
            window.Close();
        }
    }

    // ---- the surface ------------------------------------------------------------------------------

    /// <summary>On everywhere by default, so a launch is exactly what it was before the property existed.</summary>
    [AvaloniaTest]
    public void Inheriting_is_on_by_default_on_every_surface()
    {
        Assert.Multiple(() =>
        {
            Assert.That(new TerminalView().InheritEnvironment, Is.True, "view");
            Assert.That(new TerminalControl().InheritEnvironment, Is.True, "control");
            Assert.That(new TerminalWindow { Process = "" }.InheritEnvironment, Is.True, "window");
        });
    }

    /// <summary>Turned off on a window, it reaches the view that builds the launch options, through both hops.</summary>
    [AvaloniaTest]
    public void InheritEnvironment_set_on_a_window_reaches_the_view()
    {
        var window = new TerminalWindow { Process = "", InheritEnvironment = false }.Realise();

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(window.Control().InheritEnvironment, Is.False, "first hop");
                Assert.That(window.Control().View().InheritEnvironment, Is.False, "second hop");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // ---- the options handed to the PTY layer ------------------------------------------------------

    [AvaloniaTest]
    public void By_default_the_spawn_inherits_and_the_dictionary_is_built_as_before()
    {
        var view = new TerminalView
        {
            Process = "sh",
            EnvironmentVariables = new Dictionary<string, string> { [EmptyProbe] = "", ["GIVEN"] = "1" },
        };

        var options = OptionsAtSpawn(view);

        Assert.Multiple(() =>
        {
            Assert.That(options.InheritEnvironment, Is.True, "the PTY layer is asked to merge, as before");
            Assert.That(options.Environment, Is.EquivalentTo(new Dictionary<string, string>
            {
                [EmptyProbe] = "",
                ["GIVEN"] = "1",
                ["TERM"] = TerminalView.DefaultTermType,
                ["COLORTERM"] = TerminalView.DefaultColorTerm,
            }), "the caller's variables plus the two defaults, nothing else");
        });
    }

    [AvaloniaTest]
    public void Opted_out_the_spawn_does_not_inherit_and_keeps_an_empty_value()
    {
        var view = new TerminalView
        {
            Process = "sh",
            InheritEnvironment = false,
            EnvironmentVariables = new Dictionary<string, string> { [EmptyProbe] = "", ["PATH"] = "/usr/bin:/bin" },
        };

        var options = OptionsAtSpawn(view);

        Assert.Multiple(() =>
        {
            Assert.That(options.InheritEnvironment, Is.False, "the PTY layer is told not to inherit");
            Assert.That(options.Environment, Is.EquivalentTo(new Dictionary<string, string>
            {
                [EmptyProbe] = "",
                ["PATH"] = "/usr/bin:/bin",
                ["TERM"] = TerminalView.DefaultTermType,
                ["COLORTERM"] = TerminalView.DefaultColorTerm,
            }), "exactly what was given, empty value included, plus the terminal's own TERM and COLORTERM");
        });
    }

    /// <summary>
    /// Windows names variables without regard to case, and the PTY layer copies a non-inherited environment
    /// into a case-insensitive dictionary -- so a <c>TERM</c> default added beside a caller's <c>Term</c>
    /// would make that copy throw. On Unix the two are different variables, and the default is added.
    /// </summary>
    [AvaloniaTest]
    public void Opted_out_a_TERM_spelled_in_another_case_counts_as_TERM_only_on_Windows()
    {
        var view = new TerminalView
        {
            Process = "sh",
            InheritEnvironment = false,
            EnvironmentVariables = new Dictionary<string, string> { ["Term"] = "dumb", ["ColorTerm"] = "" },
        };

        var keys = OptionsAtSpawn(view).Environment.Keys;

        if (IsWindows)
            Assert.That(keys, Is.EquivalentTo(new[] { "Term", "ColorTerm" }), "the caller's spelling is the variable");
        else
            Assert.That(keys, Is.EquivalentTo(new[] { "Term", "ColorTerm", "TERM", "COLORTERM" }),
                "case matters on Unix, so these are not TERM and COLORTERM");
    }

    /// <summary>
    /// Inheriting, the check stays the exact match it always was, on every platform: a caller's <c>Term</c> on
    /// Windows still gets the default <c>TERM</c> added beside it, as before this option existed.
    /// </summary>
    [AvaloniaTest]
    public void By_default_a_TERM_spelled_in_another_case_is_left_as_it_always_was()
    {
        var view = new TerminalView
        {
            Process = "sh",
            EnvironmentVariables = new Dictionary<string, string> { ["Term"] = "dumb", ["ColorTerm"] = "" },
        };

        var keys = OptionsAtSpawn(view).Environment.Keys;

        Assert.That(keys, Is.EquivalentTo(new[] { "Term", "ColorTerm", "TERM", "COLORTERM" }),
            "the default launch matches names exactly, Windows included");
    }

    /// <summary>
    /// Two spellings of one Windows variable, such as <c>Path</c> and <c>PATH</c>, would make the PTY layer's
    /// case-insensitive copy throw when not inheriting; they become one variable, the value enumerated last
    /// winning as in the inheriting merge. On Unix they are two variables and both are passed.
    /// </summary>
    [AvaloniaTest]
    public void Opted_out_case_variants_of_one_name_become_one_variable_only_on_Windows()
    {
        var view = new TerminalView
        {
            Process = "sh",
            InheritEnvironment = false,
            EnvironmentVariables = new Dictionary<string, string> { ["Path"] = "first", ["PATH"] = "last" },
        };

        var environment = OptionsAtSpawn(view).Environment;
        var paths = environment.Where(kv => string.Equals(kv.Key, "PATH", StringComparison.OrdinalIgnoreCase))
                               .Select(kv => kv.Value);

        if (IsWindows)
            Assert.That(paths, Is.EqualTo(new[] { "last" }), "one variable, with the value enumerated last");
        else
            Assert.That(paths, Is.EquivalentTo(new[] { "first", "last" }), "case matters on Unix: two variables");
    }

    // ---- what a real child sees -------------------------------------------------------------------

    /// <summary>
    /// Runs a child that prints <c>NAME=value</c> for each probe it has, set and empty included, and nothing for
    /// one it has not; returns what it printed. Both probes are set in this process first -- the empty probe to
    /// <see cref="SeededValue"/> -- so the child could inherit either, and an override that was ignored shows.
    /// </summary>
    /// <remarks>
    /// <para>On Windows <c>set ICICLE_</c> lists every variable with that prefix, and <c>/d</c> keeps a
    /// machine's AutoRun commands out of it. On Unix <c>${NAME+x}</c> is non-empty exactly when the variable is
    /// set, empty or not. Everything used is a shell builtin, so no <c>PATH</c> lookup is involved.</para>
    /// <para>The probes are set through <see cref="Environment.SetEnvironmentVariable(string, string)"/>, which on
    /// Unix changes only .NET's copy of the environment -- the copy the PTY layer merges from. A variable in the
    /// native environment the process STARTED with is the other case on macOS and Linux;
    /// <see cref="By_default_an_empty_value_removes_a_variable_the_host_inherited_at_start_up"/> covers it.</para>
    /// </remarks>
    private static async Task<Dictionary<string, string>> ProbeChild(bool inherit,
                                                                     Dictionary<string, string> environment)
    {
        var view = new TerminalView { InheritEnvironment = inherit, EnvironmentVariables = environment };
        if (IsWindows)
        {
            view.Process = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            view.ProcessArgs = new List<string> { "/d", "/c", $"set ICICLE_ & echo {EndMarker}" };
            view.VerbatimCommandLine = true;    // cmd parses its own command line; hand it over as written
        }
        else
        {
            var script = string.Join("; ", new[] { EmptyProbe, ParentOnlyProbe }
                .Select(name => $"if [ -n \"${{{name}+x}}\" ]; then printf '{name}=%s\\n' \"${name}\"; fi")
                .Append($"echo {EndMarker}"));
            view.Process = "/bin/sh";
            view.ProcessArgs = new List<string> { "-c", script };
        }

        var savedEmpty = Environment.GetEnvironmentVariable(EmptyProbe);
        var savedParentOnly = Environment.GetEnvironmentVariable(ParentOnlyProbe);
        Window? window = null;
        try
        {
            Environment.SetEnvironmentVariable(EmptyProbe, SeededValue);
            Environment.SetEnvironmentVariable(ParentOnlyProbe, "1");
            window = Show(view);
            await view.LaunchProcess();
            await WaitUntil(() => BufferText(view).Contains(EndMarker), "the child printed its probes");

            return Regex.Matches(BufferText(view), @"^(ICICLE_\w+)=(.*)$", RegexOptions.Multiline)
                .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.TrimEnd());
        }
        finally
        {
            window?.Close();
            Environment.SetEnvironmentVariable(EmptyProbe, savedEmpty);
            Environment.SetEnvironmentVariable(ParentOnlyProbe, savedParentOnly);
        }
    }

    private const string SeededValue = "seeded";

    /// <summary>
    /// What the child needs to run without inheriting anything, and a throwaway HOME so nothing a shell might
    /// read comes from the machine running the tests.
    /// </summary>
    private static Dictionary<string, string> CleanEnvironment(string home) => IsWindows
        ? new Dictionary<string, string>
        {
            ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
            ["PATH"] = Environment.SystemDirectory,
            ["USERPROFILE"] = home,
        }
        : new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = home };

    private static string ScratchHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "icicle-inherit-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        return home;
    }

    [AvaloniaTest]
    public async Task Opted_out_the_child_sees_an_empty_variable_set_and_nothing_inherited()
    {
        var home = ScratchHome();
        try
        {
            var environment = CleanEnvironment(home);
            environment[EmptyProbe] = "";

            var seen = await ProbeChild(inherit: false, environment);

            Assert.Multiple(() =>
            {
                Assert.That(seen, Does.ContainKey(EmptyProbe), "an empty value must set the variable, not remove it");
                Assert.That(seen.GetValueOrDefault(EmptyProbe), Is.Empty,
                    $"and set it empty -- '{SeededValue}' would be the host's value, inherited");
                Assert.That(seen, Does.Not.ContainKey(ParentOnlyProbe), "the host's own environment was not inherited");
            });
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    /// <summary>
    /// The host has the probe set, so a merge that ignored the empty override would show <see cref="SeededValue"/>,
    /// and one that handed it over verbatim would show it set but empty.
    /// </summary>
    [AvaloniaTest]
    public async Task By_default_the_child_inherits_and_an_empty_value_removes_the_variable()
    {
        var home = ScratchHome();
        try
        {
            var seen = await ProbeChild(inherit: true, new Dictionary<string, string>
            {
                [EmptyProbe] = "",
                [IsWindows ? "USERPROFILE" : "HOME"] = home,
            });

            Assert.Multiple(() =>
            {
                Assert.That(seen, Does.Not.ContainKey(EmptyProbe),
                    $"in a merge an empty value removes the variable the host had, as before; the child saw " +
                    (seen.TryGetValue(EmptyProbe, out var value) ? $"'{value}'" : "nothing"));
                Assert.That(seen.GetValueOrDefault(ParentOnlyProbe), Is.EqualTo("1"), "the host's environment is still inherited");
            });
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    /// <summary>
    /// A default launch with <c>HOME</c> set empty: the child has no <c>HOME</c>, though this process inherited
    /// one at start-up.
    /// </summary>
    /// <remarks>
    /// <para>The behaviour Porta.Pty 2.2.5 brought to macOS and Linux (tomlm/Porta.Pty#44). Before it, the native
    /// spawn started again from the process's own start-up environment, so a variable that was there kept its
    /// value whatever the merge said. A probe set through .NET, as the tests above use, was never there and
    /// cannot show the difference; <c>HOME</c> was.</para>
    /// <para>The child reports only whether <c>HOME</c> is set, never its value, and with it unset nothing the
    /// shell might read from a home directory exists. Windows always removed such a variable, and the seeded
    /// probe above covers it there.</para>
    /// </remarks>
    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "Porta.Pty #44 changed this on macOS and Linux; uses sh")]
    public async Task By_default_an_empty_value_removes_a_variable_the_host_inherited_at_start_up()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOME")))
            Assert.Inconclusive("the test host started without HOME, so there is nothing inherited to remove");

        var view = new TerminalView
        {
            Process = "/bin/sh",
            ProcessArgs = new List<string>
            {
                "-c", $"if [ -n \"${{HOME+x}}\" ]; then echo HOME-is-set; else echo HOME-is-unset; fi; echo {EndMarker}",
            },
            EnvironmentVariables = new Dictionary<string, string> { ["HOME"] = "" },
        };
        var window = Show(view);
        try
        {
            await view.LaunchProcess();
            await WaitUntil(() => BufferText(view).Contains(EndMarker), "the child reported on HOME");

            Assert.That(Regex.Match(BufferText(view), @"HOME-is-(set|unset)").Value, Is.EqualTo("HOME-is-unset"),
                "an empty value in a default launch removes even a variable the host inherited at start-up");
        }
        finally { window.Close(); }
    }
}
