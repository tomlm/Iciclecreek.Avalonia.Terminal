using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// <see cref="TerminalView.CellPixelSize"/>: a host that knows the cell's real size in device pixels
/// overrides the one measured from the font.
/// </summary>
/// <remarks>
/// The case it exists for: under a console UI one layout unit is a whole cell, so the measured size
/// is 1x1 and an application asking CSI 14 t sizes every Sixel or Kitty picture at one pixel per cell.
/// </remarks>
[TestFixture]
public class CellPixelSizeTests
{
    private static (TerminalView view, Window window) Realised(PixelSize? cellPixelSize = null)
    {
        var view = new TerminalView { Process = "", CellPixelSize = cellPixelSize };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (view, window);
    }

    private static PixelSize Published(TerminalView view)
        => new(view.Terminal.Options.CellWidthPixels, view.Terminal.Options.CellHeightPixels);

    [AvaloniaTest]
    public void A_size_set_before_the_view_is_shown_is_the_one_published()
    {
        // An object initialiser runs long before there is an emulator to tell.
        var (view, window) = Realised(new PixelSize(10, 20));
        try
        {
            Assert.That(Published(view), Is.EqualTo(new PixelSize(10, 20)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Setting_it_later_publishes_it_and_clearing_it_measures_again()
    {
        var (view, window) = Realised();
        try
        {
            var measured = Published(view);

            view.CellPixelSize = new PixelSize(measured.Width + 7, measured.Height + 11);
            Assert.That(Published(view), Is.EqualTo(new PixelSize(measured.Width + 7, measured.Height + 11)));

            view.CellPixelSize = null;
            Assert.That(Published(view), Is.EqualTo(measured));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_known_size_does_not_follow_the_render_scaling()
    {
        // The host's number is already in device pixels; scaling it again would be wrong twice over.
        var (view, window) = Realised(new PixelSize(10, 20));
        try
        {
            window.SetRenderScaling(2.0);
            view.InvalidateMeasure();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.That(Published(view), Is.EqualTo(new PixelSize(10, 20)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_control_passes_it_to_the_view_it_hosts()
    {
        var control = new TerminalControl { Process = "", CellPixelSize = new PixelSize(9, 18) };
        var window = new Window { Width = 800, Height = 600, Content = control };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var view = control.GetVisualDescendants().OfType<TerminalView>().Single();
            Assert.That(view.CellPixelSize, Is.EqualTo(new PixelSize(9, 18)));
            Assert.That(Published(view), Is.EqualTo(new PixelSize(9, 18)));
        }
        finally { window.Close(); }
    }
}
