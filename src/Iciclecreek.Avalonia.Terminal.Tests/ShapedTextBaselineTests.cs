using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Iciclecreek.Avalonia.Terminal;
using NUnit.Framework;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// Text drawn through FormattedText sits on the grid's baseline, whatever its own face's baseline is.
/// </summary>
/// <remarks>
/// The grid is measured from the regular face, and a glyph run is placed by that baseline. FormattedText is
/// placed by its top edge and works out a baseline from the face it draws, so a family whose italic has
/// different line metrics moved up or down whenever a run was shaped: for a ligature, an underline or a
/// cluster. Inter and the Roboto fixture stand in for such a family.
/// </remarks>
[TestFixture]
public class ShapedTextBaselineTests
{
    private static readonly FontFamily Roboto = new("avares://Iciclecreek.Avalonia.Terminal.Tests/Fonts#Roboto");

    private static void WithRobotoItalic(Action<TerminalView> test) => WithInter(view =>
    {
        view.SuppressCursor = true;
        view.FontOptions = new() { Italic = new(Roboto, Style: FontStyle.Normal) };
        Assume.That(new FormattedText("H", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Roboto), view.FontSize, Brushes.Black).Baseline,
            Is.Not.EqualTo(new FormattedText("H", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Inter), view.FontSize, Brushes.Black).Baseline).Within(0.1),
            "the two fonts must disagree about the baseline for these tests to say anything");
        test(view);
    });

    /// <summary>The font and baseline of everything drawn that is not blank, in drawing order.</summary>
    private static (string Family, double Y)[] Baselines(TerminalView view) => Frame(view)
        .Where(d => d.Item is GlyphRunDrawing { GlyphRun: { } run } && !string.IsNullOrWhiteSpace(run.Characters.ToString()))
        .Select(d => (Run: ((GlyphRunDrawing)d.Item).GlyphRun!, d.Matrix))
        .Select(d => (d.Run.GlyphTypeface.FamilyName, d.Matrix.Transform(d.Run.BaselineOrigin).Y)).ToArray();

    private static void AssertOneBaseline(TerminalView view, int runs)
    {
        var drawn = Baselines(view);
        Assert.That(drawn, Has.Length.EqualTo(runs));
        Assert.That(drawn.Select(d => d.Family).Distinct().Count(), Is.EqualTo(2), "both fonts were drawn");
        Assert.That(drawn.Select(d => d.Y), Is.All.EqualTo(drawn[0].Y).Within(1e-6));
    }

    [AvaloniaTest]
    [TestCase(0, 0)]
    [TestCase(-3, -5)]
    [TestCase(10, 20)]
    public void A_shaped_run_shares_the_rows_baseline(double widthPercent, double heightPercent) => WithRobotoItalic(view =>
    {
        view.CellWidthAdjustment = CellSizeAdjustment.Percent(widthPercent);
        view.CellHeightAdjustment = CellSizeAdjustment.Percent(heightPercent);
        view.UpdateLayout();

        // Plain and underlined (shaped) in each face.
        view.Terminal.Write("H\x1b[4mH\x1b[0;3mH\x1b[4mH\x1b[0m");

        AssertOneBaseline(view, runs: 4);
    });

    [AvaloniaTest]
    public void A_thickened_run_moves_with_its_outline() => WithRobotoItalic(view =>
    {
        view.FontOptions = view.FontOptions! with { Thicken = true, StrokeWidth = 0.5 };
        view.Terminal.Write("H\x1b[3;4mH\x1b[0m");

        AssertOneBaseline(view, runs: 2);
        var frame = Frame(view).ToArray();
        var outlines = frame.Where(d => d.Item is GeometryDrawing { Brush: null, Pen.Thickness: 0.5 })
            .Select(d => d.Matrix).ToArray();
        var ink = frame.Where(d => d.Item is GlyphRunDrawing { GlyphRun: { } run } && run.Characters.Span[0] == 'H')
            .Select(d => d.Matrix).ToArray();
        Assert.That(outlines, Has.Length.EqualTo(2));
        Assert.That(outlines, Is.EqualTo(ink), "each outline is drawn where its text is");
    });

    [AvaloniaTest]
    public void A_double_width_row_shares_one_baseline() => WithRobotoItalic(view =>
    {
        view.Terminal.Write("\x1b#6H\x1b[3mH\x1b[0m");

        AssertOneBaseline(view, runs: 2);
    });

    [AvaloniaTest]
    public void Sized_text_shares_one_baseline() => WithRobotoItalic(view =>
    {
        view.Terminal.Write("\x1b]66;s=2;H\x1b\\\x1b[3m\x1b]66;s=2;H\x1b\\\x1b[0m");

        AssertOneBaseline(view, runs: 2);
    });

    [AvaloniaTest]
    [TestCase(false)]   // a glyph run longer than the cursor, so its cell is drawn again on its own
    [TestCase(true)]
    public void The_block_cursor_redraws_its_glyph_where_the_row_drew_it(bool shaped) => WithRobotoItalic(view =>
    {
        view.SuppressCursor = false;
        view.CursorBlink = false;
        view.CursorStyle = XTerm.Common.CursorStyle.Block;
        view.AttachConnection(new RecordingConnection());
        view.Focus();
        Assume.That(view.IsFocused, Is.True, "the glyph is only redrawn when focused");

        view.Terminal.Write(shaped ? "\x1b[3;4mHH\x1b[0m\r" : "\x1b[3mHH\x1b[0m\r");

        var drawn = Baselines(view);
        Assert.That(drawn, Has.Length.EqualTo(2), "the row's run and the cursor's glyph");
        Assert.That(drawn[1], Is.EqualTo(drawn[0]).Using<(string Family, double Y)>(
            (a, b) => a.Family == b.Family && Math.Abs(a.Y - b.Y) < 1e-6 ? 0 : 1));
    });

    /// <summary>
    /// A fallback font brings its own baseline too. A composition has to agree with the row, or its text
    /// jumps when it is committed.
    /// </summary>
    [AvaloniaTest]
    public void Fallback_text_and_a_composition_share_the_rows_baseline() => WithInter(view =>
    {
        view.FontFamily = new($"{Roboto}, {Inter}");
        view.UpdateLayout();
        view.Terminal.Write("H\x1b[4mHB\x1b[0m");   // the Roboto fixture has no B
        AssertOneBaseline(view, runs: 3);

        var client = typeof(TerminalView).GetField("_inputMethodClient",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
        client.GetType().GetMethod("SetPreeditText", [typeof(string)])!.Invoke(client, ["HB"]);
        AssertOneBaseline(view, runs: 5);
    });
}
