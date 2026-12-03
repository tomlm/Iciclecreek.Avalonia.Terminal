using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// Where the default theme sits, and what runs before the emulator is ready.
/// </summary>
[TestFixture]
public class StylesAndLifecycleTests
{
    // ------------------------------------------------------ the default theme

    private static (TerminalControl control, Window window) Shown(Action<Window>? host = null)
    {
        var control = new TerminalControl { Process = "" };
        var window = new Window { Width = 800, Height = 600 };
        host?.Invoke(window);
        window.Content = control;
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (control, window);
    }

    private static TerminalView? ViewOf(TerminalControl control)
        => control.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault();

    [AvaloniaTest]
    public void Using_a_control_leaves_the_applications_styles_alone()
    {
        // #219. The control used to insert its theme into Application.Current.Styles the first time the
        // type was touched, so a host managing its own styles found them changed under it.
        var styles = Application.Current!.Styles;
        var before = styles.ToList();

        var (_, window) = Shown();
        try
        {
            Assert.That(styles, Is.EqualTo(before));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void With_no_theme_from_the_host_the_control_uses_its_own()
    {
        var (control, window) = Shown();
        try
        {
            Assert.That(control.Theme, Is.SameAs(TerminalControl.DefaultTheme));
            Assert.That(ViewOf(control), Is.Not.Null, "the theme's template was applied");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_style_from_the_host_still_beats_the_default_theme()
    {
        // A default has to be beatable or it is not a default.
        var (control, window) = Shown(w => w.Styles.Add(new Style(x => x.OfType<TerminalControl>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Red) },
        }));
        try
        {
            Assert.That(control.Theme, Is.SameAs(TerminalControl.DefaultTheme), "sanity");
            Assert.That(control.Background, Is.SameAs(Brushes.Red));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_host_that_includes_the_theme_gets_it_through_its_own_resources()
    {
        // The address a host's XAML compiles against still resolves, and what it provides is found by
        // Avalonia's ordinary lookup: the control does not need to set a theme of its own.
        var uri = new Uri("avares://Iciclecreek.Avalonia.Terminal/Themes/Generic.axaml");
        var (control, window) = Shown(w => w.Styles.Add(
            new global::Avalonia.Markup.Xaml.Styling.StyleInclude(uri) { Source = uri }));
        try
        {
            Assert.That(control.Theme, Is.Null, "left to the implicit lookup");
            Assert.That(ViewOf(control), Is.Not.Null, "the included theme's template was applied");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_theme_of_the_hosts_own_is_used_instead()
    {
        var hosts = new ControlTheme(typeof(TerminalControl))
        {
            BasedOn = TerminalControl.DefaultTheme,
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Blue) },
        };

        var (control, window) = Shown(w => w.Resources[typeof(TerminalControl)] = hosts);
        try
        {
            Assert.That(control.Theme, Is.Null, "the control must not override the host's theme");
            Assert.That(control.Background, Is.SameAs(Brushes.Blue));
            Assert.That(ViewOf(control), Is.Not.Null, "based on the default, so it still has the template");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_theme_set_on_the_control_is_kept()
    {
        var explicitTheme = new ControlTheme(typeof(TerminalControl))
        {
            BasedOn = TerminalControl.DefaultTheme,
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Green) },
        };

        var control = new TerminalControl { Process = "", Theme = explicitTheme };
        var window = new Window { Width = 800, Height = 600, Content = control };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.That(control.Theme, Is.SameAs(explicitTheme));
            Assert.That(control.Background, Is.SameAs(Brushes.Green));
        }
        finally { window.Close(); }
    }

    // ------------------------------------------------------------- the reader

    [AvaloniaTest]
    public void A_reader_started_just_before_a_teardown_still_gets_its_token()
    {
        // The token used to be read INSIDE the reader lambda, so it was a field access happening on
        // the new thread whenever it got scheduled -- and CleanupProcess nulls _processCts. A
        // relaunch or a close landing in that gap killed the reader with an unobserved
        // NullReferenceException before it had read a byte, and nothing reported it: the task is
        // discarded, so the exception went nowhere and the terminal simply never showed output.
        var view = new TerminalView { Process = "" };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        window.UpdateLayout();

        try
        {
            var pty = new RecordingConnection();
            view.AttachConnection(pty);

            // Straight into a teardown, which is the race: the reader thread may not have been
            // scheduled yet.
            view.DetachConnection();
            Thread.Sleep(150);

            // Still usable afterwards, which it would not be if the reader had died mid-start.
            var second = new RecordingConnection();
            Assert.DoesNotThrow(() => view.AttachConnection(second));

            view.SendInputAsync("still alive").GetAwaiter().GetResult();
            Thread.Sleep(150);

            Assert.That(second.Written, Does.Contain("still alive"));
        }
        finally { window.Close(); }
    }

    // ---------------------------------------------------------- the resize lock

    [AvaloniaTest]
    public void A_resize_while_output_is_arriving_does_not_corrupt_the_buffer()
    {
        // A resize reflows the whole buffer, and the pty reader can be inside Terminal.Write at the
        // same moment -- one thread rewriting the lines another is appending to. Layout runs on the
        // UI thread and output arrives on the reader thread, so the two meet whenever a window is
        // resized while anything is printing.
        //
        // A race rather than a state, so this cannot prove the lock is there. What it does is drive
        // both sides hard enough that an unlocked version has a real chance of throwing -- and
        // assert the terminal is still coherent afterwards.
        var view = new TerminalView { Process = "" };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        window.UpdateLayout();

        try
        {
            var stop = false;
            var writer = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                    view.Terminal.Write("some output line\r\n");
            }) { IsBackground = true };

            writer.Start();

            Assert.DoesNotThrow(() =>
            {
                for (var i = 0; i < 40; i++)
                {
                    window.Width = 600 + (i % 7) * 30;
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                }
            });

            Volatile.Write(ref stop, true);
            writer.Join(TimeSpan.FromSeconds(5));

            Assert.That(view.Terminal.Cols, Is.GreaterThan(0));
            Assert.That(view.Terminal.Buffer.Length, Is.GreaterThan(0));
        }
        finally { window.Close(); }
    }
}
