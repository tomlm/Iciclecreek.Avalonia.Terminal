using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Iciclecreek.Avalonia.Terminal;
using XTerm.Buffer;

namespace Iciclecreek.Terminal
{
    public partial class TerminalView
    {
        /// <summary>Face selection, shaping boundaries and glyph outlines. Null keeps the renderer defaults.</summary>
        public static readonly StyledProperty<TerminalFontOptions?> FontOptionsProperty =
            AvaloniaProperty.Register<TerminalView, TerminalFontOptions?>(nameof(FontOptions));

        /// <inheritdoc cref="FontOptionsProperty"/>
        public TerminalFontOptions? FontOptions
        {
            get => GetValue(FontOptionsProperty);
            set => SetValue(FontOptionsProperty, value);
        }

        private TerminalFontOptions? _fontOptions;
        private readonly Dictionary<(FontStyle, FontWeight, FontFamily?), Typeface> _cellFaces = new();

        private FontFamily? MappedFamily(int codepoint)
        {
            if (_fontOptions is { CodepointMap.IsDefaultOrEmpty: false } options)
                foreach (var range in options.CodepointMap)
                    if (codepoint >= range.First && codepoint <= range.Last)
                        return range.Family;
            return null;
        }

        private Typeface CellFace(BufferCell cell, FontFamily? mapped)
        {
            var face = CheckCoverage(ResolveCellFace(cell, mapped), cell);
            if (_fontOptions is null || face.FontFamily == FontFamily || cell.CodePoint <= 0
                || Covers(face, cell.CodePoint))
                return face;

            // Prefer the cell's own family over an unrelated platform fallback when
            // a mapped symbol family doesn't cover this character.
            if (mapped is not null && face.FontFamily == mapped)
                face = CheckCoverage(ResolveCellFace(cell, null), cell);
            if (face.FontFamily != FontFamily && !Covers(face, cell.CodePoint))
            {
                var original = InFamily(face, FontFamily);
                if (Covers(original, cell.CodePoint))
                    return original;
            }
            return face;
        }

        private bool Covers(Typeface face, int codepoint)
            => GlyphTypefaceFor(face) is { } glyphs
                && glyphs.CharacterToGlyphMap.TryGetGlyph(codepoint, out var glyph) && glyph != 0;

        private Typeface ResolveCellFace(BufferCell cell, FontFamily? mapped)
        {
            var style = cell.GetFontStyle();
            var weight = cell.GetFontWeight();
            if (_fontOptions is not { } options)
                return new Typeface(FontFamily, style, weight);

            var key = (style, weight, mapped);
            if (_cellFaces.TryGetValue(key, out var cached))
                return cached;

            var face = options.FaceFor(style, weight);
            if (face is { Disabled: true })
            {
                face = options.Regular is { Disabled: false } regular ? regular : null;
                style = FontStyle.Normal;
                weight = FontWeight.Normal;
            }

            var family = face?.Family ?? FontFamily;
            Typeface requested;
            try
            {
                requested = new Typeface(family, face?.Style ?? style, face?.Weight ?? weight,
                                         face?.Stretch ?? FontStretch.Normal);
                if (family != FontFamily && !Available(requested))
                    requested = new Typeface(FontFamily, requested.Style, requested.Weight, requested.Stretch);
                if (mapped is not null && Available(InFamily(requested, mapped)))
                    requested = InFamily(requested, mapped);
                else if (!string.IsNullOrWhiteSpace(face?.Name))
                    requested = NamedFace(requested, face.Name);

                if (face is { AllowSynthetic: false })
                    requested = WithoutSimulation(requested);
                if (options.VariationProvider is { } provider && face?.Variations is { IsDefaultOrEmpty: false } axes)
                    requested = (_variableFonts ??= new VariableFontRenderer(provider)).Select(requested, axes);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.IO.IOException)
            {
                requested = new Typeface(FontFamily, style, weight);
            }
            return _cellFaces[key] = requested;
        }

        private static Typeface InFamily(Typeface face, FontFamily family)
            => new(family, face.Style, face.Weight, face.Stretch);

        // A missing system family may resolve successfully to the platform UI font.
        private static bool Available(Typeface face)
            => FontManager.Current.TryGetGlyphTypeface(face, out var glyphs)
                && (face.FontFamily == FontFamily.Default || face.FontFamily.FamilyNames.Any(name =>
                    string.Equals(name, glyphs.FamilyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, glyphs.TypographicFamilyName, StringComparison.OrdinalIgnoreCase)));

