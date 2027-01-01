using Avalonia;
using Avalonia.Media;
using System;
using System.Globalization;
using Iciclecreek.Avalonia.Terminal;
using XTerm.Buffer;

namespace Iciclecreek.Terminal
{
    public partial class TerminalView
    {
        private TerminalDrawingMetrics _drawingMetrics = TerminalDrawingMetrics.Default;
        private double _drawingScale;

        // Sizes have a minimum of one physical pixel. Positions can be zero or negative,
        // unlike CellSizeAdjustment.Apply, which floors an entire cell at one layout pixel.
        private static double Adjust(CellSizeAdjustment change, double original)
        {
            if (change.IsNone)
                return original;

            var result = change.IsPercent ? original * (1 + change.Amount / 100) : original + change.Amount;
            return double.IsFinite(result) ? result : original;
        }

        internal static double AdjustLength(CellSizeAdjustment change, double original, double limit, double scale)
            => Math.Min(limit, Math.Max(1 / scale, Snap(Math.Min(limit, Adjust(change, original)), scale)));

        private static (double Start, double End) AdjustStroke(double origin, double length, int from, int to,
                                                               CellSizeAdjustment change, double scale)
        {
            var first = Snap(origin, scale);
            var last = Snap(origin + length, scale);
            var thickness = AdjustLength(change, length * (to - from) / BlockGlyphs.Units, last - first, scale);
            var centre = origin + length * (from + to) / (2 * BlockGlyphs.Units);
            var start = Math.Max(first, Math.Min(last - thickness, Snap(centre - thickness / 2, scale)));
            return (start, start + thickness);
        }

        // The end of an arm at a corner follows the outside edge of the crossing stroke.
        // The nearest matching edge distinguishes the two tracks of a double line, and
        // also handles a light arm turning into a heavy one. Leave free ends alone.
        private static void AdjustJoin(BlockGlyphs.Shape arm, BlockGlyphs.Shape[] strokes, double origin,
                                       double length, CellSizeAdjustment change, double scale,
                                       ref double start, ref double end)
        {
            var from = arm.VerticalStroke ? arm.Y0 : arm.X0;
            var to = arm.VerticalStroke ? arm.Y1 : arm.X1;
            if (from == 0 && to == BlockGlyphs.Units)
                return;

            var nearest = int.MaxValue;
            foreach (var cross in strokes)
            {
                if (cross.VerticalStroke == arm.VerticalStroke)
                    continue;

                var near = arm.VerticalStroke ? cross.Y0 : cross.X0;
                var far = arm.VerticalStroke ? cross.Y1 : cross.X1;
                var distance = from == 0 ? Math.Abs(to - far) : Math.Abs(from - near);
                if (distance >= nearest)
                    continue;

                nearest = distance;
                var span = AdjustStroke(origin, length, near, far, change, scale);
                if (from == 0)
                    end = span.End;
                else
                    start = span.Start;
            }
        }

        private void DrawRunText(DrawingContext context, CachedTextRun run, Point origin)
        {
            if (run.Glyphs is not null)
                DrawGlyphs(context, run, origin + new Vector(_glyphOffset.X, TextOffsetY));
            else if (run.Text is not null)
                DrawCellText(context, run.Text, origin, run.Foreground, run);
        }

        private double TextOffsetY
        {
            get
            {
                var change = _drawingMetrics.FontBaselineFromBottom;
                if (change.IsNone)
                    return _glyphOffset.Y;

                var fromBottom = _fontCellHeight - _baseline;
                var adjusted = Math.Clamp(Adjust(change, fromBottom), 0, _fontCellHeight);
                return _glyphOffset.Y + Snap(fromBottom - adjusted, RenderScale);
            }
        }

        /// <summary>
        /// How far below a row's top <paramref name="text"/> is drawn for its baseline to be the grid's.
        /// </summary>
        /// <remarks>
        /// FormattedText is placed by its top edge and finds the baseline from the faces it draws. That is
        /// the grid's only when they share the regular face's line metrics: an italic that does not, or a
        /// fallback font, would put a shaped run above or below the glyph runs beside it.
        /// </remarks>
        private double ShapedTextOffsetY(FormattedText text) => TextOffsetY + (_baseline - text.Baseline);

