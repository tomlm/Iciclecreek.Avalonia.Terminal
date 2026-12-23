using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// FontFeatures: OpenType features turned ON, which the ligature switch alone could only ever turn off.
/// </summary>
/// <remarks>
/// <para>Fonts keep much behind features that are off by default: stylistic sets (<c>ss01</c>…<c>ss20</c>),
/// discretionary ligatures (<c>dlig</c>), a slashed <c>zero</c>. Two things have to happen for one to show:
/// the shaped run has to be given the feature, and the probe has to shape with it too -- otherwise the
/// characters involved are never candidates, their runs stay on the per-cell fast path, and the feature
/// never reaches the shaper at all.</para>
/// <para>Inter (Avalonia.Fonts.Inter, SIL OFL) has all three kinds: with ligatures off its default features
/// substitute nothing among printable ASCII, while <c>dlig</c> changes <c>!</c> and <c>?</c> in company, and
/// <c>ss01</c> and <c>zero</c> change digits on their own. The headless platform shapes with HarfBuzz, so
/// these are the font's real substitutions, not a stub's.</para>
/// </remarks>
[TestFixture]
public class FontFeatureTests
{
    private static readonly FontFamily Inter = new("fonts:Inter#Inter");

    private static GlyphTypeface InterFace => new Typeface(Inter).GlyphTypeface;

    private static FontFeature F(string text) => FontFeature.Parse(text);

    /// <summary>The glyph the font's cmap gives a character: what the per-cell fast path draws.</summary>
    private static ushort PlainGlyph(char c)
    {
        Assert.That(InterFace.CharacterToGlyphMap.TryGetGlyph(c, out var glyph), Is.True);
        return glyph;
    }

    private static string Named(bool[]? alphabet) =>
        alphabet is null
            ? "(none)"
            : new string(Enumerable.Range(0, alphabet.Length).Where(i => alphabet[i]).Select(i => (char)i).ToArray());

    /// <summary>
    /// Registers Inter for one test and takes it away again. A font collection is global state under
    /// PerAssembly isolation, so a test that adds one removes it, as FaintWeightTests does with this
    /// same collection -- which is also why Inter is not registered once for the whole run: the first
    /// of those tests to finish would take it away from every test after it.
    /// </summary>
    private static IDisposable InterRegistered()
    {
        var collection = new InterFontCollection();
        FontManager.Current.AddFontCollection(collection);
        return new Unregister(collection.Key);
    }

    private sealed class Unregister(Uri key) : IDisposable
    {
        public void Dispose() => FontManager.Current.RemoveFontCollection(key);
    }

    [SetUp]
    [TearDown]
    public void ForgetProbes()
    {
        LigatureProbe.ProbeOverride = null;
        LigatureProbe.ResetForTests();
    }

    // ---- the probe shapes with the features -----------------------------------------------------

    /// <summary>
    /// A feature that substitutes in company. Probed with ligatures off and nothing else, Inter has no
    /// candidates, so every run would keep the fast path; with <c>dlig</c> added, the characters its
    /// discretionary ligatures involve are named -- and only those.
    /// </summary>
    [AvaloniaTest]
    public void Dlig_makes_the_probe_name_characters_the_defaults_do_not()
    {
        using var inter = InterRegistered();
        var off = LigatureProbe.Probe(InterFace, new[] { F("-calt"), F("-liga") });
        var dlig = LigatureProbe.Probe(InterFace, new[] { F("dlig"), F("-calt"), F("-liga") });

        Assert.That(Named(off), Is.EqualTo("(none)"), "with ligatures off, Inter substitutes nothing in ASCII");
        Assert.That(Named(dlig), Is.EqualTo("!?"),
            "dlig's own substitutions, found only because the probe shaped with it");
    }

