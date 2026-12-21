using Avalonia.Headless.NUnit;
using Avalonia.Media;
using System.Collections.Immutable;
using Avalonia.Media.TextFormatting;
using NUnit.Framework;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class FontVariationTests
{
    private static readonly FontFamily Roboto = new("avares://Iciclecreek.Avalonia.Terminal.Tests/Fonts#Roboto");
    private static readonly FontVariationSettings Narrow = FontVariationSettings.Parse("wght=100,wdth=75");
    private static readonly FontVariationSettings Heavy = FontVariationSettings.Parse("wght=900,wdth=100");

    private static TerminalFontFace Face(FontVariationSettings settings)
        => new(Weight: FontWeight.Normal, Style: FontStyle.Normal)
        {
            Variations = settings.Variations.Select(axis => new TerminalFontAxis(axis.Tag.ToString(), axis.Value)).ToImmutableArray()
        };

    private static readonly TerminalFontOptions Enabled = new() { VariationProvider = AvaloniaFontVariations.Instance };

    private static global::Avalonia.Rect Bounds(GlyphTypeface face, ushort glyph)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
            context.DrawGeometry(Brushes.Black, null, face.GetGlyphOutline(glyph)!);
        return group.Children.OfType<GeometryDrawing>().Single().Geometry!.Bounds;
    }

    [AvaloniaTest]
    public void Roboto_shapes_the_same_ligature_at_different_advances_and_deforms_the_outline()
    {
        var source = new Typeface(Roboto).GlyphTypeface;
        Assert.That(source.VariationAxes.Select(a => a.Tag.ToString()), Is.EquivalentTo(new[] { "wght", "wdth" }));
        var narrow = source.WithVariations(Narrow);
        var heavy = source.WithVariations(Heavy);
        using var lightRun = Shape(narrow);
        using var heavyRun = Shape(heavy);
        Assert.That(lightRun.Length, Is.EqualTo(2), "H and the fi ligature");
        Assert.That(heavyRun.Select(g => g.GlyphIndex), Is.EqualTo(lightRun.Select(g => g.GlyphIndex)));
        Assert.That(lightRun[0].GlyphIndex, Is.Not.Zero);
        Assert.That(heavyRun[0].GlyphAdvance, Is.GreaterThan(lightRun[0].GlyphAdvance));
        Assert.That(heavyRun[1].GlyphAdvance, Is.GreaterThan(lightRun[1].GlyphAdvance));
        var glyph = lightRun[0].GlyphIndex;
        Assert.That(Bounds(heavy, glyph), Is.Not.EqualTo(Bounds(narrow, glyph)));

        static ShapedBuffer Shape(GlyphTypeface face) => TextShaper.Current.ShapeText("Hfi".AsMemory(),
            new TextShaperOptions(face, face.Metrics.DesignEmHeight));
    }

    [AvaloniaTest]
    public void Each_style_selects_its_own_instance_and_replacement_invalidates_cached_ink()
    {
        var view = new TerminalView { Process = "", FontFamily = Roboto, SuppressCursor = true };
        var host = TerminalHost.Show(view);
        try
        {
            var settings = new[] { Narrow, Heavy, FontVariationSettings.Parse("wdth=80"), FontVariationSettings.Parse("wdth=90") };
            var options = Enabled with
            {
                Regular = Face(settings[0]), Bold = Face(settings[1]),
                Italic = Face(settings[2]), BoldItalic = Face(settings[3])
            };
            var grid = (view.CharWidth, view.CharHeight);
            view.FontOptions = options;
            view.Terminal.Write("H\x1b[1mH\x1b[0;3mH\x1b[1mH\x1b[0m");
            var source = new Typeface(Roboto).GlyphTypeface;
            Assert.That(source.CharacterToGlyphMap.TryGetGlyph('H', out var glyph), Is.True);
            var expected = settings.Select(s => Bounds(source.WithVariations(s), glyph)).ToArray();
            var first = Outlines();
            Assert.That(first, Is.EqualTo(expected));
            Assert.That(Outlines(), Is.EqualTo(first), "replay");
            view.FontOptions = options with { Regular = Face(Heavy), BoldItalic = new(Disabled: true) };
            Assert.That(view.Terminal.Buffer.GetLine(0)!.Cache, Is.Null);
            Assert.That(Outlines(), Is.EqualTo(new[] { expected[1], expected[1], expected[2], expected[1] }));
            Assert.That((view.CharWidth, view.CharHeight), Is.EqualTo(grid));
            view.FontOptions = options with { VariationProvider = null };
            Assert.That(Outlines(), Is.Empty);
            Assert.That(Frame(view).Any(x => x.Item is GlyphRunDrawing), Is.True);
            view.FontOptions = options;
            Assert.That(Outlines(), Is.EqualTo(expected));

            global::Avalonia.Rect[] Outlines() => Frame(view).Where(x => x.Matrix.M22 < 0)
                .Select(x => x.Item).OfType<GeometryDrawing>()
                .Select(d => d.Geometry!.Bounds).ToArray();
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void Formatted_ligature_uses_the_varied_advance_and_stroked_contours()
    {
        var view = new TerminalView
        {
            Process = "", FontFamily = Roboto, SuppressCursor = true, Ligatures = true,
            FontFeatures = new FontFeatureCollection { FontFeature.Parse("zero[99:]") }
        };
        var host = TerminalHost.Show(view);
        try
        {
            view.Terminal.Write("Hfi");
            var source = new Typeface(Roboto).GlyphTypeface;
            foreach (var axes in new[] { Narrow, Heavy })
            {
                view.FontOptions = Enabled with { Regular = Face(axes), Thicken = true, StrokeWidth = 0.5 };
                var varied = source.WithVariations(axes);
                using var shaped = TextShaper.Current.ShapeText("Hfi".AsMemory(),
                    new TextShaperOptions(varied, view.FontSize));
                var outlines = Frame(view).Where(x => x.Matrix.M22 < 0 && x.Item is GeometryDrawing).ToArray();
                Assert.That(outlines, Has.Length.EqualTo(2));
                var ligature = (GeometryDrawing)outlines[1].Item;
                Assert.That(ligature.Geometry!.Bounds, Is.EqualTo(Bounds(varied, shaped[1].GlyphIndex)));
                Assert.That(ligature.Pen!.Thickness * outlines[1].Matrix.M11, Is.EqualTo(0.5).Within(0.001));
                Assert.That(outlines[1].Matrix.M31 - outlines[0].Matrix.M31,
                    Is.EqualTo(shaped[0].GlyphAdvance).Within(0.05));
            }
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void Unknown_axes_are_ignored_and_missing_glyphs_fall_back_between_varied_cells() => WithInter(view =>
    {
        view.SuppressCursor = true;
        view.Terminal.Write("HBH"); // The Roboto fixture has no B.
        var source = new Typeface(Roboto).GlyphTypeface;
        view.FontOptions = Enabled with { Regular = Face(FontVariationSettings.Parse("XXXX=1")) with { Family = Roboto } };
        Assert.That(Frame(view).Any(x => x.Matrix.M22 < 0), Is.False);
        view.FontOptions = Enabled with { Regular = Face(FontVariationSettings.Parse("wght=9999,XXXX=1")) with { Family = Roboto } };
        var frame = Frame(view).ToArray();
        var fallback = frame.Select(x => x.Item).OfType<GlyphRunDrawing>().Single().GlyphRun!;
        Assert.That(fallback.Characters.ToString(), Is.EqualTo("B"));
        Assert.That(fallback.GlyphTypeface, Is.SameAs(new Typeface(Inter).GlyphTypeface));
        Assert.That(source.CharacterToGlyphMap.TryGetGlyph('H', out var glyph), Is.True);
        var expected = Bounds(source.WithVariations(Heavy), glyph);
        var ink = frame.Where(x => x.Matrix.M22 < 0).Select(x => x.Item).OfType<GeometryDrawing>();
        Assert.That(ink.Select(d => d.Geometry!.Bounds), Is.EqualTo(new[] { expected, expected }));
    });

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Block_cursor_redraws_the_same_outline_without_the_cell_stroke(bool decorated)
    {
        var view = new TerminalView
        {
            Process = "", FontFamily = Roboto, CursorBlink = false, CursorStyle = XTerm.Common.CursorStyle.Block,
            FontOptions = Enabled with { Regular = Face(Narrow), Thicken = true }
        };
        var host = TerminalHost.Show(view);
        try
        {
            view.AttachConnection(new CancellablePushConnection());
            view.Focus();
            view.Terminal.Write(decorated ? "\x1b[4mH\r" : "H\r");
            var outlines = Frame(view).Where(x => x.Matrix.M22 < 0)
                .Select(x => x.Item).OfType<GeometryDrawing>().ToArray();
            Assert.That(outlines, Has.Length.EqualTo(2));
            Assert.That(outlines[1].Geometry!.Bounds, Is.EqualTo(outlines[0].Geometry!.Bounds));
            Assert.That(outlines[0].Pen, Is.Not.Null);
            Assert.That(outlines[1].Pen, Is.Null);
        }
        finally { host.Close(); }
    }

    [AvaloniaTest]
    public void Overflow_reuses_outlines_across_repeated_paints_and_adapts_to_new_text()
    {
        var cache = new TerminalView.VariableGlyphCache(AvaloniaFontVariations.Instance);
        var source = new Typeface(Roboto).GlyphTypeface;
        var faces = Enumerable.Range(0, 64)
            .Select(i => source.WithVariations(FontVariationSettings.Parse($"wght={100 + 10 * i}"))).ToArray();
        var glyphs = "0123456789AHMWfi".Select(Glyph).ToArray();
        var retained = Paint();
        Assert.That(retained, Has.Length.EqualTo(1024));
        Assert.That(retained, Has.None.Null);
        var overflow = cache.Get(faces[0], Glyph('x'));
        Assert.That(overflow, Is.Not.Null);

        var replay = Paint();
        for (int i = 0; i < retained.Length; i++)
            Assert.That(replay[i], Is.SameAs(retained[i]), $"cached outline {i}");
        var next = cache.Get(faces[0], Glyph('x'));
        Assert.That(next, Is.Not.Null.And.Not.SameAs(overflow), "first overflow draws uncached");

        // Keep scanning the same 1,025 pairs. Even after admission starts, one miss
        // must not cause the rest of that paint to miss in turn.
        for (int pass = 0; pass < 4; pass++)
        {
            var previous = replay;
            replay = Paint();
            cache.Get(faces[0], Glyph('x'));
            Assert.That(replay.Where((outline, i) => ReferenceEquals(outline, previous[i])).Count(),
                Is.GreaterThanOrEqualTo(1022));
        }

        // A new screen should start reusing its glyphs even though the cache was full.
        glyphs = new[] { Glyph('m'), Glyph('x') };
        for (int pass = 0; pass < 10; pass++)
            replay = Paint();
        var settled = Paint();
        for (int i = 0; i < settled.Length; i++)
            Assert.That(settled[i], Is.Not.Null.And.SameAs(replay[i]));

        object?[] Paint() => faces.SelectMany(face => glyphs.Select(glyph => cache.Get(face, glyph))).ToArray();

        ushort Glyph(char c)
        {
            Assert.That(source.CharacterToGlyphMap.TryGetGlyph(c, out var glyph), Is.True);
            return glyph;
        }
    }

    [AvaloniaTest]
    public void A_static_face_keeps_ordinary_glyph_drawing() => WithInter(view =>
    {
        view.SuppressCursor = true;
        view.Terminal.Write("H");
        var original = Frame(view).Select(x => x.Item).OfType<GlyphRunDrawing>().First().GlyphRun!;
        view.FontOptions = Enabled with { Regular = Face(Heavy) };
        var current = Frame(view).Select(x => x.Item).OfType<GlyphRunDrawing>().First().GlyphRun!;
        Assert.That(current.GlyphTypeface, Is.SameAs(original.GlyphTypeface));
        Assert.That(current.GlyphInfos[0].GlyphIndex, Is.EqualTo(original.GlyphInfos[0].GlyphIndex));
    });
}
