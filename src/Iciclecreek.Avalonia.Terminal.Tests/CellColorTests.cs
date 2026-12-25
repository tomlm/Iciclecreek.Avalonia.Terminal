using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using XTerm.Common;
using Avalonia.Skia.Helpers;
using Avalonia.Threading;
using NUnit.Framework;
using SkiaSharp;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class CellColorTests
{
    private sealed class CountingView : TerminalView
    {
        public int Paints { get; private set; }

        public override void Render(DrawingContext context)
        {
            Paints++;
            base.Render(context);
        }
    }

    private static void WithView(Action<CountingView> check)
    {
        var view = new CountingView { Process = "", DrawBlockGlyphs = true, CursorBlink = false, FontSize = 22 };
        var window = TerminalHost.Show(view);
        try { check(view); }
        finally { window.Close(); }
    }

    // Keep the assembly's dispatcher. For fills and block art we can render directly
    // onto a Skia canvas. Font glyphs belong to the headless backend, so inspect those
    // through DrawingGroup instead of sending a foreign glyph implementation to Skia.
    private static SKBitmap Render(TerminalView view, SKColor? backdrop = null)
    {
        var frame = new SKBitmap(320, 180);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(backdrop ?? SKColors.Transparent);
        DrawingContextHelper.RenderAsync(canvas, view).GetAwaiter().GetResult();
        return frame;
    }

    private static Color At(SKBitmap frame, TerminalView view, double col, double row)
    {
        var pixel = frame.GetPixel((int)(col * view.CharWidth), (int)(row * view.CharHeight));
        return Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue);
    }

    private static Drawing[] Record(TerminalView view) => Frame(view).Select(d => d.Item).ToArray();

    [AvaloniaTest]
    public void Defaults_keep_custom_overlays_in_paint_order() => WithView(view =>
    {
        Assert.That(view.CellColors, Is.EqualTo(new TerminalCellColors()));
        view.SearchHighlightBrush = Brushes.Red;
        view.SearchCurrentBrush = Brushes.Blue;
        view.SelectionBrush = Brushes.Lime;
        view.Terminal.Write("█ █");
        Assert.That(view.FindInBuffer("█"), Is.EqualTo(2));
        view.FindNext();
        using var searched = Render(view);
        Assert.That(At(searched, view, .5, .5), Is.EqualTo(Colors.Blue));
        Assert.That(At(searched, view, 2.5, .5), Is.EqualTo(Colors.Red));
        Select(view, 0);
        using var selected = Render(view);
        Assert.That(At(selected, view, .5, .5), Is.EqualTo(Colors.Lime));
    });

    [AvaloniaTest]
    public void Unconfigured_hits_remain_overlays_except_where_selection_intersects() => WithView(view =>
    {
        view.SearchHighlightBrush = Brushes.Blue;
        view.CellColors = new() { Selection = new(Colors.Red, Colors.Lime) };
        view.Terminal.Write("▀▀▀");
        Assert.That(view.FindInBuffer("▀▀▀"), Is.EqualTo(1));
        Select(view, 1);
        using var frame = Render(view);
        Assert.That(At(frame, view, .5, .25), Is.EqualTo(Colors.Blue));
        Assert.That(At(frame, view, 1.5, .25), Is.EqualTo(Colors.Red));
        Assert.That(At(frame, view, 1.5, .75), Is.EqualTo(Colors.Lime));
        Assert.That(At(frame, view, 2.5, .25), Is.EqualTo(Colors.Blue));
    });

    [AvaloniaTest]
    public void Hits_split_a_run_and_selection_wins_until_cleared() => WithView(view =>
    {
        view.Terminal.Write("▀▀▀");
        using var cached = Render(view);
        view.CellColors = new()
        {
            Search = new(Colors.Red, Colors.Blue),
            SearchCurrent = new(Colors.Lime, Colors.Magenta),
            Selection = new(CellColor.Background, CellColor.Foreground)
        };
        Assert.That(view.FindInBuffer("▀"), Is.EqualTo(3));
        view.FindNext();
        Select(view, 1);
        using var frame = Render(view);
        Assert.That(At(frame, view, .5, .25), Is.EqualTo(Colors.Lime));
        Assert.That(At(frame, view, .5, .75), Is.EqualTo(Colors.Magenta));
        Assert.That(At(frame, view, 1.5, .25), Is.EqualTo(Colors.Black));
        Assert.That(At(frame, view, 1.5, .75), Is.EqualTo(Colors.White));
        Assert.That(At(frame, view, 2.5, .25), Is.EqualTo(Colors.Red));
        Assert.That(At(frame, view, 2.5, .75), Is.EqualTo(Colors.Blue));

        view.FindNext();
        view.Terminal.Selection.ClearSelection();
        using var moved = Render(view);
        Assert.That(At(moved, view, 1.5, .25), Is.EqualTo(Colors.Lime));
        view.ClearSearch();
        using var clear = Render(view);
        Assert.That(At(clear, view, 1.5, .75), Is.EqualTo(Colors.Black));
    });

    [AvaloniaTest]
    public void Replacing_options_invalidates_the_visible_frame_and_keeps_the_brush() => WithView(view =>
    {
        view.SelectionBrush = Brushes.Blue;
        view.Terminal.Write("▀");
        Select(view, 0);
        view.CellColors = new() { Selection = new(Foreground: Colors.Red) };
        static void PumpFrame()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        PumpFrame();
        using var first = Render(view);
        Assert.That(At(first, view, .5, .25), Is.EqualTo(Colors.Red));
        int before = view.Paints;
        PumpFrame();
        Assert.That(view.Paints, Is.EqualTo(before), "the initial frame must have settled");
        view.CellColors = view.CellColors with { Selection = new(Foreground: Colors.Lime) };
        PumpFrame();
        Assert.That(view.Paints, Is.GreaterThan(before));
        using var second = Render(view);
        Assert.That(At(second, view, .5, .25), Is.EqualTo(Colors.Lime));
        Assert.That(At(second, view, .5, .75), Is.EqualTo(Colors.Blue));
    });

    [AvaloniaTest]
    public void Continuation_column_selects_both_halves_of_an_inverse_wide_glyph() => WithView(view =>
    {
        view.Terminal.Write("\x1b[38;2;255;0;0;48;2;0;0;255;7m界\x1b[0m ");
        view.CellColors = new() { Selection = new(CellColor.Foreground, CellColor.Foreground) };
        Select(view, 1);
        var draws = Record(view);
        var fill = draws.OfType<GeometryDrawing>().Single(d =>
            d.Brush is ISolidColorBrush b && b.Color == Colors.Blue);
        Assert.That(fill.Geometry!.Bounds.X, Is.Zero);
        Assert.That(fill.Geometry.Bounds.Width, Is.EqualTo(2 * view.CharWidth).Within(1));
        Assert.That(((ISolidColorBrush)draws.OfType<GlyphRunDrawing>().First().Foreground!).Color, Is.EqualTo(Colors.Blue));
    });

    [AvaloniaTest]
    [TestCase(0, 0, 0, 1)]
    [TestCase(1, 1, 1, 2)]
    [TestCase(2, 2, 1, 2)]
    [TestCase(0, 1, 0, 3)]
    [TestCase(2, 3, 1, 3)]
    public void The_default_selection_overlay_covers_whole_wide_glyphs(int from, int to, int left, int width) => WithView(view =>
    {
        view.SelectionBrush = Brushes.Lime;
        view.Terminal.Write("A界B");
        var selection = view.Terminal.Selection;
        selection.StartSelection(from, 0);
        selection.UpdateSelection(to, 0);
        selection.EndSelection();

        var fill = Record(view).OfType<GeometryDrawing>().Single(d =>
            d.Brush is ISolidColorBrush b && b.Color == Colors.Lime);
        Assert.That(fill.Geometry!.Bounds.X, Is.EqualTo(left * view.CharWidth).Within(1));
        Assert.That(fill.Geometry.Bounds.Width, Is.EqualTo(width * view.CharWidth).Within(1));
    });

    [AvaloniaTest]
    public void Translucent_cells_replace_the_surface_once_even_on_cached_rows() => WithView(view =>
    {
        view.Background = new SolidColorBrush(Color.FromArgb(128, 0, 0, 255), .5);
        view.Terminal.Write("\x1b[48;2;255;0;0m  \x1b[0m");
        using var original = Render(view);
        Assert.That(At(original, view, .5, .5), Is.EqualTo(Colors.Red));
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true };
        using var frame = Render(view);
        foreach (var (x, y) in new[] { (.5, .5), (1.5, .5) })
        {
            var cell = At(frame, view, x, y);
            Assert.That(cell.A, Is.EqualTo(64).Within(1), $"at {x}, {y}");
            Assert.That(cell.R, Is.EqualTo(255).Within(1));
            Assert.That(cell.B, Is.Zero);
        }
        Assert.That(At(frame, view, 4.5, .5).A, Is.EqualTo(64).Within(1));
    });

    [AvaloniaTest]
    public void Transparent_view_composites_explicit_cells_once_over_the_host_image() => WithView(view =>
    {
        view.Background = Brushes.Transparent;
        view.Terminal.Write("\x1b[48;2;255;0;0m \x1b[0m");
        view.CellColors = new() { CellBackgroundOpacity = .5 };
        Assert.That(view.CellColors.ApplyBackgroundOpacityToCells, Is.False);
        using var disabled = Render(view);
        Assert.That(At(disabled, view, .5, .5), Is.EqualTo(Colors.Red));

        view.CellColors = view.CellColors with { ApplyBackgroundOpacityToCells = true };
        using var layer = Render(view);
        Assert.That(At(layer, view, .5, .5).A, Is.EqualTo(128).Within(1));
        Assert.That(At(layer, view, 1.5, .5).A, Is.Zero);
        using var composite = Render(view, SKColors.Blue);
        var mixed = At(composite, view, .5, .5);
        Assert.That(mixed.R, Is.EqualTo(128).Within(1));
        Assert.That(mixed.B, Is.EqualTo(127).Within(1));
        Assert.That(At(composite, view, 1.5, .5), Is.EqualTo(Colors.Blue));

        view.CellColors = view.CellColors with { CellBackgroundOpacity = null };
        using var reset = Render(view);
        Assert.That(At(reset, view, .5, .5).A, Is.Zero);
    });

    [AvaloniaTest]
    public void Cell_opacity_keeps_an_opaque_surface_under_explicit_fills() => WithView(view =>
    {
        view.Background = Brushes.Blue;
        view.Terminal.Write("\x1b[48;2;255;0;0m \x1b[0m");
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true, CellBackgroundOpacity = .5 };
        using var frame = Render(view);
        var mixed = At(frame, view, .5, .5);
        Assert.That(mixed.A, Is.EqualTo(255));
        Assert.That(mixed.R, Is.EqualTo(128).Within(1));
        Assert.That(mixed.B, Is.EqualTo(127).Within(1));
        Assert.That(At(frame, view, 1.5, .5), Is.EqualTo(Colors.Blue));
    });

    [AvaloniaTest]
    public void Cell_opacity_clamps_and_falls_back_without_changing_surface_alpha() => WithView(view =>
    {
        view.Background = new SolidColorBrush(Color.FromArgb(128, 0, 0, 255), .5);
        view.Terminal.Write("\x1b[48;2;255;0;0m \x1b[0m");
        Check(.75, 191);
        Check(-1, 0);
        Check(2, 255);
        Check(double.NaN, 64);
        Check(double.PositiveInfinity, 64);
        Check(double.NegativeInfinity, 64);
        Check(null, 64);

        void Check(double? opacity, int expected)
        {
            view.CellColors = new() { ApplyBackgroundOpacityToCells = true, CellBackgroundOpacity = opacity };
            using var frame = Render(view);
            var cell = At(frame, view, .5, .5);
            Assert.That(cell.A, Is.EqualTo(expected).Within(1), $"opacity {opacity}");
            Assert.That(cell.B, Is.Zero);
            Assert.That(At(frame, view, 1.5, .5).A, Is.EqualTo(64).Within(1));
        }
    });

    [AvaloniaTest]
    public void Cell_opacity_leaves_highlights_glyphs_and_cursor_independent() => WithView(view =>
    {
        StartCursor(view);
        view.Background = Brushes.Transparent;
        var tint = Color.FromArgb(103, 0, 0, 255);
        view.CellColors = new()
        {
            ApplyBackgroundOpacityToCells = true, CellBackgroundOpacity = .25,
            Selection = new(Colors.Lime, tint), Cursor = CellColor.Background
        };
        view.Terminal.Write("\x1b[48;2;255;0;0mW\r");
        Select(view, 0);
        var draws = Record(view);
        var fills = draws.OfType<GeometryDrawing>().Select(d => d.Brush).OfType<ISolidColorBrush>().ToArray();
        Assert.That(fills.Single(b => b.Color == Colors.Red).Opacity, Is.EqualTo(.25));
        Assert.That(fills.Single(b => b.Color == tint).Opacity, Is.EqualTo(1));
        Assert.That(draws.OfType<GlyphRunDrawing>().Any(g =>
            g.Foreground is ISolidColorBrush b && b.Color == Colors.Lime && b.Opacity == 1), Is.True);
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
    });

    [AvaloniaTest]
    public void Doubled_and_sized_backgrounds_share_opacity_without_dimming_the_ink() => WithView(view =>
    {
        view.Background = new SolidColorBrush(Colors.Black, .5);
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true };
        view.Terminal.Write("\x1b[48;2;255;0;0m\x1b#6a\r\n\x1b]66;s=2;z\x1b\\");
        var draws = Record(view);
        var fills = draws.OfType<GeometryDrawing>().Select(d => d.Brush)
            .OfType<ISolidColorBrush>().Where(b => b.Color == Colors.Red).ToArray();
        Assert.That(fills, Has.Length.EqualTo(2));
        Assert.That(fills.All(b => b.Opacity == .5), Is.True);
        Assert.That(draws.OfType<GlyphRunDrawing>().Count(d => d.Foreground?.Opacity == 1), Is.GreaterThanOrEqualTo(2));
    });

    [AvaloniaTest]
    public void Search_can_swap_each_cells_own_colours_without_revealing_concealed_text() => WithView(view =>
    {
        view.Terminal.Write("\x1b[38;2;255;0;0m▀\x1b[38;2;0;255;0m▀\x1b[8m▀");
        view.CellColors = new() { Search = new(CellColor.Background, CellColor.Foreground) };
        Assert.That(view.FindInBuffer("▀▀▀"), Is.EqualTo(1));
        using var frame = Render(view);
        Assert.That(At(frame, view, .5, .75), Is.EqualTo(Colors.Red));
        Assert.That(At(frame, view, 1.5, .75), Is.EqualTo(Colors.Lime));
        Assert.That(At(frame, view, 1.5, .25), Is.EqualTo(Colors.Black));
        Assert.That(At(frame, view, 2.5, .25), Is.EqualTo(Colors.Lime));
    });

    [AvaloniaTest]
    public void Doubled_and_sized_text_honour_highlight_boundaries() => WithView(view =>
    {
        view.Terminal.Write("\x1b#6abc\r\n\x1b]66;s=2;z\x1b\\");
        view.CellColors = new() { Search = new(Colors.Lime, Colors.Lime) };
        Assert.That(view.FindInBuffer("b"), Is.EqualTo(1));
        var doubled = Record(view);
        var hit = doubled.OfType<GeometryDrawing>().Single(d =>
            d.Brush is ISolidColorBrush b && b.Color == Colors.Lime);
        Assert.That(hit.Geometry!.Bounds.X, Is.EqualTo(view.CharWidth).Within(1));
        Assert.That(hit.Geometry.Bounds.Width, Is.EqualTo(view.CharWidth).Within(1));
        Assert.That(doubled.OfType<GlyphRunDrawing>().Any(d =>
            d.Foreground is ISolidColorBrush b && b.Color == Colors.Lime), Is.True);
        view.CellColors = new() { Selection = new(Colors.Red, Colors.Red) };
        Select(view, 0, 1);
        var sized = Record(view);
        Assert.That(sized.OfType<GeometryDrawing>().Any(d =>
            d.Brush is ISolidColorBrush b && b.Color == Colors.Red && d.Geometry!.Bounds.Height > view.CharHeight), Is.True);
        Assert.That(sized.OfType<GlyphRunDrawing>().Any(d =>
            d.Foreground is ISolidColorBrush b && b.Color == Colors.Red), Is.True);
    });

    [AvaloniaTest]
    public void Cursor_uses_live_accent_or_explicit_cell_ink() => WithView(view =>
    {
        view.AttachConnection(new CancellablePushConnection());
        view.CursorStyle = XTerm.Common.CursorStyle.Block;
        view.CursorColor = Colors.Black;
        view.Focus();
        Assert.That(view.IsFocused, Is.True);
        view.Terminal.Write("\x1b[38;2;255;0;0;48;2;0;0;255mM\r");
        view.Terminal.Options.Theme = new() { CursorAccent = "#00ff00" };
        AssertInk(Colors.Lime);
        view.CellColors = new() { CursorText = CellColor.Foreground };
        AssertInk(Colors.Red);
        view.CellColors = new() { CursorText = CellColor.Background };
        AssertInk(Colors.Blue);
        view.CellColors = new();
        view.Terminal.Options.Theme = new() { CursorAccent = "invalid" };
        AssertInk(Colors.Blue);

        void AssertInk(Color ink)
        {
            var cursor = Record(view).OfType<GlyphRunDrawing>().Last();
            Assert.That(((ISolidColorBrush)cursor.Foreground!).Color, Is.EqualTo(ink));
        }
    });

    private static readonly Color HostCursor = Color.FromArgb(117, 1, 2, 3);
    private static Color WithHostAlpha(Color color) => Color.FromArgb(HostCursor.A, color.R, color.G, color.B);

    private static void StartCursor(TerminalView view, CursorStyle style = CursorStyle.Bar)
    {
        view.AttachConnection(new CancellablePushConnection());
        view.CursorStyle = style;
        view.CursorColor = HostCursor;
        view.Focus();
        Assert.That(view.IsFocused, Is.True);
    }

    private static Color CursorPaint(TerminalView view, bool hollow = false)
    {
        var shape = Record(view).OfType<GeometryDrawing>().Last();
        var brush = (ISolidColorBrush)(hollow ? shape.Pen!.Brush! : shape.Brush!);
        Assert.That(brush.Opacity, Is.EqualTo(1));
        return brush.Color;
    }

    [AvaloniaTest]
    [TestCase(CursorStyle.Bar, false)]
    [TestCase(CursorStyle.Underline, false)]
    [TestCase(CursorStyle.Block, false)]
    [TestCase(CursorStyle.Block, true)]
    public void Cursor_styles_use_cell_rgb_and_host_alpha_independently_of_ink(CursorStyle style, bool hollow)
        => WithView(view =>
    {
        StartCursor(view, style);
        view.HollowBlockCursor = hollow;
        view.Terminal.Write("\x1b[38;2;255;0;0;48;2;0;0;255;7mM\r");
        Assert.That(CursorPaint(view, hollow), Is.EqualTo(HostCursor));
        view.CellColors = new() { Cursor = CellColor.Foreground, CursorText = Colors.Lime };
        Assert.That(CursorPaint(view, hollow), Is.EqualTo(WithHostAlpha(Colors.Blue)));
        if (style == CursorStyle.Block && !hollow)
        {
            var glyph = Record(view).OfType<GlyphRunDrawing>().Last();
            Assert.That(((ISolidColorBrush)glyph.Foreground!).Color, Is.EqualTo(Colors.Lime));
        }
        view.Terminal.Write("\x1b[?5h");
        Assert.That(CursorPaint(view, hollow), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.CellColors = view.CellColors with { Cursor = CellColor.Background };
        Assert.That(CursorPaint(view, hollow), Is.EqualTo(WithHostAlpha(Colors.Blue)));
        view.CellColors = view.CellColors with { Cursor = null };
        Assert.That(CursorPaint(view, hollow), Is.EqualTo(HostCursor));
    });

    [AvaloniaTest]
    public void Cursor_follows_the_displayed_selection_edge_and_ignores_highlight_colours() => WithView(view =>
    {
        StartCursor(view);
        view.CellColors = new() { Cursor = CellColor.Foreground, Selection = new(Colors.Gold, Colors.Lime) };
        view.Terminal.Write("\x1b[38;2;255;0;0mA\x1b[38;2;0;0;255mB");
        foreach (var expected in new[] { Colors.Blue, Colors.Red })
        {
            view.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left, KeyModifiers = KeyModifiers.Shift
            });
            Assert.That(view.Terminal.Buffer.X, Is.EqualTo(2));
            Assert.That(view.CaretPosition.Column, Is.LessThan(2));
            Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(expected)));
        }
    });

    [AvaloniaTest]
    public void Cursor_uses_wide_leader_blank_and_default_colours_and_falls_back_past_the_line() => WithView(view =>
    {
        StartCursor(view);
        view.Background = new SolidColorBrush(Colors.Gold, 0.2);
        view.CellColors = new() { Cursor = CellColor.Background, ApplyBackgroundOpacityToCells = true };
        view.Terminal.Write("\x1b[48;2;255;0;0m界\x1b[48;2;0;0;255m \x1b[0m\r");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.Terminal.Write("\x1b[2G");
        Assert.That(view.CaretPosition.Column, Is.EqualTo(1));
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.Terminal.Write("\x1b[3G");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Blue)));
        view.Terminal.Write("\x1b[4G");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Gold)));
        view.Terminal.Write($"\x1b[{view.Terminal.Cols}GZ");
        Assert.That(view.CaretPosition.Column, Is.EqualTo(view.Terminal.Cols), "pending wrap");
        Assert.That(CursorPaint(view), Is.EqualTo(HostCursor));
    });

    [AvaloniaTest]
    public void Cursor_uses_the_painted_frame_until_synchronized_output_is_released() => WithView(view =>
    {
        StartCursor(view);
        view.CellColors = new() { Cursor = CellColor.Foreground };
        view.Terminal.Write("\x1b[?2026h\x1b[38;2;255;0;0mA\r\x1b[?2026l");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.Terminal.Write("\x1b[?2026h\x1b[38;2;0;0;255mB\r");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.Terminal.Write("\x1b[?2026l");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Blue)));
    });

    [AvaloniaTest]
    public void Reloading_cursor_colours_leaves_the_host_and_OSC_12_report_alone() => WithView(view =>
    {
        StartCursor(view);
        string reply = "";
        view.Terminal.DataReceived += (_, e) => reply += e.Data;
        const string query = "\x1b]12;?\x1b\\";
        view.Terminal.Write("\x1b]12;#abcdef\x1b\\" + query);
        Assert.That(reply, Does.Contain("12;rgb:"));
        var original = reply;
        reply = "";
        view.CellColors = new() { Cursor = Color.FromArgb(10, 255, 0, 0) };
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Red)));
        view.CellColors = new() { Cursor = CellColor.Foreground };
        view.Terminal.Write("\x1b]10;#00ff00\x1b\\");
        Assert.That(CursorPaint(view), Is.EqualTo(WithHostAlpha(Colors.Lime)));
        view.Terminal.Write(query);
        Assert.That(reply, Is.EqualTo(original));
        Assert.That(view.CursorColor, Is.EqualTo(HostCursor));
        view.CellColors = new();
        Assert.That(CursorPaint(view), Is.EqualTo(HostCursor));
    });

    [AvaloniaTest]
    public void Window_forwards_options_before_and_after_show()
    {
        var options = new TerminalCellColors { Selection = new(Colors.Black, Colors.White) };
        var window = new TerminalWindow { Process = "", CellColors = options }.Realise();
        try
        {
            var view = window.Control().View();
            Assert.That(view.CellColors, Is.EqualTo(options));
            window.CellColors = options with { CursorText = Colors.Lime };
            Assert.That(view.CellColors.CursorText, Is.EqualTo(new CellColor(Colors.Lime)));

            // A binding can supply null even though the CLR setter is non-nullable.
            window.CellColors = null!;
            Assert.That(view.CellColors, Is.EqualTo(new TerminalCellColors()));
            Assert.DoesNotThrow(() => Record(view));
        }
        finally { window.Close(); }
    }
}
