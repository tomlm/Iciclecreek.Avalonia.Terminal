using Avalonia.Headless.NUnit;
using Avalonia.Media;
using NUnit.Framework;
using static Iciclecreek.Terminal.Tests.RenderingTestHost;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class TerminalFontOptionsTests
{
    private static Drawing[] Render(TerminalView view) => Frame(view).Select(d => d.Item).ToArray();

    private static GlyphRun[] Ink(TerminalView view) => Render(view).OfType<GlyphRunDrawing>()
        .Select(d => d.GlyphRun!)
        .Where(r => !string.IsNullOrWhiteSpace(r.Characters.ToString())).ToArray();

    [AvaloniaTest]
    public void Face_selection_reaches_all_four_renditions_and_updates_cached_text()
    {
        WithInter(view =>
        {
            var grid = (view.CharWidth, view.CharHeight, view.Terminal.Cols, view.Terminal.Rows);
            view.Terminal.Write("a\x1b[1mb\x1b[0;3mc\x1b[1md\x1b[0m");
            var line = view.Terminal.Buffer.GetLine(0)!;
            Assert.That(Ink(view), Is.Not.Empty);
            Assert.That(line.Cache, Is.Not.Null);

            view.FontOptions = new()
            {
                Regular = new(Weight: FontWeight.Light),
                Bold = new(Disabled: true),
                Italic = new(Name: "Bold", Style: FontStyle.Normal),
                BoldItalic = new(Weight: FontWeight.Medium, Style: FontStyle.Normal, AllowSynthetic: false)
            };
            Assert.That(line.Cache, Is.Null);
            var weights = Ink(view).Select(r => r.GlyphTypeface.Weight).ToArray();
            Assert.That(weights, Is.EqualTo(new[] { FontWeight.Light, FontWeight.Light, FontWeight.Bold, FontWeight.Medium }));
            Assert.That((view.CharWidth, view.CharHeight, view.Terminal.Cols, view.Terminal.Rows), Is.EqualTo(grid));

            view.FontOptions = null;
            Assert.That(Ink(view)[0].GlyphTypeface.Weight, Is.EqualTo(FontWeight.Normal));
        });
    }

    [AvaloniaTest]
    public void Synthetic_italic_can_be_disabled_without_losing_real_bold()
    {
        WithInter(view =>
        {
            view.Terminal.Write("\x1b[3mi\x1b[1mb\x1b[0m");
            view.FontOptions = new() { BoldItalic = new(AllowSynthetic: false) };
            var runs = Ink(view);
            Assert.That(runs, Has.Length.EqualTo(2));
            Assert.That(runs[0].GlyphTypeface.FontSimulations, Is.EqualTo(FontSimulations.Oblique));
            Assert.That(runs[1].GlyphTypeface.FontSimulations, Is.EqualTo(FontSimulations.None));
            Assert.That(runs[1].GlyphTypeface.Weight, Is.EqualTo(FontWeight.Bold));
        });
    }

    [AvaloniaTest]
    public void A_missing_family_and_unknown_face_name_fall_back_to_the_base_family()
    {
        WithInter(view =>
        {
            view.FontOptions = new()
            {
                Bold = new(new FontFamily("fonts:NoSuchCollection#Missing"), "No Such Face"),
                CodepointMap = [new('b', 'b', new FontFamily("fonts:NoSuchCollection#Missing"))]
            };
            view.Terminal.Write("\x1b[1mabc\x1b[0m");
            var runs = Ink(view);
            Assert.That(runs, Has.Length.EqualTo(3));
            Assert.That(runs.Select(r => r.GlyphTypeface.FamilyName), Is.All.EqualTo("Inter"));
            Assert.That(runs.Select(r => r.GlyphTypeface.Weight), Is.All.EqualTo(FontWeight.Bold));
        });
    }

    [AvaloniaTest]
    public void A_mapped_font_and_bold_family_are_used_even_when_the_grid_font_is_different()
    {
        WithInter(view =>
        {
            view.FontFamily = TerminalView.DefaultFontFamily;
            view.FontOptions = new()
            {
                CodepointMap = [new('0', '9', Inter)],
                Bold = new(Inter, Weight: FontWeight.Medium)
            };
            view.Terminal.Write("0\x1b[1mb\x1b[0m");
            var runs = Ink(view);
            Assert.That(runs, Has.Length.EqualTo(2));
            Assert.That(runs[0].GlyphTypeface, Is.SameAs(new Typeface(Inter).GlyphTypeface));
            Assert.That(runs[1].GlyphTypeface, Is.SameAs(new Typeface(Inter, weight: FontWeight.Medium).GlyphTypeface));
        });
    }

    [AvaloniaTest]
    public void The_first_mapped_range_overrides_the_normal_face_and_stops_at_its_end()
    {
        WithInter(view =>
        {
            view.FontOptions = new()
            {
                Regular = new(Name: "Bold"),
                CodepointMap = [new('b', 'c', Inter), new('c', 'd', new FontFamily("fonts:Missing#Missing"))]
            };
            view.Terminal.Write("abcd");
            var runs = Ink(view);
            Assert.That(runs.Select(r => r.Characters.ToString().TrimEnd()), Is.EqualTo(new[] { "a", "bc", "d" }));
            Assert.That(runs.Select(r => r.GlyphTypeface.Weight),
                Is.EqualTo(new[] { FontWeight.Bold, FontWeight.Normal, FontWeight.Bold }));
        });
    }

    [AvaloniaTest]
    public void A_moving_cursor_splits_and_rejoins_a_real_ligature_without_rewriting_the_line()
    {
        WithInter(view =>
        {
            view.AttachConnection(new RecordingConnection());
            view.CursorBlink = false;
            view.CursorStyle = XTerm.Common.CursorStyle.Bar;
            // The ranged feature sends every run through the shaper without an asynchronous probe.
            view.FontFeatures = new FontFeatureCollection { FontFeature.Parse("dlig"), FontFeature.Parse("zero[99:]") };
            view.FontOptions = new() { BreakAtCursor = true };
            view.Terminal.Write("!?x\x1b[0m");
            Assert.That(new Typeface(Inter).GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(' ', out var space), Is.True);
            ushort[] Glyphs() => Ink(view).SelectMany(r => r.GlyphInfos)
                .Select(g => g.GlyphIndex).Where(g => g != space).ToArray();
            var joined = Glyphs();
            Assert.That(joined, Has.Length.EqualTo(2), "Inter combines !? into one glyph");
            view.Terminal.Write("\x1b[2G");
            var split = Glyphs();
            Assert.That(split, Has.Length.EqualTo(3));
            Assert.That(Ink(view).Select(r => r.Characters.ToString().TrimEnd()), Is.EqualTo(new[] { "!", "?", "x" }));
            view.Terminal.Write("\x1b[2;1H");
            Assert.That(Glyphs(), Is.EqualTo(joined));
        });
    }

    [AvaloniaTest]
    public void Outlines_are_opt_in_and_use_the_selected_pen_on_fast_and_shaped_runs()
    {
        WithInter(view =>
        {
            view.Terminal.Write("A\x1b[4mB\x1b[0m");
            view.FontOptions = new() { StrokeWidth = 0.75 };
            int Outlines() => Render(view).OfType<GeometryDrawing>()
                .Count(d => d.Brush is null && d.Pen?.Thickness == 0.75);
            Assert.That(Outlines(), Is.Zero);
            view.FontOptions = view.FontOptions with { Thicken = true };
            Assert.That(Outlines(), Is.EqualTo(2));
            Assert.That(Outlines(), Is.EqualTo(2), "cached replay");
            view.FontOptions = view.FontOptions with { StrokeWidth = double.NaN };
            Assert.That(Outlines(), Is.Zero);
            Assert.That(Ink(view), Is.Not.Empty);
        });
    }

    [AvaloniaTest]
    public void Options_changed_on_the_alternate_screen_also_replace_inactive_cached_faces()
    {
        WithInter(view =>
        {
            view.Terminal.Write("a");
            Assert.That(Ink(view).Single().GlyphTypeface.Weight, Is.EqualTo(FontWeight.Normal));
            view.Terminal.SwitchToAltBuffer();
            view.FontOptions = new() { Regular = new(Weight: FontWeight.Bold) };
            view.Terminal.SwitchToNormalBuffer();
            Assert.That(Ink(view).Single().GlyphTypeface.Weight, Is.EqualTo(FontWeight.Bold));
        });
    }

    [AvaloniaTest]
    public void A_window_forwards_live_replacements_and_defaults_to_no_overrides()
    {
        var window = new TerminalWindow { Process = "" }.Realise();
        try
        {
            var view = window.Control().View();
            Assert.That(view.FontOptions, Is.Null);
            window.FontOptions = new() { Bold = new(Inter), BreakAtCursor = true };
            Assert.That(view.FontOptions, Is.SameAs(window.FontOptions));
            window.FontOptions = null;
            Assert.That(view.FontOptions, Is.Null);
        }
        finally { window.Close(); }
    }
}