        private static Typeface NamedFace(Typeface requested, string name)
        {
            var family = requested.FontFamily;
            if (family.FamilyNames.HasFallbacks && FontManager.Current.TryGetGlyphTypeface(requested, out var primary))
                family = new FontFamily(primary.FamilyName);
            foreach (var member in family.FamilyTypefaces)
            {
                var candidate = InFamily(member, requested.FontFamily);
                if (FontManager.Current.TryGetGlyphTypeface(candidate, out var glyphs)
                    && glyphs.FontSimulations == FontSimulations.None
                    && glyphs.FaceNames.Values.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return candidate;
            }
            return requested;
        }

        // A missing italic in a bold family should still get the real bold face (and vice versa).
        private static Typeface WithoutSimulation(Typeface face)
        {
            for (int i = 0; i < 2 && FontManager.Current.TryGetGlyphTypeface(face, out var glyphs); i++)
            {
                var simulated = glyphs.FontSimulations;
                if (simulated == FontSimulations.None)
                    break;
                face = new Typeface(face.FontFamily,
                    (simulated & FontSimulations.Oblique) != 0 ? FontStyle.Normal : face.Style,
                    (simulated & FontSimulations.Bold) != 0 ? FontWeight.Normal : face.Weight, face.Stretch);
            }
            return face;
        }

        private void DrawOutlines(DrawingContext context, IBrush? ink, CachedTextRun? run, FormattedText? text)
        {
            if (ink is null || _fontOptions is not { Thicken: true, StrokeWidth: > 0 } options
                || !double.IsFinite(options.StrokeWidth))
                return;

            if (run?.GlyphOutlines is { } cached)
            {
                cached.Draw(context);
                return;
            }

            var outlines = new DrawingGroup();
            var pen = new Pen(ink, options.StrokeWidth, lineJoin: PenLineJoin.Round);
            try
            {
                using var target = outlines.Open();
                if (run?.Glyphs is { } glyphs)
                    StrokeGlyphRun(target, glyphs, pen);
                else if (text is not null)
                {
                    // FormattedText.BuildGeometry also includes decorations. Only the glyphs
                    // should get heavier, with the same transforms as the shaper gave them.
                    var drawing = new DrawingGroup();
                    using (var recorder = drawing.Open())
                        recorder.DrawText(text, default);
                    StrokeText(target, drawing, pen);
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
            {
                // Backends without outline support keep the original text.
                return;
            }
            if (run is not null)
                run.GlyphOutlines = outlines;
            outlines.Draw(context);
        }

        private static void StrokeText(DrawingContext context, DrawingGroup group, Pen pen)
        {
            using var transform = context.PushTransform(group.Transform?.Value ?? Matrix.Identity);
            foreach (var child in group.Children)
                if (child is DrawingGroup nested)
                    StrokeText(context, nested, pen);
                else if (child is GlyphRunDrawing { GlyphRun: { } glyphs })
                    StrokeGlyphRun(context, glyphs, pen);
        }

        private static void StrokeGlyphRun(DrawingContext context, GlyphRun run, Pen pen)
        {
            // Skia's BuildGeometry applies advances and the baseline, but ignores glyph offsets.
            if (run.GlyphInfos.All(g => g.GlyphOffset == default))
            {
                context.DrawGeometry(null, pen, run.BuildGeometry());
                return;
            }
            var origin = run.BaselineOrigin;
            foreach (var info in run.GlyphInfos)
            {
                using var single = new GlyphRun(run.GlyphTypeface, run.FontRenderingEmSize, run.Characters,
                    new[] { new GlyphInfo(info.GlyphIndex, 0, info.GlyphAdvance) }, origin + info.GlyphOffset);
                context.DrawGeometry(null, pen, single.BuildGeometry());
                origin = origin.WithX(origin.X + info.GlyphAdvance);
            }
        }

        // Invalidation can only walk the active buffer. The other screen keeps its rows
        // across DECSET 47, and a cursor-only move on either screen leaves the text unchanged.
        private int _fontRevision;

        private sealed class FontRuns(int revision, int caret) : List<CachedTextRun>
        {
            public int Revision { get; } = revision;
            public int Caret { get; } = caret;
            public bool? HasPowerline { get; set; }
        }

        private (int Column, int AbsoluteRow) _renderCaret;
        private bool _renderCursorVisible;

        private int ShapingCaret(int screenY)
        {
            if (_fontOptions?.BreakAtCursor != true || !IsLive || SuppressCursor || CaretHidden
                || !_renderCursorVisible || screenY >= _terminal.Rows)
                return -1;
            var (column, row) = _renderCaret;
            return row == _colorViewport + screenY ? column : -1;
        }

        private bool FontBoundary(BufferCell next, FontFamily? mapped, Typeface face, int column, int caret)
        {
            if (_fontOptions is null)
                return false;
            if (column == caret || column - 1 == caret || MappedFamily(next.CodePoint) != mapped)
                return true;

            // Adjacent characters in the same range may need different fallback families.
            return (_variableFonts?.HasFaces == true || mapped is not null
                    || _fontOptions.FaceFor(next.GetFontStyle(), next.GetFontWeight())?.Family is not null)
                && CellFace(next, mapped) != face;
        }
    }
}
