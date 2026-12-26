using Avalonia.Controls;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Iciclecreek.Avalonia.Terminal;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// Faint (SGR 2) dims the glyph; it does not pick a lighter face.
/// </summary>
/// <remarks>
/// <para>Faint used to ask for <see cref="FontWeight.Thin"/> as well as the faint opacity. A font with
/// only a Regular face fell back to it and nobody noticed, but one that ships a real Thin face drew
/// faint text hairline AND translucent, which is barely readable. Ghostty draws faint in the regular
/// face and dims it with <c>faint-opacity</c> alone; so does this control now.</para>
/// <para>Inter (SIL OFL, from Avalonia.Fonts.Inter) ships both Inter-Thin and Inter-Regular, so the
/// face the frame drew with is the evidence. The collection is global state under PerAssembly
/// isolation, so each test adds it and takes it away again.</para>
/// </remarks>
[TestFixture]
public class FaintWeightTests
{
    private const string Esc = "\u001b";
    private static readonly FontFamily Inter = new("fonts:Inter#Inter");

    private static T WithInter<T>(Func<T> body)
    {
        var collection = new InterFontCollection();
        FontManager.Current.AddFontCollection(collection);
        try { return body(); }
        finally { FontManager.Current.RemoveFontCollection(collection.Key); }
    }

    /// <summary>Render one frame of <paramref name="text"/> in Inter and return every inked glyph run.</summary>
    private static List<GlyphRunDrawing> InkedRuns(string text, double faint)
    {
        var control = new TerminalControl { Process = "" };
        var window = TerminalHost.Show(control);
        try
        {
            window.UpdateLayout();
            var view = control.View();
            view.SuppressCursor = true;
            view.FontFamily = Inter;
            view.FaintOpacity = faint;
            view.Terminal.Write(text);

            var group = new DrawingGroup();
            using (var context = group.Open())
            {
                view.Render(context);
            }

            var runs = new List<GlyphRunDrawing>();
            void Walk(DrawingGroup g)
            {
                foreach (var child in g.Children)
                {
                    if (child is DrawingGroup inner) Walk(inner);
                    else if (child is GlyphRunDrawing { GlyphRun: { } run } d
                             && !string.IsNullOrWhiteSpace(run.Characters.ToString()))
                        runs.Add(d);
                }
            }
            Walk(group);
            return runs;
        }
        finally { window.Close(); }
    }

    /// <remarks>Inter-Thin.ttf declares weight 250, not 100, so "lighter than Regular" is the check.</remarks>
    private static void AssertThinFaceExists()
        => Assert.That(new Typeface(Inter, FontStyle.Normal, FontWeight.Thin).GlyphTypeface.Weight,
            Is.LessThan(FontWeight.Normal),
            "sanity: asking Inter for Thin must reach a lighter face, or a Thin request would fall back to Regular and prove nothing");

    [AvaloniaTest]
    public void A_faint_cell_is_drawn_in_the_regular_face_at_faint_opacity()
    {
        var runs = WithInter(() =>
        {
            AssertThinFaceExists();
            return InkedRuns($"{Esc}[2mfaint", 0.25);
        });

        Assert.That(runs, Is.Not.Empty, "the frame drew no glyph");
        Assert.Multiple(() =>
        {
            Assert.That(runs.Select(r => r.GlyphRun!.GlyphTypeface.Weight), Is.All.EqualTo(FontWeight.Normal),
                "faint must keep the regular face, not switch to Thin");
            Assert.That(runs.Select(r => r.Foreground!.Opacity), Is.All.EqualTo(0.25).Within(1e-9),
                "and is still dimmed by the faint opacity");
        });
    }

    /// <summary>Bold plus faint is the bold face, dimmed -- Ghostty's choice too.</summary>
    [AvaloniaTest]
    public void A_bold_faint_cell_is_drawn_in_the_bold_face_at_faint_opacity()
    {
        var runs = WithInter(() =>
        {
            AssertThinFaceExists();
            return InkedRuns($"{Esc}[1;2mfaint", 0.25);
        });

        Assert.That(runs, Is.Not.Empty, "the frame drew no glyph");
        Assert.Multiple(() =>
        {
            Assert.That(runs.Select(r => r.GlyphRun!.GlyphTypeface.Weight), Is.All.EqualTo(FontWeight.Bold));
            Assert.That(runs.Select(r => r.Foreground!.Opacity), Is.All.EqualTo(0.25).Within(1e-9));
        });
    }
}
