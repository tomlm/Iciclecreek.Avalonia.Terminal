using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace Iciclecreek.Terminal
{
    /// <summary>
    /// Answers, per typeface, which ASCII characters participate in the font's ligatures — so the
    /// renderer knows which runs must reach the shaper for the <see cref="TerminalView.Ligatures"/>
    /// switch to mean anything, and which can keep the glyph-run fast path.
    /// </summary>
    /// <remarks>
    /// <para>WHY PROBING, not GSUB parsing: programming fonts implement ligatures as contextual
    /// alternates — <c>-&gt;</c> shapes to two glyphs that happen to draw as one arrow — so the
    /// only reliable oracle is the shaper itself. Shape every printable ASCII character alone,
    /// then every pair, and any character whose glyph changes in company participates. Pairs are
    /// not enough on their own: <c>ww</c> shapes to two ordinary w's in Fira Code AND Cascadia,
    /// and only <c>www</c> substitutes — so characters still clean after the pair pass get a
    /// three-of-a-kind probe. Still missed: a ligature needing three DIFFERENT characters with no
    /// two-character signal, which means parsing GSUB coverage tables — a great deal of OpenType
    /// parsing for a case yet to be seen.</para>
    /// <para>Probed once per typeface, a slice at a time: the full scan is ~9,400 shapes, which
    /// is far too much to pay inside a paint. The first ask queues the probe on the UI thread, below
    /// input and rendering, and reports "not known yet"; the caller keeps the fast path — drawing
    /// exactly as it would with ligatures off — and is told when the answer arrives so it can
    /// invalidate. A font with no ligatures — most of them — resolves to null and nothing needed
    /// invalidating.</para>
    /// <para>WHY THE UI THREAD, when shaping is safe on any: fonts are disposed there, when a font
    /// collection is replaced or a headless test ends. A probe on another thread could be shaping
    /// with one at that moment, and that ends the process: the failure is inside HarfBuzz, where
    /// no catch can stop it. Here no slice can overlap the disposal, and each one first
    /// checks that the font manager still serves the face (<see cref="StillServed"/>), because
    /// queued slices can outlive it.</para>
    /// <para>PER FEATURE SET, too: a host's <see cref="TerminalView.FontFeatures"/> decide what the
    /// shaper substitutes. A stylistic set or <c>dlig</c> changes characters the default features leave
    /// alone, so an answer probed without it would keep those runs on the fast path forever. The
    /// probe shapes with exactly the features the run will be drawn with, and the answer is cached
    /// under the face AND those features.</para>
    /// </remarks>
    internal static class LigatureProbe
    {
        private const int First = ' ';
        private const int Last = '~';

        /// <summary>A face and the features it is shaped with; "" for the shaper's defaults.</summary>
        private readonly record struct ProbeKey(GlyphTypeface Face, string Features);

        /// <summary>Someone to tell, and the typeface they asked with: several can lead to one face.</summary>
        private readonly record struct Waiter(Typeface Typeface, Action<bool[]?> WhenKnown);

        private static readonly ConcurrentDictionary<ProbeKey, bool[]?> _alphabets = new();
        private static readonly ConcurrentDictionary<ProbeKey, List<Waiter>> _waiters = new();

        /// <summary>
        /// Test seam: replaces the real shaping probe, in one slice on the UI thread. Handed the
        /// features the probe would shape with -- null for the shaper's defaults.
        /// </summary>
        internal static Func<GlyphTypeface, IReadOnlyList<FontFeature>?, bool[]?>? ProbeOverride;

        /// <summary>
        /// Test seam: forgets every cached answer. The headless font manager can hand different
        /// FontFamily names the same glyph typeface, so without this a test inherits what an
        /// earlier one cached.
        /// </summary>
        internal static void ResetForTests()
        {
            _alphabets.Clear();
            _waiters.Clear();
        }

        /// <summary>
        /// The characters that participate in ligatures for this typeface, indexed by char code up
        /// to <c>'~'</c> — null when the font has none, or shapes too strangely to trust.
        /// </summary>
        /// <returns>
        /// True when the answer is known and in <paramref name="alphabet"/>. False while the probe
        /// is still running — the caller should behave as if the font had no
        /// ligatures, and <paramref name="whenKnown"/> fires (once, on the UI thread) when
        /// the real answer lands, but only if that answer is one the caller would act on.
        /// </returns>
        public static bool TryGetAlphabet(Typeface typeface, Action<bool[]?> whenKnown, out bool[]? alphabet)
            => TryGetAlphabet(typeface, null, whenKnown, out alphabet);

        /// <inheritdoc cref="TryGetAlphabet(Typeface, Action{bool[]}, out bool[])"/>
        /// <param name="features">The features runs will be shaped with, or null for the shaper's
        /// defaults. Each distinct set is probed, and its answer cached, separately.</param>
        public static bool TryGetAlphabet(Typeface typeface, ProbeFeatures? features, Action<bool[]?> whenKnown,
                                          out bool[]? alphabet)
        {
            GlyphTypeface glyphTypeface;
            try
            {
                glyphTypeface = typeface.GlyphTypeface;
            }
            catch
            {
                // A font that cannot produce a glyph typeface takes the FormattedText path anyway;
                // there is nothing here to decide.
                alphabet = null;
                return true;
            }

            var key = new ProbeKey(glyphTypeface, features?.Key ?? "");
            if (_alphabets.TryGetValue(key, out alphabet))
                return true;

            // EVERY waiter is remembered, not just the one whose ask started the probe: two views
            // sharing a face both cache unshaped runs while the probe runs, so both must hear the
            // answer or the loser keeps displaying unligated text until its lines happen to
            // change. Deduplicated by typeface and delegate equality, because a view asks once per
            // run it builds and its callback is a stable instance -- see the caller.
            var waiters = _waiters.GetOrAdd(key, _ => new List<Waiter>());
            var startProbe = false;
            lock (waiters)
            {
                // Re-checked under the lock: the probe can complete between the read above and
                // here, and a callback registered after completion would never fire.
                if (_alphabets.TryGetValue(key, out alphabet))
                    return true;

                startProbe = waiters.Count == 0;
                var waiter = new Waiter(typeface, whenKnown);
                if (!waiters.Contains(waiter))
                    waiters.Add(waiter);
            }

            if (startProbe)
                PostSlice(new Scan(glyphTypeface, features?.Features), key, waiters);

            alphabet = null;
            return false;
        }

        /// <summary>
        /// Queues the next slice of a probe. One slice per job, so input and rendering run between them.
        /// </summary>
        private static void PostSlice(Scan scan, ProbeKey key, List<Waiter> waiters)
            => Dispatcher.UIThread.Post(() =>
            {
                lock (waiters)
                {
                    // Any one of them will do: a font registered meanwhile can move one family to
                    // another face while this one stays good for the rest.
                    if (!waiters.Exists(w => StillServed(w.Typeface, key.Face)))
                    {
                        // Nothing is cached, so a later ask that still reaches this face starts over.
                        _waiters.TryRemove(key, out _);
                        waiters.Clear();
                        return;
                    }
                }

                bool[]? result;
                if (ProbeOverride is { } probe)
                    result = probe(key.Face, scan.Features);
                else if (scan.Step())
                    result = scan.Answer;
                else
                {
                    PostSlice(scan, key, waiters);
                    return;
                }

                Action<bool[]?>[] toCall;
                lock (waiters)
                {
                    // The answer is published INSIDE the lock, so a late registrant either
                    // sees it in its own locked re-check or made it into this snapshot.
                    _alphabets[key] = result;
                    _waiters.TryRemove(key, out _);
                    toCall = waiters.Select(w => w.WhenKnown).Distinct().ToArray();
                    waiters.Clear();
                }

                // Only a real alphabet is announced: a null one changes nothing anyone drew.
                if (result is not null)
                {
                    foreach (var callback in toCall)
                        callback(result);
                }
            }, DispatcherPriority.Background);

        /// <summary>
        /// Whether the font manager still hands out this very face. It does until the face's
        /// collection is removed, replaced or disposed, and a disposed face must not be shaped with;
        /// <see cref="GlyphTypeface"/> has no public way to ask it directly.
        /// </summary>
        private static bool StillServed(Typeface typeface, GlyphTypeface face)
        {
            try
            {
                return ReferenceEquals(typeface.GlyphTypeface, face);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// The whole probe at once, on the calling thread. Internal so tests can ask for an answer
        /// without running the dispatcher.
        /// </summary>
        internal static bool[]? Probe(GlyphTypeface face, IReadOnlyList<FontFeature>? features)
        {
            var scan = new Scan(face, features);
            while (!scan.Step())
            {
            }

            return scan.Answer;
        }

        /// <summary>One probe in progress, advanced a slice of at most 95 shapes at a time.</summary>
        private sealed class Scan(GlyphTypeface face, IReadOnlyList<FontFeature>? features)
        {
            private const int Alone = First - 1;
            private const int Triples = Last + 1;

            private readonly TextShaperOptions _options = new(face, 16, fontFeatures: features);
            private readonly ushort[] _alone = new ushort[Last + 1];
            private readonly bool[] _participates = new bool[Last + 1];
            private bool _any;

            /// <summary>The next slice: the single characters, the pairs starting with this
            /// character, or the three-of-a-kind forms.</summary>
            private int _next = Alone;

            public IReadOnlyList<FontFeature>? Features => features;

            /// <summary>The alphabet once <see cref="Step"/> has returned true; null for none.</summary>
            public bool[]? Answer { get; private set; }

            /// <summary>Shapes the next slice. True when the probe is finished.</summary>
            public bool Step()
            {
                try
                {
                    var shaper = TextShaper.Current;
                    if (_next == Alone)
                    {
                        if (!ShapeAlone(shaper))
                            return true;   // a face this odd is not one to guess about
                    }
                    else if (_next < Triples)
                        ShapePairs(shaper, _next);
                    else
                    {
                        ShapeTriples(shaper);
                        Answer = _any ? _participates : null;
                        return true;
                    }

                    _next++;
                    return false;
                }
                catch
                {
                    // A face that will not shape is a face with no ligatures as far as this goes.
                    // Drawing per cell is both the safe answer and the existing one.
                    return true;
                }
            }

            private bool ShapeAlone(TextShaper shaper)
            {
                // With features asked for, one can change a character on its own -- zero, ss01, a
                // cvNN variant. The fast path draws the cmap glyph, never the shaped one, so such a
                // character has to reach the shaper as surely as half of a ligature does. Not
                // checked for the defaults: that is the comparison the fast path already made.
                var checkAlone = features is not null;
                var map = face.CharacterToGlyphMap;

                for (var c = First; c <= Last; c++)
                {
                    var one = shaper.ShapeText(((char)c).ToString().AsMemory(), _options);
                    if (one.Length != 1)
                        return false;
                    _alone[c] = one[0].GlyphIndex;

                    if (checkAlone)
                    {
                        map.TryGetGlyph(c, out var mapped);
                        if (mapped != _alone[c])
                            _participates[c] = _any = true;
                    }
                }

                return true;
            }

            private void ShapePairs(TextShaper shaper, int a)
            {
                for (var b = First; b <= Last; b++)
                {
                    var pair = shaper.ShapeText($"{(char)a}{(char)b}".AsMemory(), _options);

                    if (pair.Length != 2)
                    {
                        // A real substitution rather than an alternate. Both characters
                        // are involved, even though a grid renderer will refuse to draw
                        // the N-to-1 form later.
                        _participates[a] = _participates[b] = _any = true;
                        continue;
                    }

                    if (pair[0].GlyphIndex != _alone[a]) _participates[a] = _any = true;
                    if (pair[1].GlyphIndex != _alone[b]) _participates[b] = _any = true;
                }
            }

            // The three-of-a-kind forms, which a pair cannot reveal.
            private void ShapeTriples(TextShaper shaper)
            {
                for (var c = First; c <= Last; c++)
                {
                    if (_participates[c])
                        continue;

                    var triple = shaper.ShapeText(new string((char)c, 3).AsMemory(), _options);
                    if (triple.Length != 3 || triple[0].GlyphIndex != _alone[c] || triple[1].GlyphIndex != _alone[c]
                        || triple[2].GlyphIndex != _alone[c])
                        _participates[c] = _any = true;
                }
            }
        }

        /// <summary>
        /// A feature list as the probe takes it: the features, and the key an answer for them is
        /// cached under. Built once per change of setting rather than per ask, so the key -- a string
        /// -- is not rebuilt for every run.
        /// </summary>
        internal sealed class ProbeFeatures
        {
            public ProbeFeatures(IReadOnlyList<FontFeature> features)
            {
                Features = features;
                Key = string.Join(",", features);
            }

            public IReadOnlyList<FontFeature> Features { get; }

            /// <summary>The features in order, as <see cref="FontFeature.ToString"/> writes each.</summary>
            public string Key { get; }
        }

        /// <summary>
        /// Whether any character of <paramref name="text"/> is named by <paramref name="alphabet"/> —
        /// i.e. whether this run could form a ligature and therefore must reach the shaper.
        /// </summary>
        public static bool ContainsCandidate(string text, bool[] alphabet)
        {
            foreach (var ch in text)
            {
                if (ch < alphabet.Length && alphabet[ch])
                    return true;
            }

            return false;
        }
    }
}