        // Private-use icons, including the supplementary planes. Powerline separators
        // must still join their neighbours, even when the font draws them.
        internal static bool IsIcon(int codePoint) => codePoint is
            >= 0xE000 and <= 0xF8FF and not (>= 0xE0A0 and <= 0xE0D7)
            or >= 0xF0000 and <= 0xFFFFD or >= 0x100000 and <= 0x10FFFD;

        private bool LimitIcon(BufferCell cell) =>
            !_drawingMetrics.IconHeight.IsNone && cell.ClusterId == 0 && IsIcon(cell.CodePoint);

        // Measure once when building the run. Keep the natural size if it fits,
        // and shrink both axes together around the cell centre if it does not.
        private double IconScale(GlyphRun? glyphs, FormattedText? text)
        {
            double ink;
            try
            {
                ink = glyphs?.BuildGeometry()?.Bounds.Height ?? text?.Extent ?? 0;
            }
            catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
            {
                ink = 0;
            }
            // Some backends have advances but no outlines or ink extents.
            if (ink <= 0 || !double.IsFinite(ink))
                ink = text?.Height ?? _fontCellHeight;
            return FitIcon(ink, _fontCellHeight, _drawingMetrics.IconHeight, RenderScale);
        }

        internal static double FitIcon(double ink, double fontHeight, CellSizeAdjustment change, double scale)
        {
            if (change.IsNone || ink <= 0 || !double.IsFinite(ink))
                return 1;

            var maximum = Math.Max(1 / scale, Snap(Adjust(change, fontHeight), scale));
            return Math.Min(1, maximum / ink);
        }

        internal sealed record IconLayout(double Scale, FormattedText? Decorations);

        // An icon can shrink, but the decoration through its cell must meet the
        // adjoining text at both edges. Avalonia excludes trailing spaces from
        // a decoration, so use the grid's measurement glyph with transparent ink.
        private IconLayout? LayoutIcon(GlyphRun? glyphs, FormattedText? text, TextDecorationCollection? lines,
                                       int cells, Typeface typeface, IBrush foreground)
        {
            var scale = IconScale(glyphs, text);
            if (scale >= 1)
                return null;

            FormattedText? decorations = null;
            if (lines is not null)
            {
                decorations = new FormattedText(new string('W', cells), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, EffectiveFontSize, Brushes.Transparent);
                var strokes = new TextDecorationCollection();
                foreach (var line in lines)
                {
                    // A missing stroke normally inherits the glyph's brush. The
                    // built-in collections are shared, so never patch one in place.
                    strokes.Add(line.Stroke is not null ? line : new TextDecoration
                    {
                        Location = line.Location, Stroke = foreground,
                        StrokeThickness = line.StrokeThickness, StrokeThicknessUnit = line.StrokeThicknessUnit,
                        StrokeOffset = line.StrokeOffset, StrokeOffsetUnit = line.StrokeOffsetUnit,
                        StrokeDashArray = line.StrokeDashArray, StrokeDashOffset = line.StrokeDashOffset,
                        StrokeLineCap = line.StrokeLineCap,
                    });
                }
                decorations.SetTextDecorations(strokes);
            }
            return new IconLayout(scale, decorations);
        }

        private Matrix ScaleIcon(double factor, Point origin, double width)
        {
            var x = origin.X + width / 2;
            var y = origin.Y + TextOffsetY + _fontCellHeight / 2;
            return Matrix.CreateScale(factor, factor) * Matrix.CreateTranslation(x * (1 - factor), y * (1 - factor));
        }

        private bool AdjustUnderline =>
            !_drawingMetrics.UnderlineThickness.IsNone || !_drawingMetrics.UnderlinePosition.IsNone;

        // Both native decorations and the hand-drawn wave use the same snapped band.
        // A double line or a wave needs two strokes' worth of room around its centre.
        internal static (double Centre, double Thickness) DecorationBand(
            double originalCentre, double originalThickness, CellSizeAdjustment position,
            CellSizeAdjustment thickness, double height, double scale, bool triple)
        {
            var extent = Math.Max(1, Math.Floor(height * scale)) / scale;
            var limit = triple ? Math.Max(1, Math.Floor(extent * scale / 3)) / scale : extent;
            var stroke = AdjustLength(thickness, originalThickness, limit, scale);
            var band = Math.Min(extent, triple ? 3 * stroke : stroke);
            var top = Math.Clamp(Snap(Adjust(position, originalCentre) - band / 2, scale), 0, extent - band);
            return (top + band / 2, stroke);
        }