    /// <summary>
    /// A feature that changes one character on its own -- a slashed zero, a stylistic set -- never shows
    /// up as a pair substitution, because the character is already the alternate when it stands alone.
    /// The fast path draws the cmap glyph, so the probe has to compare against that.
    /// </summary>
    [AvaloniaTest]
    public void A_feature_that_changes_a_character_alone_names_it()
    {
        using var inter = InterRegistered();
        var plain = LigatureProbe.Probe(InterFace, null);
        var zero = LigatureProbe.Probe(InterFace, new[] { F("zero") });

        Assert.That(plain, Is.Not.Null);
        Assert.That(plain!['0'], Is.False, "the default features leave 0 alone");
        Assert.That(zero, Is.Not.Null);
        Assert.That(zero!['0'], Is.True, "zero swaps the glyph for 0 by itself");
    }

    /// <summary>
    /// A stylistic set: Inter's <c>ss01</c> swaps in open digits, each on its own, which the defaults
    /// leave as the cmap draws them.
    /// </summary>
    [AvaloniaTest]
    public void A_stylistic_set_names_the_characters_it_swaps()
    {
        using var inter = InterRegistered();
        var plain = LigatureProbe.Probe(InterFace, null);
        var ss01 = LigatureProbe.Probe(InterFace, new[] { F("ss01") });

        Assert.That(plain, Is.Not.Null);
        Assert.That(ss01, Is.Not.Null);
        foreach (var digit in "3469")
        {
            Assert.That(plain![digit], Is.False, $"the defaults leave {digit} alone");
            Assert.That(ss01![digit], Is.True, $"ss01 swaps {digit}");
        }
    }

    /// <summary>
    /// Each feature set is its own answer. Keyed by face alone, whichever set asked first would answer for
    /// every other -- and the defaults ask first, since that is what a view starts with.
    /// </summary>
    [AvaloniaTest]
    public void Each_feature_set_is_probed_and_cached_separately()
    {
        using var inter = InterRegistered();
        var calls = new List<string>();
        var alphabet = new bool['~' + 1];
        alphabet['!'] = true;
        LigatureProbe.ProbeOverride = (_, features) =>
        {
            calls.Add(features is null ? "(defaults)" : string.Join(",", features));
            return alphabet;
        };

        var typeface = new Typeface(Inter);
        var dlig = new LigatureProbe.ProbeFeatures(new[] { F("dlig") });

        Resolve(typeface, null);
        Resolve(typeface, dlig);

        Assert.That(LigatureProbe.TryGetAlphabet(typeface, null, _ => { }, out _), Is.True, "the defaults are cached");
        Assert.That(LigatureProbe.TryGetAlphabet(typeface, new LigatureProbe.ProbeFeatures(new[] { F("dlig") }),
            _ => { }, out _), Is.True, "an equal feature list finds the same answer");
        Assert.That(calls, Is.EqualTo(new[] { "(defaults)", "dlig" }),
            "one probe per feature set, each handed its own features");
    }

    /// <summary>Asks, and waits for the answer the callback announces. The override answers non-null, so it does.</summary>
    private static void Resolve(Typeface typeface, LigatureProbe.ProbeFeatures? features)
    {
        var known = false;
        if (LigatureProbe.TryGetAlphabet(typeface, features, _ => known = true, out _))
            return;
        Dispatcher.UIThread.RunJobs();
        Assert.That(known, Is.True, "the probe never answered");
    }

    // ---- the font going away under the probe ----------------------------------------------------

    /// <summary>
    /// Fonts are disposed on the UI thread, so a probe anywhere else could be shaping with one at that
    /// moment. That fails inside HarfBuzz, where no catch can stop it from ending the process.
    /// </summary>
    [AvaloniaTest]
    public void The_probe_runs_on_the_ui_thread()
    {
        using var inter = InterRegistered();
        using var ran = new ManualResetEventSlim(false);
        var onUiThread = false;
        LigatureProbe.ProbeOverride = (_, _) =>
        {
            onUiThread = Dispatcher.UIThread.CheckAccess();
            ran.Set();
            return null;
        };

        LigatureProbe.TryGetAlphabet(new Typeface(Inter), null, _ => { }, out _);
        Dispatcher.UIThread.RunJobs();

        // Already set. Only a probe back on another thread needs the wait, to be caught there.
        Assert.That(ran.Wait(TimeSpan.FromSeconds(10)), Is.True, "the probe never ran");
        Assert.That(onUiThread, Is.True);
    }

