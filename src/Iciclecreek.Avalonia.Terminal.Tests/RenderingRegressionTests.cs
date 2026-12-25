using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Skia;
using Avalonia.Skia.Helpers;
using NUnit.Framework;
using SkiaSharp;
using XTerm.Common;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class RenderingRegressionTests
{
    private const string Red = "\x1b[48;2;255;0;0m";
    private const string Reset = "\x1b[0m";

    private static void Hosted(Action<TerminalView> check)
    {
        var view = new TerminalView { Process = "", FontSize = 20, CursorBlink = false };
        var window = TerminalHost.Show(view);
        try { check(view); }
        finally { window.Close(); }
    }

    private static SKBitmap Paint(TerminalView view)
    {
        var frame = new SKBitmap((int)view.Bounds.Width, (int)view.Bounds.Height);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(SKColors.Transparent);
        DrawingContextHelper.RenderAsync(canvas, view).GetAwaiter().GetResult();
        return frame;
    }

    private static TerminalPaddingFill Inset(TerminalView view, double left = 5, double top = 5)
    {
        var width = Math.Floor(view.CharWidth * view.Terminal.Cols);
        var height = Math.Floor(view.CharHeight * view.Terminal.Rows);
        return new(new Rect(left, top, width - left - 5, height - top - 5), new Rect(0, 0, width, height), true);
    }

    [AvaloniaTest]
    public void Scrolling_and_clearing_scrollback_during_translucent_paints_recovers() => Hosted(view =>
    {
        view.Background = new SolidColorBrush(Colors.Black, .5);
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true };
        var terminal = view.Terminal;
        var scroll = "\x1b]66;s=2; \x1b\\" + string.Concat(Enumerable.Repeat(Red + " " + Reset + "\r\n", terminal.Rows + 10));
        terminal.Write(scroll);
        Assert.That(terminal.Buffer.ViewportY, Is.Positive);
        using var stop = new CancellationTokenSource();
        var clears = 0;
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                terminal.Write("\x1b[3J");
                Interlocked.Increment(ref clears);
                terminal.Write(scroll);
                Thread.Yield();
            }
        });
        try
        {
            for (int i = 0; i < 100; i++)
                _ = Frame(view).ToArray();
        }
        finally { stop.Cancel(); writer.GetAwaiter().GetResult(); }
        Assert.That(clears, Is.Positive);
        terminal.Write("\x1b[3J\x1b[2J\x1b[H" + Red + " " + Reset);
        using var stable = Paint(view);
        Assert.That(stable.GetPixel(3, 3).Red, Is.EqualTo(255));
    });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Inset_clip_meets_the_visible_edge_without_alpha_overlap(bool wholeCell) => Hosted(view =>
    {
        view.Background = new SolidColorBrush(Colors.Black, .5);
        var fill = Inset(view, 5 + (wholeCell ? view.CharWidth : 0), 5 + (wholeCell ? view.CharHeight : 0));
        view.CellColors = new() { PaddingFill = fill, ApplyBackgroundOpacityToCells = true };
        var x = wholeCell ? 2 : 1;
        var rows = view.Terminal.Rows;
        var cols = view.Terminal.Cols;
        view.Terminal.Write($"{Red}\x1b[{x};{x}H \x1b[{rows};{cols}H {Reset}");
        using var frame = Paint(view);
        foreach (var (px, py) in new[] { (1,1), (1,(int)fill.InnerClip.Top+2), ((int)fill.InnerClip.Left+2,1),
            ((int)fill.InnerClip.Left+2,(int)fill.InnerClip.Top+2),
            ((int)fill.OuterBounds.Right-2, (int)fill.OuterBounds.Bottom-2) })
        {
            var pixel = frame.GetPixel(px, py);
            Assert.That(pixel.Alpha, Is.EqualTo(128).Within(1), $"at {px},{py}");
            Assert.That(pixel.Red, Is.EqualTo(255), $"at {px},{py}");
        }
    });

    [AvaloniaTest]
    public void Translucent_inverse_gradient_has_the_same_surface_at_the_edge() => Hosted(view =>
    {
        view.Background = Brushes.Blue;
        view.Foreground = new LinearGradientBrush
        {
            Opacity = .5, GradientStops = new() { new GradientStop(Colors.Red, 0), new GradientStop(Colors.Red, 1) }
        };
        view.CellColors = new() { PaddingFill = Inset(view) };
        view.Terminal.Write("\x1b[7m " + Reset);
        using var frame = Paint(view);
        var cell = frame.GetPixel(7, 7);
        Assert.That(cell.Alpha, Is.EqualTo(255));
        Assert.That(cell.Red, Is.EqualTo(128).Within(1));
        Assert.That(frame.GetPixel(1, 1), Is.EqualTo(cell));
    });

    [AvaloniaTest]
    public void Lower_row_selection_is_visible_on_a_two_row_sized_background() => Hosted(view =>
    {
        view.CellColors = new() { Selection = new(Background: Colors.Lime) };
        view.Terminal.Write(Red + "\x1b]66;s=2; \x1b\\" + Reset);
        Assert.That(view.Terminal.Buffer.GetLine(0)!.HasSizedRuns, Is.True);
        Select(view, 0, 1);
        using var frame = Paint(view);
        Assert.That(frame.GetPixel(4, 4), Is.EqualTo(SKColors.Red));
        Assert.That(frame.GetPixel(4, (int)view.CharHeight + 4), Is.EqualTo(SKColors.Lime));
        view.Terminal.Selection.ClearSelection();
        using var clear = Paint(view);
        Assert.That(clear.GetPixel(4, (int)view.CharHeight + 4), Is.EqualTo(SKColors.Red));
    });

    [AvaloniaTest]
    public void Lower_sized_slice_applies_highlight_alpha_once_and_leaves_padding_unselected() => Hosted(view =>
    {
        view.Background = Brushes.Transparent;
        view.CellColors = new() { Selection = new(Background: Color.FromArgb(128, 0, 255, 0)),
            PaddingFill = Inset(view) };
        view.Terminal.Write("\x1b]66;s=2; \x1b\\");
        Select(view, 0, 1);
        using var frame = Paint(view);
        int y = (int)view.CharHeight + 4;
        Assert.That(frame.GetPixel(7, y).Alpha, Is.EqualTo(128).Within(1));
        Assert.That(frame.GetPixel(2, y).Alpha, Is.Zero);
    });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Block_cursor_geometry_tracks_the_published_row(bool doubled) => Hosted(view =>
    {
        view.AttachConnection(new CancellablePushConnection());
        view.CursorStyle = CursorStyle.Block;
        view.CursorColor = Colors.Magenta;
        view.Focus();
        Rect Cursor() => Frame(view).Select(d => d.Item).OfType<GeometryDrawing>()
            .Single(g => g.Brush is ISolidColorBrush b && b.Color == Colors.Magenta).Geometry!.Bounds;
        view.Terminal.Write("\x1b[?2026hAB\r\x1b[?2026l");
        var first = Cursor();
        view.Terminal.Write("\x1b[?2026h" + (doubled ? "\x1b#6A" : "界") + "\r");
        Assert.That(Cursor(), Is.EqualTo(first));
        view.Terminal.Write("\x1b[?2026l");
        Assert.That(Cursor().Width, Is.EqualTo(2 * first.Width).Within(1));
    });

    [AvaloniaTest]
    public void Transient_selection_reuses_both_highlighted_and_original_layouts() => WithInter(view =>
    {
        view.CellColors = new() { Selection = new(Colors.Red, Colors.Blue) };
        view.Terminal.Write("sample");
        var line = view.Terminal.Buffer.GetLine(0)!;
        _ = Frame(view).ToArray();
        var original = (List<TerminalView.CachedTextRun>)line.Cache!;
        Select(view, 0);
        var selected = SelectedRuns();
        Assert.That(selected[0].Glyphs, Is.Not.Null);
        Assert.That(SelectedRuns()[0].Glyphs, Is.SameAs(selected[0].Glyphs));
        Assert.That(line.Cache, Is.SameAs(original));
        Select(view, 2);
        Assert.That(SelectedRuns(), Is.Not.SameAs(selected));
        view.Terminal.Selection.ClearSelection();
        _ = Frame(view).ToArray();
        Assert.That(line.Cache, Is.SameAs(original));

        // DrawingGroup can materialize fresh drawings even for the same
        // layout. Check the shaped glyphs in the renderer's cache directly.
        List<TerminalView.CachedTextRun> SelectedRuns()
        {
            Assert.That(Frame(view).Any(d => d.Item is GlyphRunDrawing
                { Foreground: ISolidColorBrush { Color: var color } } && color == Colors.Red), Is.True);
            var rows = (Array)typeof(TerminalView).GetField("_highlightedRows",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
            var entry = rows.GetValue(0)!;
            return (List<TerminalView.CachedTextRun>)entry.GetType().GetProperty("Runs")!.GetValue(entry)!;
        }
    });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Captured_drag_scrolls_at_the_visible_rows(bool bottom) => Hosted(view =>
    {
        view.AttachConnection(new CancellablePushConnection());
        view.Terminal.Write(string.Concat(Enumerable.Repeat("abcdefghijk\r\n", view.Terminal.Rows + 16)));
        Dispatcher.UIThread.RunJobs();
        view.ViewportY = 5;
        Dispatcher.UIThread.RunJobs();
        int start = view.Terminal.Buffer.ViewportY;
        Assert.That(start, Is.EqualTo(5));
        double h = view.CharHeight, w = view.CharWidth;
        var outer = new Rect(view.Bounds.Size);
        var inner = new Rect(w + 1, h + 1, 7 * w, 4 * h - 2);
        view.CellColors = new() { PaddingFill = new(inner, outer, true) };
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        view.RaiseEvent(new PointerPressedEventArgs(view, pointer, view, new Point(4 * w, 3 * h), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None) { RoutedEvent = InputElement.PointerPressedEvent });
        view.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, view, pointer, view,
            bottom ? new Point(10 * w, 6 * h) : new Point(1, 1), 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
        Assert.That(view.Terminal.Selection.TryGetSelection(out var range), Is.True);
        Assert.That(range.TryGetRowSpan(start + (bottom ? 4 : 1), view.Terminal.Cols, out var left, out var right), Is.True);
        Assert.That(bottom ? right : left, Is.EqualTo(bottom ? 8 : 1));
        Assert.That(range.TryGetRowSpan(start + (bottom ? 5 : 0), view.Terminal.Cols, out _, out _), Is.False);
        Assert.That(view.ViewportY, Is.EqualTo(start + (bottom ? 1 : -1)));
    });

    [AvaloniaTest]
    public void Busy_writer_does_not_double_the_lower_sized_background() => Hosted(view =>
    {
        view.Background = new SolidColorBrush(Colors.Black, .5);
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true };
        view.Terminal.Write(Red + "\x1b]66;s=2; \x1b\\" + Reset);
        var gate = typeof(TerminalView).GetField("_terminalLock",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            lock (gate)
            {
                ready.Set();
                return release.Wait(TimeSpan.FromSeconds(5));
            }
        });
        try
        {
            Assert.That(ready.Wait(TimeSpan.FromSeconds(5)), Is.True);
            using var frame = Paint(view);
            var top = frame.GetPixel(3, 3);
            Assert.That(top.Alpha, Is.EqualTo(128).Within(1));
            Assert.That(frame.GetPixel(3, (int)view.CharHeight + 3), Is.EqualTo(top));
        }
        finally
        {
            release.Set();
            Assert.That(writer.GetAwaiter().GetResult(), Is.True, "render waited on the writer");
        }
    });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Tall_block_ends_on_the_snapped_final_boundary(bool selected) => Hosted(view =>
    {
        view.CellHeightAdjustment = CellSizeAdjustment.Pixels(10.4 - view.CharHeight);
        view.UpdateLayout();
        Assert.That(view.CharHeight, Is.EqualTo(10.4).Within(.001));
        view.Background = new SolidColorBrush(Colors.Black, .5);
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true, Selection = new(Background: Colors.Lime) };
        view.Terminal.Write(Red + "\x1b]66;s=2; \x1b\\" + Reset);
        if (selected)
            Select(view, 0, 1);
        using var frame = Paint(view);
        Assert.That(frame.GetPixel(3, 20), Is.EqualTo(frame.GetPixel(3, 19)));
        Assert.That(frame.GetPixel(3, 20).Alpha, Is.EqualTo(selected ? 255 : 128).Within(1));
        Assert.That(frame.GetPixel(3, 21).Red, Is.Zero);
    });

    [AvaloniaTest]
    public void Joined_legacy_cells_take_selection_from_the_later_component() => Hosted(view =>
    {
        view.CellColors = new() { Selection = new(Colors.Red, Colors.Lime) };
        // Current emulators pack the whole sequence. Exercise the renderer's
        // compatibility path with the earlier two-component representation.
        var line = view.Terminal.Buffer.GetLine(0)!;
        var attrs = line[0].Attributes;
        line[0] = new XTerm.Buffer.BufferCell("\U0001F468\u200D", 2, attrs);
        line[2] = new XTerm.Buffer.BufferCell("\U0001F469", 2, attrs);
        Select(view, 2);
        var fill = Frame(view).Select(d => d.Item).OfType<GeometryDrawing>()
            .Single(g => g.Brush is ISolidColorBrush brush && brush.Color == Colors.Lime);
        Assert.That(fill.Geometry!.Bounds.Contains(new Point(2.5 * view.CharWidth, 2)), Is.True);
        Assert.That(fill.Geometry.Bounds.Right, Is.EqualTo(4 * view.CharWidth).Within(1));
    });

    [AvaloniaTest]
    public void Synchronized_move_publishes_ligature_split_and_cursor_together() => WithInter(view =>
    {
        view.AttachConnection(new CancellablePushConnection());
        view.CursorBlink = false;
        view.CursorStyle = CursorStyle.Bar;
        view.CursorColor = Colors.Magenta;
        view.FontFeatures = new() { FontFeature.Parse("dlig"), FontFeature.Parse("zero[99:]") };
        view.FontOptions = new() { BreakAtCursor = true };
        view.Focus();
        view.Terminal.Write("\x1b[?2026h!?x\x1b[?2026l");
        var before = Capture();
        Assert.That(before.Runs, Is.EqualTo("!?x"));
        view.Terminal.Write("\x1b[?2026h\r");
        Assert.That(Capture(), Is.EqualTo(before));
        view.Terminal.Write("\x1b[?2026l");
        var after = Capture();
        Assert.That(after.Runs, Is.EqualTo("!|?x"));
        Assert.That(after.X, Is.LessThan(before.X));

        (string Runs, double X) Capture()
        {
            var items = Frame(view).Select(d => d.Item).ToArray();
            var caret = items.OfType<GeometryDrawing>().Single(g =>
                g.Brush is ISolidColorBrush brush && brush.Color == Colors.Magenta);
            return (string.Join("|", items.OfType<GlyphRunDrawing>()
                .Select(g => g.GlyphRun!.Characters.ToString().TrimEnd()).Where(t => t.Length > 0)),
                caret.Geometry!.Bounds.X);
        }
    });

    [AvaloniaTest]
    public void Search_overlay_excludes_the_published_wide_selection() => Hosted(view =>
    {
        view.CellColors = new() { Selection = new(Background: Colors.Lime) };
        view.SearchHighlightBrush = view.SearchCurrentBrush = Brushes.Magenta;
        view.Terminal.Write("\x1b[?2026h界\x1b[?2026l");
        Assert.That(view.FindInBuffer("界"), Is.EqualTo(1));
        Select(view, 1);
        view.Terminal.Write("\x1b[?2026h\rab");
        bool HasFill(Color color) => Frame(view).Select(d => d.Item).OfType<GeometryDrawing>()
            .Any(g => g.Brush is ISolidColorBrush b && b.Color == color);
        Assert.That(HasFill(Colors.Lime), Is.True);
        Assert.That(HasFill(Colors.Magenta), Is.False);
        view.Terminal.Selection.ClearSelection();
        Assert.That(HasFill(Colors.Magenta), Is.True, "the same hit is still present in the pinned frame");
        view.Terminal.Write("\x1b[?2026l");
    });

    [AvaloniaTest]
    [TestCase("selection")]
    [TestCase("mixed")]
    [TestCase("edge")]
    [TestCase("doubled")]
    [TestCase("leading-half")]
    [TestCase("trailing-half")]
    public void Kitty_backdrop_composites_between_cell_fills_and_highlights(string kind) => Hosted(view =>
    {
        // Scope the bitmap upload to Skia. The default headless bitmap cannot
        // be drawn into the Skia canvas used for the pixel assertions.
        // EnterScope is available at runtime but hidden in the reference assembly.
        var enter = typeof(AvaloniaLocator).GetMethod("EnterScope",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        using var scope = (IDisposable)enter!.Invoke(null, null)!;
        SkiaPlatform.Initialize();
        view.Background = new SolidColorBrush(Colors.Black, .5);
        view.CellColors = new() { ApplyBackgroundOpacityToCells = true, PaddingFill = Inset(view),
            Selection = new(Background: Colors.Lime) };
        view.Terminal.Options.CellWidthPixels = 2;
        view.Terminal.Options.CellHeightPixels = 3;
        if (kind == "doubled")
            view.Terminal.Write("\x1b#6");
        bool half = kind is "leading-half" or "trailing-half";
        if (half)
            view.Terminal.Write(Red + "\u3000" + Reset + (kind == "leading-half" ? "\r" : "\x1b[2G"));
        else
            view.Terminal.Write((kind == "mixed" ? " " + Red + " " : Red + "  ") + Reset + "\r");
        var data = new byte[4 * 3 * 4];
        if (kind == "selection")
            Array.Fill(data, (byte)255);
        var pixels = Convert.ToBase64String(data);
        var columns = half ? ",c=1,r=1" : "";
        view.Terminal.Write($"\x1b_Ga=t,i=1,f=32,s=4,v=3,q=2;{pixels}\x1b\\\x1b_Ga=p,i=1,z=-1,C=1,q=2{columns}\x1b\\");
        Assert.That(view.Terminal.Buffer.GetLine(0)!.HasImages, Is.True);
        using var before = Paint(view);
        if (half)
        {
            var line = view.Terminal.Buffer.GetLine(0)!;
            Assert.That(line.GetWidth(0), Is.EqualTo(2));
            Assert.That(line.Placements.Single().Cols, Is.EqualTo(1));
            Assert.That(line.Placements.Single().Column, Is.EqualTo(kind == "leading-half" ? 0 : 1));
            foreach (int x in new[] { 8, (int)view.CharWidth + 8 })
            {
                var pixel = before.GetPixel(x, 8);
                Assert.That(pixel.Alpha, Is.EqualTo(128).Within(1));
                Assert.That(pixel.Red, Is.EqualTo(255));
                Assert.That(before.GetPixel(x, 2), Is.EqualTo(pixel));
            }
        }
        else if (kind == "selection")
        {
            Assert.That(before.GetPixel(8, 8), Is.EqualTo(SKColors.White));
            Select(view, 0);
            using var selected = Paint(view);
            Assert.That(selected.GetPixel(8, 8), Is.EqualTo(SKColors.Lime));
            Assert.That(selected.GetPixel((int)view.CharWidth + 8, 8), Is.EqualTo(SKColors.White));
        }
        else
        {
            int x = kind == "mixed" ? (int)view.CharWidth + 8 : 8;
            var cell = before.GetPixel(x, 8);
            Assert.That(cell.Alpha, Is.EqualTo(128).Within(1));
            Assert.That(cell.Red, Is.EqualTo(255));
            Assert.That(before.GetPixel(x, 2), Is.EqualTo(cell));
            if (kind is "edge" or "doubled")
                Assert.That(before.GetPixel(1, 1), Is.EqualTo(cell));
        }
    });

    [AvaloniaTest]
    public void A_sixel_meets_the_cells_beside_it_without_a_line() => Hosted(view =>
    {
        var enter = typeof(AvaloniaLocator).GetMethod("EnterScope",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        using var scope = (IDisposable)enter!.Invoke(null, null)!;
        SkiaPlatform.Initialize();
        view.Background = Brushes.Black;
        view.Terminal.Options.CellWidthPixels = 2;
        view.Terminal.Options.CellHeightPixels = 3;

        // Blue cells either side of a gap, and a blue Sixel two cells wide in the gap.
        const string blue = "\x1b[48;2;0;0;255m";
        view.Terminal.Write($"{blue}   {Reset}\x1b[6G{blue}   {Reset}\x1b[4G\x1bP0;1;0q#0;2;0;0;100#0!4~\x1b\\");
        Assert.That(view.Terminal.Buffer.GetLine(0)!.Sixel!.HasPixelsAt(3), Is.True);

        using var frame = Paint(view);
        for (int x = 1; x < (int)(8 * view.CharWidth) - 1; x++)
            Assert.That(frame.GetPixel(x, 8), Is.EqualTo(SKColors.Blue), $"x={x}, cell width {view.CharWidth}");
    });
}