        private (double Offset, double Thickness) DecorationMetrics(
            TextDecorationLocation location, FontStyle style, FontWeight weight, bool pair = false)
        {
            var metrics = _drawingMetrics;
            var (position, thickness) = location switch
            {
                TextDecorationLocation.Overline => (metrics.OverlinePosition, metrics.OverlineThickness),
                TextDecorationLocation.Strikethrough => (metrics.StrikethroughPosition, metrics.StrikethroughThickness),
                _ => (metrics.UnderlinePosition, metrics.UnderlineThickness),
            };

            var centre = TextOffsetY + _baseline;
            var original = StyledUnderlineThicknessFor(style, weight);
            if (GlyphTypefaceFor(style, weight)?.Metrics is { DesignEmHeight: > 0 } font)
            {
                var unit = EffectiveFontSize / font.DesignEmHeight;
                centre += unit * (location switch
                {
                    TextDecorationLocation.Overline => font.Ascent,
                    TextDecorationLocation.Strikethrough => font.StrikethroughPosition,
                    _ => font.UnderlinePosition,
                });
                if (location == TextDecorationLocation.Strikethrough && font.StrikethroughThickness > 0)
                    original = font.StrikethroughThickness * unit;
            }

            var band = DecorationBand(centre, original, position, thickness, _charHeight, RenderScale, pair);
            return (band.Centre - centre, band.Thickness);
        }

        private static TextDecoration StrokeAt(TextDecorationLocation location, IBrush? brush,
                                               double offset, double thickness) => new()
        {
            Location = location, Stroke = brush,
            StrokeThicknessUnit = TextDecorationUnit.Pixel, StrokeThickness = thickness,
            StrokeOffsetUnit = TextDecorationUnit.Pixel, StrokeOffset = offset,
        };

        private TextDecorationCollection? OtherDecorations(BufferCell cell, FontStyle style, FontWeight weight)
        {
            if (ReferenceEquals(_drawingMetrics, TerminalDrawingMetrics.Default))
                return cell.GetTextDecorations();

            var over = cell.Attributes.IsOverline();
            var strike = cell.Attributes.IsStrikethrough();
            var m = _drawingMetrics;
            var adjustOver = over && (!m.OverlinePosition.IsNone || !m.OverlineThickness.IsNone);
            var adjustStrike = strike && (!m.StrikethroughPosition.IsNone || !m.StrikethroughThickness.IsNone);
            if (!adjustOver && !adjustStrike)
                return cell.GetTextDecorations();

            var lines = new TextDecorationCollection();
            if (over)
                lines.Add(Line(TextDecorationLocation.Overline, adjustOver));
            if (strike)
                lines.Add(Line(TextDecorationLocation.Strikethrough, adjustStrike));
            return lines;

            TextDecoration Line(TextDecorationLocation location, bool adjust)
            {
                if (!adjust)
                    return new TextDecoration { Location = location };
                var (offset, thickness) = DecorationMetrics(location, style, weight);
                return StrokeAt(location, null, offset, thickness);
            }
        }

        private double CursorStroke(double original, double limit, double scale)
            => _drawingMetrics.CursorThickness.IsNone ? Math.Min(original, limit)
                : AdjustLength(_drawingMetrics.CursorThickness, original, limit, scale);

        private void DrawHollowCursor(DrawingContext context, IBrush brush, Rect bounds, double scale)
        {
            // Keep the stroke inside the snapped bounds, leaving a hole whenever it can fit.
            var limit = Math.Floor((Math.Min(bounds.Width, bounds.Height) * scale - 1) / 2) / scale;
            if (limit <= 0)
            {
                context.FillRectangle(brush, bounds);
                return;
            }

            var stroke = AdjustLength(_drawingMetrics.CursorThickness, 1, limit, scale);
            context.DrawRectangle(new Pen(brush, stroke), bounds.Deflate(stroke / 2));
        }
    }
}