    /// <summary>A headless test's teardown disposes its fonts, then runs the jobs still queued.</summary>
    [AvaloniaTest]
    public void A_probe_whose_font_is_disposed_before_it_starts_never_shapes()
    {
        var inter = InterRegistered();
        var probed = false;
        LigatureProbe.ProbeOverride = (_, _) => { probed = true; return null; };

        LigatureProbe.TryGetAlphabet(new Typeface(Inter), null, _ => { }, out _);
        inter.Dispose();
        Dispatcher.UIThread.RunJobs();

        Assert.That(probed, Is.False, "the probe was handed a disposed face");
    }

    /// <summary>
    /// The real probe, with the font disposed after its first slice: the disposal is queued behind that
    /// slice and ahead of the next, at the same priority. <c>dlig</c> gives Inter an answer, so a probe
    /// that carried on to the end would announce it, or take the process down.
    /// </summary>
    [AvaloniaTest]
    public void A_probe_whose_font_is_disposed_midway_stops_without_an_answer()
    {
        var inter = InterRegistered();
        var dlig = new LigatureProbe.ProbeFeatures(new[] { F("dlig") });
        var announced = false;

        Assert.That(LigatureProbe.TryGetAlphabet(new Typeface(Inter), dlig, _ => announced = true, out _), Is.False);
        Dispatcher.UIThread.Post(inter.Dispose, DispatcherPriority.Background);
        Dispatcher.UIThread.RunJobs();

        Assert.That(announced, Is.False, "the probe went on shaping with a disposed face");
    }

    /// <summary>
    /// The same request before and after: the stopped probe answered nothing, and the font that came back
    /// is probed for itself.
    /// </summary>
    [AvaloniaTest]
    public void A_font_registered_again_is_probed_afresh()
    {
        var dlig = new LigatureProbe.ProbeFeatures(new[] { F("dlig") });
        var first = InterRegistered();
        Assert.That(LigatureProbe.TryGetAlphabet(new Typeface(Inter), dlig, _ => { }, out _), Is.False);
        first.Dispose();
        Dispatcher.UIThread.RunJobs();

        using var second = InterRegistered();
        bool[]? announced = null;
        Assert.That(LigatureProbe.TryGetAlphabet(new Typeface(Inter), dlig, a => announced = a, out _), Is.False,
            "nothing is known about the new face yet");
        Dispatcher.UIThread.RunJobs();

        Assert.That(announced, Is.Not.Null);
        Assert.That(announced!['!'], Is.True);
    }

    /// <summary>
    /// Two families can lead to one face, and so share its probe. When a font arrives that the first
    /// family prefers, the face is still good for the second, whose view is waiting to redraw.
    /// </summary>
    [AvaloniaTest]
    public void A_probe_goes_on_while_any_family_waiting_on_it_still_leads_to_the_face()
    {
        using var inter = InterRegistered();
        var chain = new Typeface(new FontFamily("fonts:Later#Roboto, fonts:Inter#Inter"));
        var direct = new Typeface(Inter);
        Assert.That(chain.GlyphTypeface, Is.SameAs(direct.GlyphTypeface), "sanity: one face, one probe");

        var dlig = new LigatureProbe.ProbeFeatures(new[] { F("dlig") });
        var told = false;
        LigatureProbe.TryGetAlphabet(chain, dlig, _ => { }, out _);
        LigatureProbe.TryGetAlphabet(direct, dlig, _ => told = true, out _);

        var later = new global::Avalonia.Media.Fonts.EmbeddedFontCollection(new Uri("fonts:Later"),
            new Uri("avares://Iciclecreek.Avalonia.Terminal.Tests/Fonts"));
        FontManager.Current.AddFontCollection(later);
        using var unregister = new Unregister(later.Key);
        Assert.That(chain.GlyphTypeface, Is.Not.SameAs(direct.GlyphTypeface), "sanity: the chain has moved on");
        Dispatcher.UIThread.RunJobs();

        Assert.That(told, Is.True);
    }

