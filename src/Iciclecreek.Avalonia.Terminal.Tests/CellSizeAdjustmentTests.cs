using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// <see cref="TerminalView.CellWidthAdjustment"/> and <see cref="TerminalView.CellHeightAdjustment"/>:
/// Ghostty's <c>adjust-cell-width</c> and <c>adjust-cell-height</c>.
/// </summary>
/// <remarks>
/// <para>What the adjusted cell must drive is asserted by structure: the cell the view reports, the grid
/// it lays out, and where a frame draws its glyphs and block cells, read back from a recorded frame.</para>
/// <para>The headless font's cell is FontSize wide, so a size of 20 gives a whole-pixel cell that a
/// percentage changes to another whole number, and the snapped edges are exact.</para>
/// </remarks>
[TestFixture]
public class CellSizeAdjustmentTests
{
    private const string Esc = "\u001b";

    // ---------------------------------------------------------------- the value

    [TestCase("-1", -1.0, false)]
    [TestCase("2", 2.0, false)]
    [TestCase("2.5", 2.5, false)]
    [TestCase("-3%", -3.0, true)]
    [TestCase("20%", 20.0, true)]
    [TestCase(" -7.5 % ", -7.5, true)]
    public void Parse_reads_pixels_and_percentages(string text, double amount, bool percent)
    {
        Assert.That(CellSizeAdjustment.TryParse(text, out var value), Is.True);
        Assert.That(value, Is.EqualTo(new CellSizeAdjustment(amount, percent)));
        Assert.That(CellSizeAdjustment.Parse(text), Is.EqualTo(value));
    }

    [TestCase("")]
    [TestCase("   ")]
    public void An_empty_value_is_no_adjustment(string text)
    {
        Assert.That(CellSizeAdjustment.TryParse(text, out var value), Is.True);
        Assert.That(value.IsNone, Is.True);
    }

    [TestCase("abc")]
    [TestCase("%")]
    [TestCase("1px")]
    [TestCase("1,5")]
    [TestCase("--1")]
    public void Parse_refuses_anything_else(string text)
    {
        Assert.That(CellSizeAdjustment.TryParse(text, out _), Is.False);
        Assert.Throws<FormatException>(() => CellSizeAdjustment.Parse(text));
    }

    [Test]
    public void Apply_adds_pixels_or_a_share_of_the_fonts_cell()
    {
        Assert.That(CellSizeAdjustment.Pixels(-1).Apply(20), Is.EqualTo(19));
        Assert.That(CellSizeAdjustment.Pixels(3).Apply(20), Is.EqualTo(23));
        Assert.That(CellSizeAdjustment.Percent(-3).Apply(20), Is.EqualTo(19.4).Within(1e-12));
        Assert.That(CellSizeAdjustment.Percent(20).Apply(20), Is.EqualTo(24).Within(1e-12));
        Assert.That(CellSizeAdjustment.None.Apply(20), Is.EqualTo(20));
    }

    [Test]
    public void A_cell_is_never_made_smaller_than_a_pixel()
    {
        Assert.That(CellSizeAdjustment.Pixels(-50).Apply(20), Is.EqualTo(CellSizeAdjustment.MinimumCellSize));
        Assert.That(CellSizeAdjustment.Percent(-100).Apply(20), Is.EqualTo(CellSizeAdjustment.MinimumCellSize));
    }

    [Test]
    public void A_font_that_measured_nothing_stays_unmeasured()
    {
        // The view's "no metrics yet" checks are `<= 0`; a minimum of one pixel must not defeat them.
        Assert.That(CellSizeAdjustment.Pixels(5).Apply(0), Is.EqualTo(0));
    }

    // ---------------------------------------------------------------- the cell and the grid

    private static (TerminalControl control, TerminalView view, Window window) Realised(double fontSize = 20)
    {
        var control = new TerminalControl { Process = "", FontSize = fontSize };
        var window = TerminalHost.Show(control);
        window.UpdateLayout();
        return (control, control.View(), window);
    }

