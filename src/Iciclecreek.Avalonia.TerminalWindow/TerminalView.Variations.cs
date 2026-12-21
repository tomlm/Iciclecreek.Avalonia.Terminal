using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using XTerm.Buffer;

namespace Iciclecreek.Terminal
{
    public partial class TerminalView
    {
        private VariableFontRenderer? _variableFonts;

        // Skia draws the source platform face even when Avalonia has shaped a variation.
        // The public TrueType outline API, however, applies the clone's gvar coordinates.
        private sealed class VariableFontRenderer(ITerminalFontVariationProvider provider)
        {
            private readonly HashSet<GlyphTypeface> _faces = new(ReferenceEqualityComparer.Instance);
            private readonly VariableGlyphCache _outlines = new(provider);

            public bool HasFaces => _faces.Count > 0;

            public Typeface Select(Typeface requested, ImmutableArray<TerminalFontAxis> axes)
            {
                if (provider.Select(requested, axes) is not { } selected ||
                    ReferenceEquals(selected.GlyphTypeface, requested.GlyphTypeface))
                    return requested;

                _faces.Add(selected.GlyphTypeface);
                return selected;
            }

            public bool Contains(GlyphTypeface face) => _faces.Contains(face);

            public bool DrawText(DrawingContext context, FormattedText text, Point origin, double stroke)
            {
                if (!HasFaces)
                    return false;

                // Let the formatter partition scripts and fallback runs and position decorations.
                var group = new DrawingGroup();
                using (var recording = group.Open())
                    recording.DrawText(text, default);
                using var position = context.PushTransform(Matrix.CreateTranslation(origin.X, origin.Y));
                Replay(context, group, stroke);
                return true;
            }

            private void Replay(DrawingContext context, DrawingGroup group, double stroke)
            {
                using var transform = context.PushTransform(group.Transform?.Value ?? Matrix.Identity);
                foreach (var child in group.Children)
                {
                    if (child is DrawingGroup nested)
                        Replay(context, nested, stroke);
                    else if (child is GlyphRunDrawing { GlyphRun: { } glyphs, Foreground: { } ink })
                    {
                        if (!DrawGlyphs(context, glyphs, ink, stroke))
                        {
                            child.Draw(context);
                            if (stroke > 0)
                                StrokeGlyphRun(context, glyphs, new Pen(ink, stroke, lineJoin: PenLineJoin.Round));
                        }
                    }
                    else
                        child.Draw(context);
                }
            }

            public bool DrawGlyphs(DrawingContext context, GlyphRun run, IBrush ink, double stroke)
            {
                var face = run.GlyphTypeface;
                if (!_faces.Contains(face))
                    return false;

                var scale = run.FontRenderingEmSize / face.Metrics.DesignEmHeight;
                var pen = stroke > 0 ? new Pen(ink, stroke / scale, lineJoin: PenLineJoin.Round) : null;
                var origin = run.BaselineOrigin;
                foreach (var info in run.GlyphInfos)
                {
                    var point = origin + info.GlyphOffset;
                    var outline = _outlines.Get(face, info.GlyphIndex);
                    if (outline is not null)
                    {
                        var place = Matrix.CreateScale(scale, -scale) * Matrix.CreateTranslation(point.X, point.Y);
                        using (context.PushTransform(place))
                            context.DrawGeometry(ink, pen, outline);
                    }
                    else if ((uint)info.GlyphCluster >= run.Characters.Length ||
                             !char.IsWhiteSpace(run.Characters.Span[info.GlyphCluster]))
                    {
                        // A glyph with no usable contour must not discard the rest of the run.
                        using var single = new GlyphRun(face, run.FontRenderingEmSize, run.Characters,
                            new[] { new GlyphInfo(info.GlyphIndex, 0, info.GlyphAdvance) }, point);
                        context.DrawGlyphRun(ink, single);
                    }
                    origin = origin.WithX(origin.X + info.GlyphAdvance);
                }
                return true;
            }
        }

        internal sealed class VariableGlyphCache(ITerminalFontVariationProvider provider)
        {
            private const int OutlineLimit = 1024;
            private readonly Dictionary<(GlyphTypeface Face, ushort Glyph), IGeometryImpl?> _outlines = new();
            private Queue<(GlyphTypeface Face, ushort Glyph)>? _order;
            private bool _skipAdmission;

            public IGeometryImpl? Get(GlyphTypeface face, ushort glyph)
            {
                var key = (face, glyph);
                if (_outlines.TryGetValue(key, out var cached))
                    return cached;

                IGeometryImpl? outline;
                try
                {
                    outline = provider.GetGlyphOutline(face, glyph);
                }
                catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
                {
                    outline = null;
                }

                if (_outlines.Count == OutlineLimit)
                {
                    // Admitting every miss would evict the next glyph in a repeating scan
                    // just over capacity. Admit alternate misses so new screens still settle.
                    _skipAdmission = !_skipAdmission;
                    if (_skipAdmission)
                        return outline;

                    _order ??= new(_outlines.Keys);
                    _outlines.Remove(_order.Dequeue());
                }

                _order?.Enqueue(key);
                _outlines.Add(key, outline);
                return outline;
            }
        }

        private GlyphTypeface? VariedGlyphs(Typeface face)
            => _variableFonts is { HasFaces: true } renderer &&
               GlyphTypefaceFor(face) is { } glyphs && renderer.Contains(glyphs) ? glyphs : null;

        private bool IsVaried(Typeface face) => VariedGlyphs(face) is not null;

        // FormattedText propagates variations to fallback fonts. Leave a missing cluster
        // to the platform at its own defaults, without varying an unchecked fallback.
        private Typeface CheckCoverage(Typeface face, BufferCell cell)
        {
            if (VariedGlyphs(face)?.CharacterToGlyphMap is { } map && cell.Content is { } content)
            {
                foreach (var rune in content.EnumerateRunes())
                    if (!map.TryGetGlyph(rune.Value, out var glyph) || glyph == 0)
                        return InFamily(face, face.FontFamily);
            }
            return face;
        }

        // Retain the grid advances for simple text, but take glyph IDs from the same
        // instance that supplies the outlines. Leave multi-cell clusters to the formatter.
        private GlyphRun? ShapeVariableCells(string text, GlyphTypeface face)
        {
            var size = EffectiveFontSize;
            using var shaped = TextShaper.Current.ShapeText(text.AsMemory(),
                new TextShaperOptions(face, size, fontFeatures: _shaping.Features));
            if (shaped.Length != text.Length)
                return null;

            var glyphs = new GlyphInfo[text.Length];
            for (var i = 0; i < text.Length; i++)
            {
                var info = shaped[i];
                if (info.GlyphIndex == 0 || info.GlyphCluster != i || char.IsSurrogate(text[i]))
                    return null;
                glyphs[i] = new GlyphInfo(info.GlyphIndex, i, _charWidth, info.GlyphOffset);
            }
            return new GlyphRun(face, size, text.AsMemory(), glyphs, baselineOrigin: new Point(0, _baseline));
        }

        private double VariationStroke => _fontOptions is { Thicken: true, StrokeWidth: > 0 } options
            && double.IsFinite(options.StrokeWidth) ? options.StrokeWidth : 0;
    }
}