    // ---- merging with the ligature switch -------------------------------------------------------

    private static string Describe(TerminalView.ShapingSettings settings) =>
        settings.Features is null ? "(defaults)" : string.Join(",", settings.Features);

    [Test]
    public void Ligatures_off_with_no_features_turns_both_off_and_wants_no_shaping()
    {
        var settings = TerminalView.BuildShapingSettings(false, null);

        Assert.That(Describe(settings), Is.EqualTo("-calt,-liga"));
        Assert.That(settings.Wanted, Is.False, "nothing to shape for, so every run keeps the fast path");
    }

    [Test]
    public void Ligatures_on_with_no_features_leaves_the_shaper_its_defaults()
    {
        var settings = TerminalView.BuildShapingSettings(true, null);

        Assert.That(settings.Features, Is.Null);
        Assert.That(settings.Probe, Is.Null, "the defaults' probe answer, shared with every view that has no features");
        Assert.That(settings.Wanted, Is.True);
    }

    /// <summary>
    /// The switch wins over the list for the two features it owns: a list that says <c>calt</c> must not
    /// bring ligatures back while the host has them off. Everything else passes through, in order.
    /// </summary>
    [Test]
    public void Ligatures_off_overrides_what_the_list_says_about_calt_and_liga()
    {
        var settings = TerminalView.BuildShapingSettings(false, new[] { F("calt"), F("dlig"), F("liga=2"), F("ss01") });

        Assert.That(Describe(settings), Is.EqualTo("dlig,ss01,-calt,-liga"));
        Assert.That(settings.Wanted, Is.True, "dlig and ss01 still have to reach the shaper");
        Assert.That(settings.Probe!.Key, Is.EqualTo("dlig,ss01,-calt,-liga"), "the probe shapes with exactly what runs are drawn with");
    }

    [Test]
    public void A_list_that_only_mentions_calt_and_liga_wants_no_shaping_while_ligatures_are_off()
    {
        var settings = TerminalView.BuildShapingSettings(false, new[] { F("calt"), F("liga") });

        Assert.That(Describe(settings), Is.EqualTo("-calt,-liga"));
        Assert.That(settings.Wanted, Is.False);
    }

    [Test]
    public void With_ligatures_on_the_list_passes_through_untouched()
    {
        var settings = TerminalView.BuildShapingSettings(true, new[] { F("dlig"), F("-calt") });

        Assert.That(Describe(settings), Is.EqualTo("dlig,-calt"));
        Assert.That(settings.Wanted, Is.True);
    }

    /// <summary>
    /// A range (<c>zero[4:]</c>) reaches characters the probe's one-to-three-character samples never
    /// have, so it cannot be probed: every run is shaped. An unranged list keeps the probe.
    /// </summary>
    [Test]
    public void A_ranged_feature_shapes_every_run()
    {
        Assert.That(TerminalView.BuildShapingSettings(false, new[] { F("zero[4:]") }).ShapeEveryRun, Is.True);
        Assert.That(TerminalView.BuildShapingSettings(false, new[] { F("zero") }).ShapeEveryRun, Is.False);
        Assert.That(TerminalView.BuildShapingSettings(true, null).ShapeEveryRun, Is.False);
    }

    /// <summary>FontFeature.Parse answers what it cannot read with an empty tag; that is no feature.</summary>
    [Test]
    public void An_unreadable_feature_is_dropped()
    {
        var settings = TerminalView.BuildShapingSettings(true, new[] { F("not a feature"), F("dlig") });

        Assert.That(Describe(settings), Is.EqualTo("dlig"));
    }