    [AvaloniaTest]
    public void The_cell_is_the_fonts_changed_by_the_adjustment()
    {
        var (control, view, window) = Realised();
        try
        {
            var (fontWidth, fontHeight) = (view.CharWidth, view.CharHeight);
            Assume.That(fontWidth, Is.GreaterThan(0));
            Assume.That(fontHeight, Is.GreaterThan(2));

            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-10);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(-2);
            window.UpdateLayout();

            Assert.That(view.CellWidthAdjustment, Is.EqualTo(CellSizeAdjustment.Percent(-10)), "template-bound through the control");
            Assert.That(view.CharWidth, Is.EqualTo(fontWidth * 0.9).Within(1e-9));
            Assert.That(view.CharHeight, Is.EqualTo(fontHeight - 2).Within(1e-9));

            control.CellWidthAdjustment = CellSizeAdjustment.None;
            control.CellHeightAdjustment = CellSizeAdjustment.None;
            window.UpdateLayout();

            Assert.That((view.CharWidth, view.CharHeight), Is.EqualTo((fontWidth, fontHeight)),
                "clearing the adjustment gives the font's cell back");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Changing_an_adjustment_regrids_the_terminal()
    {
        var (control, view, window) = Realised();
        try
        {
            var (cols, rows) = (view.Terminal.Cols, view.Terminal.Rows);

            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-20);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(4);
            window.UpdateLayout();

            var bounds = view.Bounds;
            Assert.That(view.Terminal.Cols, Is.EqualTo((int)(bounds.Width / view.CharWidth)),
                "columns are the view's width over the ADJUSTED cell");
            Assert.That(view.Terminal.Rows, Is.EqualTo((int)(bounds.Height / view.CharHeight)),
                "rows are the view's height over the ADJUSTED row");
            Assert.That(view.Terminal.Cols, Is.GreaterThan(cols), "narrower cells fit more columns");
            Assert.That(view.Terminal.Rows, Is.LessThan(rows), "taller rows fit fewer of them");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_emulator_is_told_the_adjusted_cell_in_pixels()
    {
        var (control, view, window) = Realised();
        try
        {
            control.CellWidthAdjustment = CellSizeAdjustment.Pixels(-4);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(6);
            window.UpdateLayout();

            Assert.That(view.Terminal.Options.CellWidthPixels, Is.EqualTo((int)Math.Round(view.CharWidth)));
            Assert.That(view.Terminal.Options.CellHeightPixels, Is.EqualTo((int)Math.Round(view.CharHeight)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_TerminalWindow_passes_the_adjustments_to_its_view()
    {
        var window = new TerminalWindow { Process = "" }.Realise();
        try
        {
            window.CellWidthAdjustment = CellSizeAdjustment.Percent(-3);
            window.CellHeightAdjustment = CellSizeAdjustment.Pixels(-1);
            window.UpdateLayout();

            var view = window.Control().View();
            Assert.That(view.CellWidthAdjustment, Is.EqualTo(CellSizeAdjustment.Percent(-3)));
            Assert.That(view.CellHeightAdjustment, Is.EqualTo(CellSizeAdjustment.Pixels(-1)));
        }
        finally { window.Close(); }
    }

    // ---------------------------------------------------------------- where a frame draws

    /// <summary>
    /// The headless font maps nothing, so without the probe every cell is a fallback run of its own;
    /// with it, a line is one run, as with a real font. Set inside the test body, on the UI thread: a
    /// [SetUp] runs before the headless platform exists, and touching TerminalView there fails its
    /// type initializer for the rest of the run.
    /// </summary>
    private static void WithProbe(Action body)
    {
        TerminalView.PrimaryGlyphProbe = _ => true;
        try { body(); }
        finally { TerminalView.PrimaryGlyphProbe = null; }
    }

    private sealed record Frame(List<Point> Glyphs, List<Rect> Fills);

    /// <summary>Every glyph's origin (x, baseline y) and every filled rectangle, through the transforms around them.</summary>
    private static Frame Record(TerminalView view)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
            view.Render(context);

        var frame = new Frame([], []);
        Collect(group, Matrix.Identity, frame);
        frame.Glyphs.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return frame;
    }

    private static void Collect(DrawingGroup group, Matrix parent, Frame frame)
    {
        var matrix = group.Transform is { } transform ? transform.Value * parent : parent;
        foreach (var child in group.Children)
        {
            switch (child)
            {
                case DrawingGroup inner:
                    Collect(inner, matrix, frame);
                    break;
                case GlyphRunDrawing { GlyphRun: { } run }:
                    var x = run.BaselineOrigin.X;
                    foreach (var info in run.GlyphInfos)
                    {
                        frame.Glyphs.Add(matrix.Transform(new Point(x + info.GlyphOffset.X, run.BaselineOrigin.Y)));
                        x += info.GlyphAdvance;
                    }
                    break;
                case GeometryDrawing { Brush: not null, Geometry: { } geometry }:
                    frame.Fills.Add(geometry.Bounds.TransformToAABB(matrix));
                    break;
            }
        }
    }

    private static List<TerminalView.CachedTextRun> TopRowRuns(TerminalView view) =>
        (List<TerminalView.CachedTextRun>)view.Terminal.Buffer.Lines[view.Terminal.Buffer.ViewportY]!.Cache!;

    /// <summary>
    /// The FormattedText branch -- the one ligature, decorated and cluster runs take, and the only one
    /// the headless platform reaches by itself. The shaper lays the run out at the font's advance; the
    /// run must still put each glyph on its own adjusted column, not drift a fraction per cell.
    /// </summary>
    [AvaloniaTest]
    public void A_shaped_run_puts_every_glyph_on_its_column_in_a_narrower_cell() => WithProbe(() => ShapedRunOnColumns(-10));

    [AvaloniaTest]
    public void A_shaped_run_puts_every_glyph_on_its_column_in_a_wider_cell() => WithProbe(() => ShapedRunOnColumns(15));

    private static void ShapedRunOnColumns(double percent)
    {
        var (control, view, window) = Realised();
        try
        {
            view.Terminal.Write("abcdefgh");
            var before = Record(view).Glyphs;

            control.CellWidthAdjustment = CellSizeAdjustment.Percent(percent);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(4);
            window.UpdateLayout();
            var after = Record(view).Glyphs;

            Assume.That(TopRowRuns(view).Any(r => r.Text is not null), Is.True,
                "the row was not drawn through FormattedText, which is the branch this test covers");

            var row = after.Where(g => g.Y == after[0].Y).ToList();
            Assert.That(row, Has.Count.EqualTo(view.Terminal.Cols), "one glyph per cell, the trailing blanks included");
            for (var col = 0; col < 8; col++)
                Assert.That(row[col].X, Is.EqualTo(col * view.CharWidth).Within(1e-6), $"column {col}");

            Assert.That(after[0].Y, Is.EqualTo(before[0].Y + 2).Within(1e-6),
                "four pixels more row puts the text two pixels lower: centred vertically, as Ghostty documents");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The glyph-run branch, the one ordinary text takes in production. The headless platform never
    /// builds a glyph run (its font maps nothing), so one is put in the line's cache by hand, the list a
    /// frame replays -- as <see cref="RunSplitGlyphPositionTests"/> does.
    /// </summary>
    [AvaloniaTest]
    public void A_glyph_run_is_centred_in_a_wider_cell() => WithProbe(() => GlyphRunInCell(20, centred: true));

    /// <summary>Left at the cell's left edge, overhanging the next cell, as Ghostty's renderers leave it.</summary>
    [AvaloniaTest]
    public void A_glyph_run_keeps_its_left_edge_in_a_narrower_cell() => WithProbe(() => GlyphRunInCell(-10, centred: false));

    private static void GlyphRunInCell(double percent, bool centred)
    {
        var (control, view, window) = Realised();
        try
        {
            var fontWidth = view.CharWidth;
            control.CellWidthAdjustment = CellSizeAdjustment.Percent(percent);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(-2);
            window.UpdateLayout();

            view.Terminal.Write($"ab{Esc}[7mc{Esc}[0m");
            Record(view);

            var runs = TopRowRuns(view);
            var index = runs.FindIndex(r => r.StartX == 2 && r.Text is not null);
            Assert.That(index, Is.GreaterThanOrEqualTo(0), "the inverse cell is not a run of its own at column 2");

            const double baseline = 15.25;
            var glyphs = new GlyphRun(new Typeface(view.FontFamily).GlyphTypeface, view.FontSize, "c".AsMemory(),
                                      new[] { new GlyphInfo(1, 0, view.CharWidth) }, baselineOrigin: new Point(0, baseline));
            var run = runs[index] with { Text = null, Glyphs = glyphs };
            runs[index] = run;

            var drawn = Record(view).Glyphs;
            Assert.That(TopRowRuns(view)[index], Is.SameAs(run),
                "the frame rebuilt the line, so it said nothing about the glyph branch");

            var c = drawn.Single(g => g.Y == baseline - 1);
            var offset = centred ? (view.CharWidth - fontWidth) / 2 : 0;
            Assert.That(c.X, Is.EqualTo(2 * view.CharWidth + offset).Within(1e-6),
                centred ? "centred in the wider cell" : "at the narrower cell's left edge");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Block and box-drawing cells are filled from the cell, not the font, so adjacent ones still meet
    /// edge to edge in an adjusted cell -- the joins a box or a picture is made of.
    /// </summary>
    [AvaloniaTest]
    public void Block_cells_fill_the_adjusted_cell_and_still_join()
    {
        var (control, view, window) = Realised();
        try
        {
            // The headless font's row is fractional; three pixels more, plus whatever lands it on a whole
            // pixel, so the snapped edges are exact.
            var fontHeight = view.CharHeight;
            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-10);
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(Math.Ceiling(fontHeight) - fontHeight + 3);
            window.UpdateLayout();

            view.Terminal.Write("██\r\n█");   // two full blocks, and one under the first
            var fills = Record(view).Fills;

            var w = view.CharWidth;
            var h = view.CharHeight;
            Assert.That(w, Is.EqualTo(18).Within(1e-9), "a 20-pixel cell narrowed by 10%");
            Assert.That(h, Is.EqualTo(Math.Ceiling(fontHeight) + 3).Within(1e-9));

            // Edges are snapped to device pixels; at the headless platform's scale of 1 that is rounding.
            (w, h) = (Math.Round(w), Math.Round(h));
            Assert.That(fills, Does.Contain(new Rect(0, 0, w, h)), "the first block fills its whole adjusted cell");
            Assert.That(fills, Does.Contain(new Rect(w, 0, w, h)), "the second starts where the first ends");
            Assert.That(fills, Does.Contain(new Rect(0, h, w, h)), "and the one below starts where the row above ends");
        }
        finally { window.Close(); }
    }

    // ---------------------------------------------------------------- paint order and overlays

    /// <summary>One drawing of a frame, in the order it was issued: a fill or a glyph run.</summary>
    private sealed record Drawn(bool IsGlyph, Rect Bounds, IBrush? Brush, double ScaleX);

    private static List<Drawn> InOrder(TerminalView view)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
            view.Render(context);

        var drawn = new List<Drawn>();
        Walk(group, Matrix.Identity, drawn);
        return drawn;

        static void Walk(DrawingGroup group, Matrix parent, List<Drawn> drawn)
        {
            var matrix = group.Transform is { } transform ? transform.Value * parent : parent;
            foreach (var child in group.Children)
            {
                switch (child)
                {
                    case DrawingGroup inner:
                        Walk(inner, matrix, drawn);
                        break;
                    case GlyphRunDrawing { GlyphRun: { } run }:
                        var origin = matrix.Transform(run.BaselineOrigin);
                        drawn.Add(new Drawn(true, new Rect(origin, new Size(0, 0)), null, matrix.M11));
                        break;
                    case GeometryDrawing { Brush: { } brush, Geometry: { } geometry }:
                        drawn.Add(new Drawn(false, geometry.Bounds.TransformToAABB(matrix), brush, matrix.M11));
                        break;
                }
            }
        }
    }

    private static bool IsRed(IBrush? brush) =>
        brush is ISolidColorBrush { Color: var c } && c.R > 150 && c.G < 100 && c.B < 100;

    /// <summary>
    /// A shortened row leaves the font taller than the row, so a glyph reaches into the next one; that
    /// row's background must not be painted over it. Every row's backgrounds go down before any text.
    /// </summary>
    [AvaloniaTest]
    public void Every_rows_background_is_painted_before_any_text()
    {
        var (control, view, window) = Realised();
        try
        {
            control.CellHeightAdjustment = CellSizeAdjustment.Pixels(-4);
            window.UpdateLayout();

            view.Terminal.Write($"g\r\n{Esc}[41m    {Esc}[0m");   // text on row 0, a red background on row 1
            var drawn = InOrder(view);

            var lastRedFill = drawn.FindLastIndex(d => !d.IsGlyph && IsRed(d.Brush));
            var firstGlyph = drawn.FindIndex(d => d.IsGlyph);
            Assert.That(lastRedFill, Is.GreaterThanOrEqualTo(0), "row 1 painted no red background");
            Assert.That(firstGlyph, Is.GreaterThanOrEqualTo(0), "row 0 drew no glyph");
            Assert.That(lastRedFill, Is.LessThan(firstGlyph),
                "row 1's background was painted after row 0's text, so it could erase the glyph's overhang");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Changing_an_adjustment_drops_the_status_rows_cached_runs()
    {
        var (control, view, window) = Realised();
        try
        {
            var scratch = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 80, Rows = 2, Scrollback = 0 });
            scratch.Write("ready");
            view.SetStatusLine(scratch.Buffer.GetLine(0));
            window.UpdateLayout();
            InOrder(view);

            var status = (XTerm.Buffer.BufferLine)typeof(TerminalView)
                .GetField("_statusLine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            Assert.That(status.Cache, Is.Not.Null, "sanity: the frame cached the status row's runs");

            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-10);
            window.UpdateLayout();

            Assert.That(status.Cache, Is.Null,
                "the status row would replay runs built for the old cell while the grid uses the new one");
        }
        finally { window.Close(); }
    }

    /// <summary>OSC 66 text is shaped text too: fitted to the adjusted grid, not drawn at the font's width and clipped.</summary>
    [AvaloniaTest]
    public void Sized_text_is_stretched_onto_the_adjusted_grid()
    {
        var (control, view, window) = Realised();
        try
        {
            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-20);
            window.UpdateLayout();

            view.Terminal.Write($"{Esc}]66;s=2;H{Esc}\\");
            var glyphs = InOrder(view).Where(d => d.IsGlyph).ToList();

            Assert.That(glyphs, Is.Not.Empty, "the sized block drew no glyph");
            Assert.That(glyphs.Select(g => g.ScaleX), Has.Some.EqualTo(2 * 0.8).Within(1e-9),
                "twice the size, times adjusted cell over font cell");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The focused block cursor redraws its cell's glyph. Over shaped text (an underlined cell) the row
    /// drew it stretched onto the adjusted grid, so the cursor must too, or the glyph changes size under it.
    /// </summary>
    [AvaloniaTest]
    public void The_block_cursor_redraws_shaped_text_as_the_row_drew_it()
    {
        var (control, view, window) = Realised();
        try
        {
            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-20);
            control.CursorStyle = XTerm.Common.CursorStyle.Block;
            control.CursorBlink = false;
            window.UpdateLayout();
            view.AttachConnection(new RecordingConnection());   // the cursor is drawn only for a live session
            view.Focus();
            Assume.That(view.IsLive, Is.True, "the cursor is only drawn for a live session");
            Assume.That(view.IsFocused, Is.True, "the cursor glyph is only redrawn when focused");

            view.Terminal.Write($"{Esc}[4mx{Esc}[0m{Esc}[1;1H");   // underlined: drawn through FormattedText
            var glyphs = InOrder(view).Where(d => d.IsGlyph).ToList();
            Assume.That(TopRowRuns(view).Any(r => r.StartX == 0 && r.Text is not null), Is.True,
                "the underlined cell was not drawn through FormattedText, which is the branch this test covers");
            var atCursor = glyphs.Where(d => d.Bounds.X < view.CharWidth / 2).ToList();

            Assert.That(atCursor, Has.Count.GreaterThanOrEqualTo(2),
                "the row's glyph and the cursor's; drew: " + string.Join("; ", glyphs.Select(g => $"{g.Bounds.TopLeft} x{g.ScaleX}")));
            Assert.That(atCursor.Select(g => g.ScaleX), Is.All.EqualTo(0.8).Within(1e-9),
                "the cursor's glyph is stretched as the row's is");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// A row shortened below the font leaves the composition's text taller than the row; its box must
    /// cover the text, or most of it is clipped away.
    /// </summary>
    [AvaloniaTest]
    public void The_composition_box_covers_text_taller_than_a_shortened_row()
    {
        var (control, view, window) = Realised();
        try
        {
            var fontHeight = view.CharHeight;
            control.CellHeightAdjustment = CellSizeAdjustment.Percent(-50);
            window.UpdateLayout();
            Assume.That(view.CharHeight, Is.LessThan(fontHeight - 2));

            var client = typeof(TerminalView)
                .GetField("_inputMethodClient", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            client.GetType().GetMethod("SetPreeditText", new[] { typeof(string) })!.Invoke(client, new object?[] { "ab" });

            var fills = InOrder(view).Where(d => !d.IsGlyph).Select(d => d.Bounds).ToList();
            Assert.That(fills, Has.Some.Matches<Rect>(r => r.Top < 0 && r.Height >= fontHeight - 1),
                "the box reaches above the shortened row and is as tall as the font");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// A dashed underline split by a colour change keeps one pattern. Shaped runs are drawn stretched onto
    /// the adjusted grid, so each run's dash phase is taken from its column in the FONT's cells, the
    /// coordinates before the stretch.
    /// </summary>
    [AvaloniaTest]
    public void A_split_dashed_underline_keeps_its_phase_in_an_adjusted_cell()
    {
        var (control, view, window) = Realised();
        try
        {
            var fontWidth = view.CharWidth;
            control.CellWidthAdjustment = CellSizeAdjustment.Percent(-20);
            window.UpdateLayout();

            view.Terminal.Write($"{Esc}[4:5ma{Esc}[31mb{Esc}[0m");   // dashed, split into two runs at column 1

            var group = new DrawingGroup();
            using (var context = group.Open())
                view.Render(context);
            var pens = new List<(double Left, IPen Pen)>();
            Pens(group, Matrix.Identity, pens);
            var dashed = pens.Where(p => p.Pen.DashStyle is { Dashes.Count: > 0 }).OrderBy(p => p.Left).ToList();

            Assert.That(dashed, Has.Count.EqualTo(2), "one dashed underline per run");
            foreach (var (pen, column) in dashed.Select((d, i) => (d.Pen, i)))
            {
                var thickness = pen.Thickness;
                var period = (pen.DashStyle!.Dashes![0] + pen.DashStyle.Dashes[1]) * thickness;
                Assert.That(pen.DashStyle.Offset * thickness, Is.EqualTo(column * fontWidth % period).Within(1e-6),
                    $"run at column {column}: phase from its column in font cells");
            }
        }
        finally { window.Close(); }

        static void Pens(DrawingGroup group, Matrix parent, List<(double, IPen)> pens)
        {
            var matrix = group.Transform is { } transform ? transform.Value * parent : parent;
            foreach (var child in group.Children)
            {
                if (child is DrawingGroup inner)
                    Pens(inner, matrix, pens);
                else if (child is GeometryDrawing { Pen: { } pen, Geometry: { } geometry })
                    pens.Add((geometry.Bounds.TransformToAABB(matrix).Left, pen));
            }
        }
    }
}
