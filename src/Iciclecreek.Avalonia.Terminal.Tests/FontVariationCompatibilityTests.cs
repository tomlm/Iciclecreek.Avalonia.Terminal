using System.Collections.Immutable;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using NUnit.Framework;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class FontVariationCompatibilityTests
{
    [Test]
    public void Coordinates_require_unique_printable_tags_and_finite_values()
    {
        Assert.That(new TerminalFontFace { Variations = default }.Variations, Is.Empty);
        foreach (var axis in new TerminalFontAxis[] { default, new("    ", 1), new("wgt", 1),
                     new("éght", 1), new("wght", double.PositiveInfinity), new("wdth", double.NaN) })
            Assert.Throws<ArgumentException>(() => _ = new TerminalFontFace { Variations = [axis] });

        Assert.Throws<ArgumentException>(() => _ = new TerminalFontFace
            { Variations = [new("wght", 100), new("wght", 900)] });
        Assert.Throws<ArgumentException>(() => _ = new TerminalFontFace
        {
            Variations = Enumerable.Range(0, 33).Select(i => new TerminalFontAxis($"a{i:000}", i)).ToImmutableArray()
        });
    }

    [Test]
    public void Face_equality_uses_axis_values_independent_of_storage_and_order()
    {
        var a = new TerminalFontFace { Variations = [new("wght", 800), new("wdth", 90)] };
        var b = new TerminalFontFace { Variations = [new("wdth", 90), new("wght", 800)] };
        Assert.That(a, Is.EqualTo(b));
        Assert.That(a.GetHashCode(), Is.EqualTo(b.GetHashCode()));
        Assert.That(new TerminalFontOptions { Bold = a }, Is.EqualTo(new TerminalFontOptions { Bold = b }));
        Assert.That(a with { Variations = [new("wdth", 90), new("wght", 700)] }, Is.Not.EqualTo(a));
        Assert.That(a with { Variations = default }, Is.EqualTo(new TerminalFontFace()));
    }

    [AvaloniaTest]
    public void Coordinates_without_a_provider_leave_native_glyphs_unchanged()
    {
        var view = new TerminalView
        {
            Process = "", SuppressCursor = true,
            FontFamily = new FontFamily("avares://Iciclecreek.Avalonia.Terminal.Tests/Fonts#Roboto")
        };
        var host = TerminalHost.Show(view);
        try
        {
            view.Terminal.Write("H");
            var original = Glyphs();
            view.FontOptions = new() { Regular = new() { Variations = [new("wght", 900)] } };
            var current = Glyphs();
            Assert.That(current.GlyphTypeface, Is.SameAs(original.GlyphTypeface));
            Assert.That(current.GlyphInfos[0], Is.EqualTo(original.GlyphInfos[0]));
            Assert.That(Frame(view).Any(x => x.Matrix.M22 < 0), Is.False);

            GlyphRun Glyphs() => Frame(view).Select(x => x.Item).OfType<GlyphRunDrawing>().Single().GlyphRun!;
        }
        finally { host.Close(); }
    }
}
