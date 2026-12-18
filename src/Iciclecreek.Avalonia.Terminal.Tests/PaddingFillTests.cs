using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Skia.Helpers;
using Avalonia.VisualTree;
using NUnit.Framework;
using SkiaSharp;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class PaddingFillTests
{
    private const string Red = "\x1b[48;2;255;0;0m";
    private const string Blue = "\x1b[48;2;0;0;255m";

    private static TerminalPaddingFill BoundsFor(TerminalView view, bool always = false) =>
        new(new Rect(view.Bounds.Size), new Rect(-11, -7, view.Bounds.Width + 28, view.Bounds.Height + 22), always);

    // Recorded surface fills cover Bounds before clipping. Only sample outside the
    // view here. The real host test below also checks coverage inside the clip.
    private static Color? At(TerminalView view, double x, double y) => Frame(view)
        .Where(d => d.Item is GeometryDrawing { Brush: ISolidColorBrush, Geometry: { } g }
            && g.Bounds.TransformToAABB(d.Matrix).Contains(new Point(x, y)))
        .Select(d => (Color?)((ISolidColorBrush)((GeometryDrawing)d.Item).Brush!).Color)
        .SingleOrDefault();

    [AvaloniaTest]
    public void Translated_host_fills_corners_once_without_extending_input_or_covering_scrollbar()
    {
        var host = new TerminalControl
        {
            Process = "", Padding = new Thickness(13, 17, 24, 28), FontSize = 20,
            Background = new SolidColorBrush(Colors.Black, 0.5), SuppressCursor = true
        };
        var window = TerminalHost.Show(host);
        try
        {
            var view = host.View();
            view.Margin = host.Padding;
            var bar = host.GetVisualDescendants().OfType<ScrollBar>().Single();
            window.UpdateLayout();
            // The assembly shares a compositor. Drain pending commits from earlier
            // windows before measuring this host and publishing its transform.
            PumpFrame();
            var cols = view.Terminal.Cols;
            var rows = view.Terminal.Rows;
            var width = cols * view.CharWidth;
            var height = rows * view.CharHeight;
            var dx = Math.Floor((view.Bounds.Width - width) / 2);
            var dy = Math.Floor((view.Bounds.Height - height) / 2);
            Assert.That(dx + dy, Is.GreaterThan(0));
            view.RenderTransform = new TranslateTransform(dx, dy);
            var origin = view.TranslatePoint(default, host)!.Value;
            var barX = bar.TranslatePoint(default, host)!.Value.X;
            Assert.That(origin, Is.EqualTo(new Point(13 + dx, 17 + dy)));
            Assert.That(barX, Is.LessThan(host.Bounds.Width));
            var outer = new Rect(-origin.X, -origin.Y, barX, host.Bounds.Height);
            var inner = new Rect(0, 0, width, height);
            var fill = new TerminalPaddingFill(inner, outer, ExtendAlways: true);
            view.Terminal.Write($"{Red} \x1b[1;{cols}H{Blue} \x1b[{rows};1H \x1b[{rows};{cols}H{Red} ");
            var last = new Point(width - view.CharWidth / 2, height - view.CharHeight / 2);
            var beyond = new Point(width + 1, height - 1);

            static void PumpFrame()
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }

            SKBitmap Paint(bool enabled, double? cellOpacity = null)
            {
                var clip = new RectangleGeometry(enabled ? outer : inner);
                view.Clip = clip;
                host.CellColors = new()
                {
                    PaddingFill = enabled ? fill : null, ApplyBackgroundOpacityToCells = true,
                    CellBackgroundOpacity = cellOpacity
                };
                Assert.That(view.CellColors.PaddingFill, Is.EqualTo(enabled ? fill : null));
                Assert.That(view.HitTest(last) && clip.Rect.Contains(last), Is.True);
                Assert.That(view.HitTest(beyond) && clip.Rect.Contains(beyond), Is.False);
                Assert.That(view.HitTest(new Point(-1, 1)), Is.False);
                Assert.That((view.Terminal.Cols, view.Terminal.Rows), Is.EqualTo((cols, rows)));
                var bitmap = new SKBitmap((int)host.Bounds.Width, (int)host.Bounds.Height);
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.Transparent);
                // HeadlessGeometryStub rejects even an interior hit and cannot be
                // rendered by Skia. Remove the visual clip for the host pass so
                // it cannot mask an expanded input target or paint over the bar.
                view.Clip = null;
                try
                {
                    PumpFrame();
                    var target = view.TranslatePoint(last, host)!.Value;
                    Assert.That(host.InputHitTest(target), Is.SameAs(view),
                        $"last cell at {target}, view {view.Bounds}, fill enabled {enabled}");
                    if (enabled)
                        Assert.That(host.InputHitTest(view.TranslatePoint(beyond, host)!.Value), Is.Not.SameAs(view));
                    // Keep the real scrollbar column but avoid drawing its headless
                    // arrow paths in Skia. Any leaked background stays visible.
                    bar.Opacity = 0;
                    try { DrawingContextHelper.RenderAsync(canvas, host).GetAwaiter().GetResult(); }
                    finally { bar.ClearValue(Visual.OpacityProperty); }
                }
                finally { view.Clip = clip; }
                return bitmap;
            }

            using var original = Paint(false);
            var right = (int)barX - 2;
            var bottom = original.Height - 2;
            Assert.That(original.GetPixel(1, 1).Alpha, Is.Zero);
            foreach (var enabled in new[] { true, false, true })
            {
                using var frame = Paint(enabled);
                for (int x = (int)barX; x < frame.Width; x++)
                    Assert.That(frame.GetPixel(x, 2), Is.EqualTo(original.GetPixel(x, 2)));
                if (!enabled)
                {
                    Assert.That(frame.GetPixel(1, 1).Alpha, Is.Zero);
                    continue;
                }
                foreach (var (x, y, red) in new[] { (1, 1, true), (right, 1, false), (1, bottom, false),
                    (right, bottom, true), (1, (int)origin.Y + 1, true), ((int)origin.X + 1, 1, true),
                    ((int)origin.X + 1, (int)origin.Y + 1, true), ((int)(origin.X + width), bottom, true) })
                {
                    var pixel = frame.GetPixel(x, y);
                    Assert.That(pixel.Alpha, Is.EqualTo(128).Within(1), $"at {x},{y}");
                    Assert.That(pixel.Red, Is.EqualTo(red ? 255 : 0), $"at {x},{y}");
                    Assert.That(pixel.Blue, Is.EqualTo(red ? 0 : 255), $"at {x},{y}");
                }
            }

            host.Background = Brushes.Blue;
            using var opaque = Paint(true, .5);
            var cell = opaque.GetPixel((int)origin.X + 1, (int)origin.Y + 1);
            Assert.That(cell.Alpha, Is.EqualTo(255));
            Assert.That(cell.Red, Is.EqualTo(128).Within(1));
            Assert.That(cell.Blue, Is.EqualTo(127).Within(1));
            Assert.That(opaque.GetPixel(1, 1), Is.EqualTo(cell));
            Assert.That(opaque.GetPixel(1, (int)origin.Y + 1), Is.EqualTo(cell));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("plain", false)]
    [TestCase("default", false)]
    [TestCase("prompt", false)]
    [TestCase("powerline", false)]
    [TestCase("powerline", true)]
    [TestCase("default", true)]
    public void Only_primary_vertical_edges_apply_the_row_exclusions(string kind, bool alternate)
    {
        var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            if (alternate)
                view.Terminal.SwitchToAltBuffer();
            var cols = view.Terminal.Cols;
            var row = kind switch
            {
                "default" => new string(' ', cols - 1),
                "prompt" => "\x1b]133;A\x1b\\" + new string(' ', cols),
                "powerline" => "a\uE0B0" + new string(' ', cols - 2),
                _ => new string(' ', cols)
            };
            view.CellColors = new() { PaddingFill = BoundsFor(view) };
            view.Terminal.Write("\x1b[?2026h" + Red + row + "\x1b[?2026l");
            if (kind == "prompt")
                Assert.That(view.VisibleMarks.Any(m => m.Kind == XTerm.Common.ShellIntegrationMark.PromptStart), Is.True);
            var expected = alternate || kind == "plain" ? Colors.Red : Colors.Black;
            Assert.That(At(view, -4, 3), Is.EqualTo(Colors.Red));
            Assert.That(At(view, 3, -4), Is.EqualTo(expected));
            Assert.That(At(view, -4, -4), Is.EqualTo(expected));
            view.CellColors = new() { PaddingFill = BoundsFor(view, always: true) };
            Assert.That(At(view, -4, -4), Is.EqualTo(Colors.Red));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Padding_uses_the_pinned_frame_and_ignores_search_and_selection()
    {
        var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            view.CellColors = new()
            {
                PaddingFill = BoundsFor(view, true),
                Selection = new(Colors.Green, Colors.Gold),
                Search = new(Colors.White, Colors.Lime)
            };
            view.Terminal.Write("\x1b[?2026h" + Red + "AB\x1b[?2026l");
            Assert.That(view.FindInBuffer("AB"), Is.EqualTo(1));
            Select(view, 0);
            Assert.That(At(view, 1, -3), Is.EqualTo(Colors.Red));
            Assert.That(At(view, view.CharWidth + 1, -3), Is.EqualTo(Colors.Red));
            view.Terminal.Write("\x1b[?2026h\r" + Blue + "AB");
            Assert.That(At(view, -4, 3), Is.EqualTo(Colors.Red));
            view.Terminal.Write("\x1b[?2026l");
            Assert.That(At(view, -4, 3), Is.EqualTo(Colors.Blue));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Rectangle_changes_preserve_shaped_runs_and_the_gutter_blocks_left_extension()
    {
        WithInter(view =>
        {
            view.GutterWidth = 12;
            view.UpdateLayout();
            var fill = BoundsFor(view, true);
            view.Terminal.Write(Red + "\x1b[4mab");
            Assert.That(At(view, -4, 3), Is.Null);
            var line = view.Terminal.Buffer.GetLine(0)!;
            var runs = (List<TerminalView.CachedTextRun>)line.Cache!;
            Assert.That(runs[0].Text, Is.Not.Null);
            view.CellColors = new() { PaddingFill = fill };
            Assert.That(At(view, -4, 3), Is.EqualTo(Colors.Black));
            Assert.That(At(view, 4, -3), Is.EqualTo(Colors.Black));
            Assert.That(At(view, 14, -3), Is.EqualTo(Colors.Red));
            view.CellColors = view.CellColors with
            {
                PaddingFill = fill with { OuterBounds = new Rect(-3, -2, view.Bounds.Width + 6, view.Bounds.Height + 4) }
            };
            Assert.That(At(view, 14, -3), Is.Null);
            Assert.That(At(view, 14, -1), Is.EqualTo(Colors.Red));
            Assert.That(line.Cache, Is.SameAs(runs));
        });
    }

    [AvaloniaTest]
    [TestCase("normal")]
    [TestCase("double-width")]
    [TestCase("sized")]
    public void Edge_ink_follows_resolved_inverse_and_reverse_video(string mode)
    {
        var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        try
        {
            view.CellColors = new() { PaddingFill = BoundsFor(view, true) };
            var text = mode switch
            {
                "double-width" => "\x1b#6A",
                "sized" => "\x1b]66;s=2;A\x1b\\",
                _ => "A"
            };
            view.Terminal.Write(Red + "\x1b[38;2;0;0;255;7m" + text);
            Assert.That(At(view, -2, 1), Is.EqualTo(Colors.Blue));
            view.Terminal.Write("\x1b[?5h");
            Assert.That(At(view, -2, 1), Is.EqualTo(Colors.Red));
        }
        finally { window.Close(); }
    }
}
