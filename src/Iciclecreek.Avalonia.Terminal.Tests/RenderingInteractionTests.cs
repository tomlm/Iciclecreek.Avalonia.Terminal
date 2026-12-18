using Avalonia.Headless.NUnit;
using Avalonia.Media;
using NUnit.Framework;
using XTerm.Common;
using static Iciclecreek.Terminal.CellSizeAdjustment;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class RenderingInteractionTests
{
    private const double Stroke = 0.75;

    private static bool HasInk(IBrush? ink, Color color) =>
        ink is ISolidColorBrush brush && brush.Color == color;

    // Keep terminal control characters out of generated test names and result files.
    private static (string Prefix, string Suffix) SequencesFor(string mode) => mode switch
    {
        "plain" => ("", ""),
        "underlined" => ("\x1b[4m", ""),
        "double-width" => ("\x1b#6", ""),
        "sized" => ("\x1b]66;s=2;", "\x1b\\"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    [AvaloniaTest]
    [TestCase("plain")]
    [TestCase("underlined")]
    [TestCase("double-width")]
    [TestCase("sized")]
    public void Outlines_follow_faint_search_and_selection_ink(string mode)
    {
        var (prefix, suffix) = SequencesFor(mode);
        WithInter(view =>
        {
            view.FontOptions = new() { Thicken = true, StrokeWidth = Stroke };
            view.DrawingMetrics = new() { FontBaselineFromBottom = Pixels(1) };
            view.FaintOpacity = 0.4;
            view.CellColors = new() { Search = new(Colors.Red), Selection = new(Colors.Blue) };
            view.Terminal.Write("\x1b[2m" + prefix + "W" + suffix + "\x1b[0m");
            var original = Outlines().Single();
            Assert.That(view.FindInBuffer("W"), Is.EqualTo(1));
            Check(Colors.Red);
            Select(view, 0);
            Check(Colors.Blue);
            view.CellColors = view.CellColors with { Selection = new(Colors.Lime) };
            Check(Colors.Lime);
            view.Terminal.Selection.ClearSelection();
            Check(Colors.Red);
            view.ClearSearch();
            Assert.That(Outlines().Single().Color, Is.EqualTo(original.Color));

            ISolidColorBrush[] Outlines() => Frame(view)
                .Select(d => d.Item).OfType<GeometryDrawing>()
                .Where(g => g.Pen?.Thickness == Stroke)
                .Select(g => (ISolidColorBrush)g.Pen!.Brush!).ToArray();

            void Check(Color expected)
            {
                var outlines = Outlines();
                Assert.That(outlines.Length, Is.EqualTo(mode == "sized" ? 2 : 1));
                Assert.That(outlines[0].Color, Is.EqualTo(expected));
                if (mode == "sized")
                    Assert.That(outlines[1].Color, Is.EqualTo(original.Color), "unmarked lower slice");
                foreach (var outline in outlines)
                    Assert.That(outline.Opacity, Is.EqualTo(0.4).Within(0.001));
                Assert.That(Frame(view).Any(d => d.Item is GlyphRunDrawing glyph &&
                    HasInk(glyph.Foreground, expected)), Is.True);
            }
        });
    }

    [AvaloniaTest]
    [TestCase("plain")]
    [TestCase("double-width")]
    [TestCase("sized")]
    public void Selection_cannot_reveal_concealed_or_blinking_outlines(string mode)
    {
        var (prefix, suffix) = SequencesFor(mode);
        WithInter(view =>
        {
            view.FontOptions = new() { Thicken = true, StrokeWidth = Stroke };
            view.CellColors = new() { Selection = new(Colors.Red, Colors.Blue) };
            SelectAndCheck("5", true);
            typeof(TerminalView).GetField("_cursorBlinkOn",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(view, false);
            CheckInk(false);
            SelectAndCheck("8", false);

            void SelectAndCheck(string sgr, bool visible)
            {
                view.Terminal.Write("\x1b[H\x1b[0;" + sgr + "m" + prefix + "W" + suffix + "\x1b[0m");
                Select(view, 0);
                CheckInk(visible);
            }

            void CheckInk(bool visible)
            {
                var drawings = Frame(view).Select(d => d.Item).ToArray();
                Assert.That(drawings.OfType<GeometryDrawing>().Any(d => HasInk(d.Brush, Colors.Blue)), Is.True);
                Assert.That(drawings.OfType<GlyphRunDrawing>().Any(d => HasInk(d.Foreground, Colors.Red)), Is.EqualTo(visible));
                Assert.That(drawings.OfType<GeometryDrawing>().Any(d => HasInk(d.Pen?.Brush, Colors.Red)), Is.EqualTo(visible));
            }
        });
    }

    [AvaloniaTest]
    public void Selection_does_not_freeze_a_ligature_split_and_metrics_expire_on_inactive_rows()
    {
        WithInter(view =>
        {
            view.AttachConnection(new RecordingConnection());
            view.CursorBlink = false;
            view.CursorStyle = CursorStyle.Bar;
            view.FontFeatures = new() { FontFeature.Parse("dlig"), FontFeature.Parse("zero[99:]") };
            view.FontOptions = new() { BreakAtCursor = true, Thicken = true };
            view.CellColors = new() { Selection = new(Colors.Red) };
            view.Terminal.Write("!?x\r");
            var line = view.Terminal.Buffer.GetLine(0)!;
            string[] Runs() => Frame(view).Select(d => d.Item).OfType<GlyphRunDrawing>()
                .Select(d => d.GlyphRun!.Characters.ToString().TrimEnd()).Where(t => t.Length > 0).ToArray();

            Assert.That(Runs(), Is.EqualTo(new[] { "!", "?x" }));
            var split = line.Cache;
            Assert.That(split, Is.Not.Null);
            Select(view, 1);
            view.Terminal.Write("\x1b[2;1H");
            Assert.That(Runs(), Is.EqualTo(new[] { "!", "?", "x" }));
            Assert.That(line.Cache, Is.SameAs(split), "the original layout retains its own caret key");
            view.Terminal.Selection.ClearSelection();
            Assert.That(Runs(), Is.EqualTo(new[] { "!?x" }));
            var joined = line.Cache;
            Assert.That(joined, Is.Not.Null.And.Not.SameAs(split));
            _ = Runs();
            Assert.That(line.Cache, Is.SameAs(joined));

            view.Terminal.SwitchToAltBuffer();
            view.DrawingMetrics = new() { UnderlineThickness = Pixels(2) };
            view.Terminal.SwitchToNormalBuffer();
            Assert.That(Runs(), Is.EqualTo(new[] { "!?x" }));
            Assert.That(line.Cache, Is.Not.SameAs(joined));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Highlighted_cursor_uses_selected_face_and_ink_without_a_second_outline(bool doubled)
    {
        WithInter(view =>
        {
            view.AttachConnection(new RecordingConnection());
            view.CursorBlink = false;
            view.CursorStyle = CursorStyle.Block;
            view.CursorColor = Colors.Magenta;
            view.FontOptions = new() { Regular = new(Weight: FontWeight.Bold), Thicken = true, StrokeWidth = Stroke };
            view.DrawingMetrics = new() { FontBaselineFromBottom = Pixels(1), CursorHeight = Percent(-30) };
            view.CellColors = new() { Selection = new(Colors.Red), CursorText = Colors.Lime };
            view.Focus();
            view.Terminal.Write((doubled ? "\x1b#6" : "") + "\x1b[4mW\x1b[0m\r");
            Select(view, 0);
            var frame = Frame(view).ToArray();
            var glyphs = frame.Where(d => d.Item is GlyphRunDrawing g &&
                (HasInk(g.Foreground, Colors.Red) || HasInk(g.Foreground, Colors.Lime))).ToArray();
            Assert.That(glyphs, Has.Length.EqualTo(2));
            Assert.That(glyphs.Select(d => ((GlyphRunDrawing)d.Item).GlyphRun!.GlyphTypeface.Weight),
                Is.All.EqualTo(FontWeight.Bold));
            Assert.That(glyphs[1].Matrix, Is.EqualTo(glyphs[0].Matrix));
            Assert.That(glyphs[1].Matrix.M11, Is.EqualTo(doubled ? 2 : 1));
            var outlines = frame.Select(d => d.Item).OfType<GeometryDrawing>()
                .Where(d => d.Pen?.Thickness == Stroke).Select(d => ((ISolidColorBrush)d.Pen!.Brush!).Color);
            Assert.That(outlines, Is.EqualTo(new[] { Colors.Red }), "only the selected glyph gets an outline");
            var block = frame.Select(d => d.Item).OfType<GeometryDrawing>().Single(d => HasInk(d.Brush, Colors.Magenta));
            Assert.That(block.Geometry!.Bounds.Height, Is.LessThan(view.CharHeight));
            view.HollowBlockCursor = true;
            var hollow = Frame(view).ToArray();
            Assert.That(hollow.Any(d => d.Item is GlyphRunDrawing g && HasInk(g.Foreground, Colors.Lime)), Is.False);
            Assert.That(hollow.Any(d => d.Item is GeometryDrawing g && HasInk(g.Pen?.Brush, Colors.Magenta)), Is.True);
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Selected_icon_and_cursor_shrink_together_while_the_underline_spans_the_cell(bool doubled)
    {
        var view = new TerminalView
        {
            Process = "", FontSize = 20, CursorBlink = false, CursorStyle = CursorStyle.Block,
            FontOptions = new() { BreakAtCursor = true, Thicken = true, StrokeWidth = Stroke },
            DrawingMetrics = new() { IconHeight = Percent(-90), FontBaselineFromBottom = Pixels(2) },
            CellColors = new() { Selection = new(Colors.Red), CursorText = Colors.Lime }
        };
        var window = TerminalHost.Show(view);
        try
        {
            view.AttachConnection(new RecordingConnection());
            view.Focus();
            view.Terminal.Write((doubled ? "\x1b#6" : "") + "\x1b[4ma\uF120b\x1b[0m\x1b[2G");
            Select(view, 1);
            var frame = Frame(view).ToArray();
            var icon = frame.Single(d => d.Item is GlyphRunDrawing g && HasInk(g.Foreground, Colors.Red));
            var cursor = frame.Single(d => d.Item is GlyphRunDrawing g && HasInk(g.Foreground, Colors.Lime));
            Assert.That(icon.Matrix.M11, Is.LessThan(doubled ? 2 : 1));
            Assert.That(cursor.Matrix, Is.EqualTo(icon.Matrix));
            var underline = frame.Single(d => d.Item is GeometryDrawing { Pen: { } pen } &&
                pen.Thickness != Stroke && HasInk(pen.Brush, Colors.Red));
            var bounds = ((GeometryDrawing)underline.Item).Geometry!.Bounds.TransformToAABB(underline.Matrix);
            Assert.That(bounds.Width, Is.EqualTo((doubled ? 2 : 1) * view.CharWidth).Within(0.001));
        }
        finally { window.Close(); }
    }
}