    // ---- the feature reaches what is drawn ------------------------------------------------------

    /// <summary>The glyph indices a frame draws, through FormattedText and glyph runs alike.</summary>
    private static List<ushort> DrawnGlyphs(TerminalView view)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
            view.Render(context);

        var glyphs = new List<ushort>();
        Collect(group, glyphs);
        return glyphs;
    }

    private static void Collect(DrawingGroup group, List<ushort> glyphs)
    {
        foreach (var child in group.Children)
        {
            if (child is DrawingGroup inner)
                Collect(inner, glyphs);
            else if (child is GlyphRunDrawing { GlyphRun: { } run })
                glyphs.AddRange(run.GlyphInfos.Select(g => g.GlyphIndex));
        }
    }

    /// <summary>
    /// End to end: <c>zero</c> on the view is handed to the probe, which names <c>0</c>, so the run takes
    /// the shaped path and is drawn with the feature -- the alternate glyph, not the cmap one. The probe's
    /// answer is fetched first, under the very features the view will ask with, so the frame is built with
    /// it rather than before it.
    /// </summary>
    [AvaloniaTest]
    public void A_requested_feature_is_drawn()
    {
        using var inter = InterRegistered();
        var plainZero = PlainGlyph('0');

        var view = new TerminalView { Process = "", FontFamily = Inter, FontFeatures = new FontFeatureCollection { F("zero") } };
        var window = new Window { Width = 400, Height = 300, Content = view };
        try
        {
            Resolve(new Typeface(Inter), TerminalView.BuildShapingSettings(view.Ligatures, view.FontFeatures).Probe);

            window.Show();
            view.Terminal.Write("0");
            window.UpdateLayout();

            var drawn = DrawnGlyphs(view);

            Assert.That(drawn, Is.Not.Empty);
            Assert.That(drawn, Does.Not.Contain(plainZero), "drawn from the cmap, so the feature never reached it");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The glyph Inter's <c>zero</c> draws for 0, straight from the shaper.</summary>
    private static ushort SlashedZero()
    {
        var shaped = global::Avalonia.Media.TextFormatting.TextShaper.Current.ShapeText("0".AsMemory(),
            new global::Avalonia.Media.TextFormatting.TextShaperOptions(InterFace, 16, fontFeatures: new[] { F("zero") }));
        Assert.That(shaped.Length, Is.EqualTo(1));
        Assert.That(shaped[0].GlyphIndex, Is.Not.EqualTo(PlainGlyph('0')), "sanity: Inter's zero changes 0");
        return shaped[0].GlyphIndex;
    }

    /// <summary>
    /// <c>zero[4:]</c> slashes only from the fifth character of a shaped run on. The probe could never
    /// name 0 for it, so without shaping every run the line stayed on the fast path, all plain.
    /// </summary>
    [AvaloniaTest]
    public void A_ranged_feature_reaches_the_characters_in_its_range()
    {
        using var inter = InterRegistered();
        var view = new TerminalView { Process = "", FontFamily = Inter, FontFeatures = new FontFeatureCollection { F("zero[4:]") } };
        var window = new Window { Width = 400, Height = 300, Content = view };
        try
        {
            window.Show();
            view.Terminal.Write("00000");
            window.UpdateLayout();

            var drawn = DrawnGlyphs(view);

            Assert.That(drawn.Count(g => g == SlashedZero()), Is.EqualTo(1), "the fifth zero, in the range");
            Assert.That(drawn.Count(g => g == PlainGlyph('0')), Is.EqualTo(4), "the four before it");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// A focused block cursor redraws the character under it. Drawn with the font's defaults, a slashed
    /// zero turned plain wherever the cursor sat.
    /// </summary>
    [AvaloniaTest]
    public void The_block_cursor_redraws_its_character_with_the_features()
    {
        using var inter = InterRegistered();
        var view = new TerminalView
        {
            Process = "", FontFamily = Inter, FontFeatures = new FontFeatureCollection { F("zero") },
            CursorStyle = XTerm.Common.CursorStyle.Block, CursorBlink = false,
        };
        var window = new Window { Width = 400, Height = 300, Content = view };
        try
        {
            Resolve(new Typeface(Inter), TerminalView.BuildShapingSettings(view.Ligatures, view.FontFeatures).Probe);

            window.Show();
            view.AttachConnection(new RecordingConnection());
            view.Focus();
            Assert.That(view.IsFocused, Is.True, "sanity: only a focused block cursor redraws its character");

            view.Terminal.Write("0\b");   // the cursor back over the 0
            window.UpdateLayout();

            var drawn = DrawnGlyphs(view);

            Assert.That(drawn.Count(g => g == SlashedZero()), Is.EqualTo(2), "the cell, and the cursor over it");
            Assert.That(drawn, Does.Not.Contain(PlainGlyph('0')));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// A cell the primary font lacks is drawn from a fallback face as one fitted glyph, which is
    /// resolved here: under the features, the alternate; with nothing the face substitutes, the cmap's.
    /// </summary>
    [AvaloniaTest]
    public void A_fallback_glyph_is_resolved_under_the_features()
    {
        using var inter = InterRegistered();
        var plain = PlainGlyph('0');

        Assert.That(TerminalView.ShapedGlyph(InterFace, '0', new[] { F("zero") }, plain), Is.EqualTo(SlashedZero()));
        Assert.That(TerminalView.ShapedGlyph(InterFace, '0', new[] { F("dlig") }, plain), Is.EqualTo(plain));
    }

    /// <summary>The control for the test above: with no features, the same 0 is the cmap's.</summary>
    [AvaloniaTest]
    public void Without_the_feature_the_plain_glyph_is_drawn()
    {
        using var inter = InterRegistered();
        var plainZero = PlainGlyph('0');

        var view = new TerminalView { Process = "", FontFamily = Inter };
        var window = new Window { Width = 400, Height = 300, Content = view };
        try
        {
            window.Show();
            view.Terminal.Write("0");
            window.UpdateLayout();

            Assert.That(DrawnGlyphs(view), Does.Contain(plainZero));
        }
        finally
        {
            window.Close();
        }
    }

    // ---- live changes and the wrappers ----------------------------------------------------------

    /// <summary>As with the switch: cached runs are replayed, so a new list must drop them.</summary>
    [AvaloniaTest]
    public void Changing_the_features_purges_every_cached_run()
    {
        var view = new TerminalView { Process = "" };
        var window = new Window { Width = 400, Height = 300, Content = view };
        window.Show();
        try
        {
            view.Terminal.Write("one line\r\nand another");

            var line = view.Terminal.Buffer.Lines[0]!;
            line.Cache = new object();

            view.FontFeatures = new FontFeatureCollection { F("dlig") };

            Assert.That(line.Cache, Is.Null, "the cached runs were shaped under the old features");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_control_hands_its_features_to_the_view()
    {
        var features = new FontFeatureCollection { F("dlig") };
        var control = new TerminalControl { Process = "", FontFeatures = features };
        var host = TerminalHost.Show(control);
        try
        {
            Assert.That(control.View().FontFeatures, Is.SameAs(features));
        }
        finally
        {
            host.Close();
        }
    }

    [AvaloniaTest]
    public void A_window_hands_its_features_through_the_control_to_the_view()
    {
        var features = new FontFeatureCollection { F("ss01") };
        var window = new TerminalWindow { Process = "", FontFeatures = features }.Realise();
        try
        {
            Assert.That(window.Control().FontFeatures, Is.SameAs(features), "first hop");
            Assert.That(window.Control().View().FontFeatures, Is.SameAs(features), "the view is what shapes");
        }
        finally
        {
            window.Close();
        }
    }
}
