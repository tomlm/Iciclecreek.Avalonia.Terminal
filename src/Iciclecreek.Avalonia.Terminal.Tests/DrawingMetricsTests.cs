using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Skia.Helpers;
using NUnit.Framework;
using SkiaSharp;
using XTerm.Common;
using static Iciclecreek.Terminal.CellSizeAdjustment;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class DrawingMetricsTests
{
    [Test]
    public void Sizes_round_to_device_pixels_and_stay_inside_the_available_space()
    {
        Assert.That(TerminalView.AdjustLength(Pixels(0.25), 2, 10, 2), Is.EqualTo(2.5));
        Assert.That(TerminalView.AdjustLength(Percent(-200), 2, 10, 2), Is.EqualTo(0.5));
        Assert.That(TerminalView.AdjustLength(Pixels(1000), 2, 4, 1), Is.EqualTo(4));
        Assert.That(TerminalView.AdjustLength(Pixels(double.NaN), 2, 10, 1), Is.EqualTo(2));
        Assert.That(TerminalView.DecorationBand(10, 2, Percent(-50), Pixels(1), 24, 2, false),
            Is.EqualTo((5.0, 3.0)));
        Assert.That(TerminalView.DecorationBand(10, 2, Pixels(-100), Percent(50), 24, 2, true),
            Is.EqualTo((4.5, 3.0)));
        Assert.That(TerminalView.DecorationBand(10, 2, Pixels(100), Pixels(100), 12, 1, true),
            Is.EqualTo((6.0, 4.0)));
    }

    [Test]
    public void Icon_height_is_a_maximum_on_private_use_ink_only()
    {
        Assert.That(TerminalView.IsIcon(0xF120), Is.True);
        Assert.That(TerminalView.IsIcon(0xF0001), Is.True);
        foreach (var cp in new[] { 'a', 0x2500, 0x2588, 0xE0B0, 0xE0D4, 0x1F600 })
            Assert.That(TerminalView.IsIcon(cp), Is.False, $"U+{cp:X}");
        Assert.That(TerminalView.FitIcon(32, 20, None, 1), Is.EqualTo(1));
        Assert.That(TerminalView.FitIcon(32, 20, Pixels(4), 1), Is.EqualTo(0.75));
        Assert.That(TerminalView.FitIcon(12, 20, Pixels(-4), 1), Is.EqualTo(1));
        Assert.That(TerminalView.FitIcon(30, 20, Percent(-25), 1), Is.EqualTo(0.5));
    }

    [AvaloniaTest]
    public void Replacing_metrics_rebuilds_cached_runs_without_resizing_or_changing_cursor_style()
    {
        var window = new TerminalWindow { Process = "", CursorStyle = CursorStyle.Block }.Realise();
        try
        {
            var view = window.Control().View();
            var grid = (view.CharWidth, view.CharHeight, view.Terminal.Cols, view.Terminal.Rows);
            Assert.That(view.DrawingMetrics, Is.EqualTo(TerminalDrawingMetrics.Default));
            Assert.That(view.HollowBlockCursor, Is.False);
            view.Terminal.Write("\x1b[4:3mabc");
            var row = view.Terminal.Buffer.GetLine(view.Terminal.Buffer.ViewportY)!;
            var original = Strokes(view).Single().Thickness;
            Assert.That(row.Cache, Is.Not.Null);

            window.DrawingMetrics = new() { UnderlineThickness = Pixels(1) };
            window.HollowBlockCursor = true;
            Assert.That(row.Cache, Is.Null);
            Assert.That(view.DrawingMetrics, Is.EqualTo(window.DrawingMetrics));
            Assert.That(view.HollowBlockCursor, Is.True);
            Assert.That(view.Terminal.Options.CursorStyle, Is.EqualTo(CursorStyle.Block));
            Assert.That(Strokes(view).Single().Thickness, Is.EqualTo(Math.Round(original + 1, MidpointRounding.AwayFromZero)));
            window.DrawingMetrics = TerminalDrawingMetrics.Default;
            Assert.That(Strokes(view).Single().Thickness, Is.EqualTo(original));
            Assert.That((view.CharWidth, view.CharHeight, view.Terminal.Cols, view.Terminal.Rows), Is.EqualTo(grid));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Focused_hollow_block_leaves_the_interior_clear_and_bar_and_underline_stay_filled()
    {
        var view = new TerminalView { Process = "", FontSize = 20, CursorBlink = false,
            CursorColor = Colors.Magenta, CursorStyle = CursorStyle.Block };
        var window = TerminalHost.Show(view);
        try
        {
            view.AttachConnection(new RecordingConnection());
            view.Focus();
            Assert.That(view.IsFocused, Is.True);
            Assert.That(Geometry(view).Any(g => g.Brush is ISolidColorBrush b && b.Color == Colors.Magenta), Is.True);

            view.DrawingMetrics = new() { CursorHeight = Pixels(12 - view.CharHeight), CursorThickness = Pixels(1) };
            view.HollowBlockCursor = true;
            var top = Math.Round((Math.Round(view.CharHeight, MidpointRounding.AwayFromZero) - 12) / 2,
                MidpointRounding.AwayFromZero);
            var outline = Geometry(view).Single(g => g.Pen?.Brush is ISolidColorBrush b && b.Color == Colors.Magenta);
            Assert.That(outline.Brush, Is.Null);
            Assert.That(outline.Pen!.Thickness, Is.EqualTo(2));
            Assert.That(outline.Geometry!.Bounds, Is.EqualTo(new Rect(1, top + 1, 18, 10)));
            Assert.That(Geometry(view).Any(g => g.Brush is ISolidColorBrush b && b.Color == Colors.Magenta), Is.False);

            Rect CursorFill() => Geometry(view).Single(g => g.Brush is ISolidColorBrush b && b.Color == Colors.Magenta).Geometry!.Bounds;
            view.CursorStyle = CursorStyle.Bar;
            Assert.That(CursorFill(), Is.EqualTo(new Rect(0, top, 3, 12)));
            view.CursorStyle = CursorStyle.Underline;
            Assert.That(CursorFill(), Is.EqualTo(new Rect(0, top + 9, 20, 3)));
            view.DrawingMetrics = new() { CursorThickness = Pixels(1000), CursorHeight = Pixels(-1000) };
            Assert.That(CursorFill().Height, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(100, 10, 14)]
    [TestCase(-50, 12, 13)]
    public async Task Box_strokes_and_corners_join_without_changing_a_neighbouring_block(int percent, int near, int far)
    {
        var view = new TerminalView { Process = "", FontSize = 24, Background = Brushes.Black, Foreground = Brushes.White };
        var window = TerminalHost.Show(view);
        try
        {
            view.CellHeightAdjustment = Pixels(24 - view.CharHeight);
            window.UpdateLayout();
            view.DrawingMetrics = new() { BoxThickness = Percent(percent), IconHeight = Pixels(-100) };
            view.Terminal.Write("─│█┌┘");
            using var bitmap = new SKBitmap(120, 24);
            using var canvas = new SKCanvas(bitmap);
            await DrawingContextHelper.RenderAsync(canvas, view);
            canvas.Flush();
            for (int y = 0; y < 24; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                var local = x % 24;
                var horizontal = y >= near && y < far;
                var vertical = local >= near && local < far;
                var ink = (x / 24) switch
                {
                    0 => horizontal,
                    1 => vertical,
                    2 => true,
                    3 => (horizontal && local >= near) || (vertical && y >= near),
                    _ => (horizontal && local < far) || (vertical && y < far),
                };
                Assert.That(bitmap.GetPixel(x, y), Is.EqualTo(ink ? SKColors.White : SKColors.Black), $"pixel {x},{y}");
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("overline")]
    [TestCase("9")]
    [TestCase("4")]
    [TestCase("4:2")]
    [TestCase("4:4")]
    [TestCase("4:5")]
    public void Decoration_strokes_move_and_thicken_on_the_first_frame_and_replay(string sgr)
    {
        var view = new TerminalView { Process = "", FontSize = 20 };
        var window = TerminalHost.Show(view);
        try
        {
            if (sgr == "overline")
            {
                // XTerm.NET 3.0.3 exposes the overline attribute but does not set it for SGR 53.
                view.Terminal.Write("abc");
                var line = view.Terminal.Buffer.GetLine(view.Terminal.Buffer.ViewportY)!;
                for (int col = 0; col < 3; col++)
                {
                    var cell = line[col];
                    cell.Attributes.SetOverline(true);
                    line[col] = cell;
                }
            }
            else
                view.Terminal.Write($"\x1b[{sgr}mabc\x1b[0m");
            var change = Pixels(-100);
            var width = Pixels(1);
            view.DrawingMetrics = new()
            {
                OverlinePosition = change, OverlineThickness = width,
                UnderlinePosition = change, UnderlineThickness = width,
                StrikethroughPosition = change, StrikethroughThickness = width
            };
            var first = Strokes(view);
            Assert.That(first, Has.Length.EqualTo(sgr == "4:2" ? 2 : 1));
            Assert.That(first[0].Top, Is.EqualTo(0).Within(0.001));
            Assert.That(first[0].Thickness, Is.GreaterThanOrEqualTo(1));
            Assert.That(Strokes(view), Is.EqualTo(first));

            view.DrawingMetrics = new()
            {
                OverlinePosition = Pixels(100), OverlineThickness = Pixels(2),
                UnderlinePosition = Pixels(100), UnderlineThickness = Pixels(2),
                StrikethroughPosition = Pixels(100), StrikethroughThickness = Pixels(2)
            };
            var last = Strokes(view);
            Assert.That(last[0].Top, Is.GreaterThan(first[0].Top));
            Assert.That(last[0].Thickness, Is.EqualTo(first[0].Thickness + 1));
            Assert.That(last[^1].Top + last[^1].Thickness, Is.EqualTo(Math.Floor(view.CharHeight)).Within(0.001));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Baseline_adjustments_use_the_original_distance_from_the_font_cell_bottom()
    {
        WithInter(view =>
        {
            view.FontSize = 32;
            view.UpdateLayout();
            view.Terminal.Write("W");
            double Baseline()
            {
                var (item, matrix) = Frame(view).First(d => d.Item is GlyphRunDrawing);
                return matrix.Transform(((GlyphRunDrawing)item).GlyphRun!.BaselineOrigin).Y;
            }

            var original = Baseline();
            var height = view.CharHeight;
            var fromBottom = height - original;
            var half = Math.Round(fromBottom / 2, MidpointRounding.AwayFromZero);
            Assert.That(half, Is.GreaterThan(0).And.LessThan(original / 2));

            Check(Pixels(2), -2);
            Check(Pixels(-2), 2);
            Check(Percent(50), -half);
            Check(Percent(-50), half);
            Check(Pixels(1000), -Math.Round(original, MidpointRounding.AwayFromZero));
            Check(Percent(-200), Math.Round(fromBottom, MidpointRounding.AwayFromZero));
            Check(Percent(0), 0);
            Check(Pixels(double.NaN), 0);

            void Check(CellSizeAdjustment change, double shift)
            {
                view.DrawingMetrics = new() { FontBaselineFromBottom = change };
                Assert.That(Baseline(), Is.EqualTo(original + shift).Within(0.001), change.ToString());
                Assert.That(view.CharHeight, Is.EqualTo(height));
            }
        });
    }

    [AvaloniaTest]
    public void Baseline_moves_text_without_moving_the_grid_or_scaling_adjacent_characters()
    {
        var view = new TerminalView { Process = "", FontSize = 20 };
        var window = TerminalHost.Show(view);
        TerminalView.PrimaryGlyphProbe = _ => true;
        try
        {
            view.Terminal.Write("a\uF120b\uE0B0");
            var before = Frame(view).First(d => d.Item is GlyphRunDrawing);
            view.DrawingMetrics = new() { FontBaselineFromBottom = Pixels(2), IconHeight = Percent(-75) };
            var after = Frame(view).Where(d => d.Item is GlyphRunDrawing).ToList();
            Assert.That(after, Has.Count.GreaterThanOrEqualTo(3));
            Assert.That(Baseline(after[0]), Is.EqualTo(Baseline(before) - 2).Within(0.001));
            Assert.That(after[0].Matrix.M11, Is.EqualTo(1));
            Assert.That(after[2].Matrix.M11, Is.EqualTo(1));
            var line = view.Terminal.Buffer.GetLine(view.Terminal.Buffer.ViewportY)!;
            var runs = (List<TerminalView.CachedTextRun>)line.Cache!;
            var arrow = runs.Single(r => r.IsBlockArt);
            Assert.That(arrow.Blocks, Is.EqualTo(new[] { 0xE0B0 }));
            Assert.That(arrow.Icon, Is.Null);
            Assert.That(runs.Single(r => r.StartX == 1).CellCount, Is.EqualTo(1), "isolate the icon");

            static double Baseline((Drawing Item, Matrix Matrix) d) =>
                d.Matrix.Transform(((GlyphRunDrawing)d.Item).GlyphRun!.BaselineOrigin).Y;
        }
        finally { TerminalView.PrimaryGlyphProbe = null; window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Capping_an_icon_keeps_its_underline_aligned_with_neighbouring_cells(bool doubled)
    {
        var view = new TerminalView { Process = "", FontSize = 20,
            DrawingMetrics = new() { IconHeight = Percent(-90) } };
        var window = TerminalHost.Show(view);
        try
        {
            if (doubled)
                view.Terminal.Write("\x1b#6");
            view.Terminal.Write("\x1b[4ma\uF120b\x1b[0m");
            var frame = Frame(view).ToList();
            var scale = doubled ? 2 : 1;
            Assert.That(frame.Any(d => d.Item is GlyphRunDrawing && d.Matrix.M11 < scale), Is.True,
                "the icon must actually be shrunk");
            var lines = frame.Where(d => d.Item is GeometryDrawing { Pen: not null })
                .Select(d => ((GeometryDrawing)d.Item).Geometry!.Bounds.TransformToAABB(d.Matrix)).ToList();
            Assert.That(lines, Has.Count.EqualTo(3));
            Assert.That(lines.Select(l => l.Y), Is.All.EqualTo(lines[0].Y).Within(0.001));
            Assert.That(lines.Select(l => l.Width), Is.All.EqualTo(scale * view.CharWidth).Within(0.001));
        }
        finally { window.Close(); }
    }

    private static (double Top, double Thickness)[] Strokes(TerminalView view) =>
        Frame(view).Where(d => d.Item is GeometryDrawing { Pen: not null }).Select(d =>
        {
            var geometry = (GeometryDrawing)d.Item;
            var thickness = geometry.Pen!.Thickness;
            var bounds = geometry.Geometry!.Bounds.TransformToAABB(d.Matrix);
            return (bounds.Top - thickness / 2, thickness);
        }).OrderBy(s => s.Item1).ToArray();

    private static IEnumerable<GeometryDrawing> Geometry(TerminalView view) =>
        Frame(view).Select(d => d.Item).OfType<GeometryDrawing>();
}
