using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Iciclecreek.Avalonia.Terminal;
using XTerm.Buffer;
using XTerm.Common;

namespace Iciclecreek.Terminal;

public partial class TerminalView
{
    private enum Highlight : byte { None, Search, Current, Selection }

    private TerminalCellColors _cellColors = new();
    private Highlight[] _rowHighlights = [];
    private bool _highlightCells;
    private sealed record HighlightedRow(object Stamp, Highlight[] Marks, FontRuns Runs, bool? BlinkPhase);
    private HighlightedRow?[] _highlightedRows = [];
    private (CellHighlight, CellHighlight, CellHighlight, IBrush, IBrush, IBrush) _highlightStyle;
    private int _colorViewport;

    private void BeginCellColors(int viewport)
    {
        _cellColors = CellColors;
        _colorViewport = viewport;
        _highlightCells = (_cellColors.Selection != default && _terminal.Selection.HasSelection)
            || ((_cellColors.Search != default || _cellColors.SearchCurrent != default) && _search?.Count > 0);

        if (!_highlightCells)
        {
            if (_highlightedRows.Length != 0)
            {
                _highlightedRows = [];
                _highlightStyle = default;
            }
            return;
        }

        // Bound transient layouts to the viewport. Changes to padding or fill
        // opacity do not affect the foreground or shaping of a selected run.
        var style = (_cellColors.Selection, _cellColors.Search, _cellColors.SearchCurrent,
            SelectionBrush, SearchHighlightBrush, SearchCurrentBrush);
        if (_highlightedRows.Length != _terminal.Rows || _highlightStyle != style)
        {
            _highlightedRows = new HighlightedRow?[_terminal.Rows];
            _highlightStyle = style;
        }
    }

    private FontRuns? HighlightedRuns(BufferLine line, int screenY, Highlight[] marks)
    {
        if ((uint)screenY < _highlightedRows.Length && _highlightedRows[screenY] is { } saved
            && (saved.BlinkPhase == null || saved.BlinkPhase == _cursorBlinkOn)
            && ReferenceEquals(line.Cache, saved.Stamp) && line.Length == saved.Marks.Length
            && saved.Marks.AsSpan().SequenceEqual(marks.AsSpan(0, line.Length)))
            return saved.Runs;
        return null;
    }

    // Only blinking rows depend on the phase. A cursor blink must not
    // invalidate a whole screen of selected text.
    private bool? HighlightBlinkPhase(BufferLine line)
    {
        for (int i = 0; i < line.Length; i++)
            if (line[i].Attributes.IsBlink())
                return _cursorBlinkOn;
        return null;
    }

    private CellHighlight SearchColors(int matchId) =>
        matchId == _currentMatchId ? _cellColors.SearchCurrent : _cellColors.Search;

    // The selected columns of an absolute row, widened to whole glyphs.
    private bool SelectedColumns(int row, int cols, BufferLine? line, out int left, out int right)
    {
        left = right = 0;
        if (!_terminal.Selection.TryGetSelection(out var range)
            || !range.TryGetRowSpan(row, cols, out left, out right))
            return false;

        // Both ends are inclusive. A selection can touch just one half of a wide glyph.
        if (line != null)
        {
            if (left > 0 && line.GetWidth(left) == 0 && line.GetWidth(left - 1) == 2)
                left--;
            right = Math.Min(cols - 1, right + Math.Max(1, line.GetWidth(right)) - 1);
        }
        return true;
    }

    // Scratch for one row. Highlighted runs never go into the content cache, so navigating
    // matches or dragging a selection cannot leave stale colours or flush the scrollback.
    private Highlight[]? HighlightsFor(BufferLine line, int screenY, bool sized = false)
    {
        if (!_highlightCells || screenY >= _terminal.Rows)
            return null;

        int row = _colorViewport + screenY;
        int cols = Math.Min(_terminal.Cols, line.Length);
        var hits = _search is null ? default : _search.HitsOnRow(row);
        int left = 0, right = 0;
        bool selected = _cellColors.Selection != default && SelectedColumns(row, cols, line, out left, out right);
        if (!selected && hits.IsEmpty)
            return null;

        if (_rowHighlights.Length < line.Length)
            _rowHighlights = new Highlight[line.Length];
        else
            Array.Clear(_rowHighlights, 0, line.Length);

        bool marked = selected;
        foreach (var hit in hits)
        {
            if (SearchColors(hit.MatchId) == default ||
                !ClampSpanToGrid(hit.Column, hit.EndColumn, cols, out int first, out int last))
                continue;
            var kind = hit.MatchId == _currentMatchId ? Highlight.Current : Highlight.Search;
            Array.Fill(_rowHighlights, kind, first, last - first);
            marked = true;
        }
        if (selected)
            Array.Fill(_rowHighlights, Highlight.Selection, left, right - left + 1);
        // A deferred OSC 66 block owns the highlight below its anchor.
        // Painting it on the blank row too would double its alpha.
        if (!sized && marked)
            foreach (var draw in _sizedBlockDraws)
                if (draw.ScreenY < screenY && screenY < draw.ScreenY + draw.Run.Rows && draw.Run.Column < cols)
                    Array.Clear(_rowHighlights, draw.Run.Column, Math.Min(cols, draw.Run.EndColumn) - draw.Run.Column);
        return marked ? _rowHighlights : null;
    }

    private IBrush? HighlightBrush(Highlight kind, ref IBrush foreground, IBrush background)
    {
        if (kind == Highlight.None)
            return null;

        var (colors, brush) = kind switch
        {
            Highlight.Selection => (_cellColors.Selection, SelectionBrush),
            Highlight.Current => (_cellColors.SearchCurrent, SearchCurrentBrush),
            _ => (_cellColors.Search, SearchHighlightBrush)
        };
        var fill = colors.Background?.Resolve(foreground, background) ?? brush;
        foreground = colors.Foreground?.Resolve(foreground, background) ?? foreground;
        return fill;
    }

    private IBrush ResolveCursorBrush(BufferCell cell, CellColor color)
    {
        var background = cell.GetBackgroundBrush(_palette, Background);
        var foreground = cell.GetForegroundBrush(_palette, Foreground, _boldIsBright, faintOpacity: 1);
        return cell.Attributes.IsInverse() != _terminal.ReverseVideo
            ? color.Resolve(background, foreground) : color.Resolve(foreground, background);
    }

    private Color CursorFillColor(BufferLine? line, int column)
    {
        var host = CursorColor;
        if (_cellColors.Cursor is not { } cursor || line == null || (uint)column >= line.Length)
            return host;

        // A continuation has no independent ink. Keep the caret's geometry at
        // its actual position but use the colours of the glyph spanning it.
        if (column > 0 && line.GetWidth(column) == 0 && line.GetWidth(column - 1) == 2)
            column--;
        if (ResolveCursorBrush(line[column], cursor) is not ISolidColorBrush solid)
            return host;

        var rgb = solid.Color;
        return Color.FromArgb(host.A, rgb.R, rgb.G, rgb.B);
    }

    private IBrush CursorTextBrush(BufferCell cell)
    {
        if (_cellColors.CursorText is { } text)
            return ResolveCursorBrush(cell, text);

        var accent = _terminal.Options.Theme.CursorAccent;
        if (ColorSpec.TryParse(accent, out int rgb))
            return new ImmutableSolidColorBrush(BufferCellExtensions.FromRgb(rgb));
        return accent is not null && Color.TryParse(accent, out var color)
            ? new ImmutableSolidColorBrush(color) : cell.GetBackgroundBrush(_palette, Background);
    }

    // GetLine checks Length, then indexes the circular list. CSI 3 J can
    // shorten the list between those operations, even after our viewport check.
    private BufferLine? LiveLineAt(TerminalBuffer buffer, int absolute)
    {
        try
        {
            return (uint)absolute < buffer.Length ? buffer.GetLine(absolute) : null;
        }
        catch (IndexOutOfRangeException)
        {
            RequestPaint();
            return null;
        }
    }

    private BufferLine?[] _surfaceAnchors = [];

    // Resolve tall OSC 66 blocks once per row. TryGetSizedRunCovering indexes
    // live scrollback directly, so use the same guarded reads as the row pass.
    private BufferLine?[] SurfaceAnchors(TerminalBuffer buffer, int absolute, int cols)
    {
        // Contention does not mean the cells below a block are empty. Read
        // the bounded list through a local reference without taking the PTY lock.
        if (_surfaceAnchors.Length < cols)
            _surfaceAnchors = new BufferLine?[cols];
        else
            Array.Clear(_surfaceAnchors, 0, cols);

        // Nearest anchor wins. A row may be cleared during this walk.
        for (int above = Math.Min(TextSizing.MaxScale - 1, absolute); above > 0; above--)
        {
            var anchor = LiveLineAt(buffer, absolute - above);
            if (anchor == null || !anchor.HasSizedRuns)
                continue;
            var runs = anchor.SizedRuns;
            for (int i = 0; i < runs.Count; i++)
            {
                LineSizedRun run;
                try { run = runs[i]; }
                catch (ArgumentOutOfRangeException)
                {
                    RequestPaint();
                    break;
                }
                if (run.Rows > above && ClampSpanToGrid(run.Column, run.EndColumn, cols, out int first, out int end))
                    Array.Fill(_surfaceAnchors, anchor, first, end - first);
            }
        }
        return _surfaceAnchors;
    }

    private double _cellOpacity = 1;
    private bool _paintSurfaceUnderCells;

    private void FillCellBackground(DrawingContext context, IBrush brush, Rect rect)
    {
        if (_cellOpacity < 1 && brush is ISolidColorBrush solid && BufferCellExtensions.IsFullyOpaque(brush))
            brush = new ImmutableSolidColorBrush(solid.Color, _cellOpacity);
        context.FillRectangle(brush, rect);
    }

    // Two half-transparent fills over one another produce 75% opacity. Leave holes for
    // explicit backgrounds so each pixel sees just one fill, including on doubled rows.
    private void PaintSurface(DrawingContext context, IBrush? surface, CapturedFrame? frame, double scale)
    {
        // Only the original surface policy decides where to leave gaps. A cell
        // override must still composite over an opaque or non-solid background.
        var enabled = _cellColors.ApplyBackgroundOpacityToCells;
        var surfaceOpacity = enabled && surface is ISolidColorBrush solid
            ? solid.Opacity * solid.Color.A / 255.0 : 1;
        _cellOpacity = enabled && _cellColors.CellBackgroundOpacity is double opacity && double.IsFinite(opacity)
            ? Math.Clamp(opacity, 0, 1) : surfaceOpacity;

        if (surface == null)
            return;
        _paintSurfaceUnderCells = surfaceOpacity >= 1 || _charHeight <= 0 || _charWidth <= 0;
        if (_paintSurfaceUnderCells)
        {
            context.FillRectangle(surface, new Rect(Bounds.Size));
            return;
        }

        var buffer = _terminal.Buffer;
        var gutter = Math.Max(0, GutterWidth);
        double y = 0;
        int rows = _terminal.Rows;
        for (int row = 0; row < rows + (_statusLine == null ? 0 : 1); row++)
        {
            int absolute = _colorViewport + row;
            var line = row == rows ? _statusLine : frame?.LineAt(absolute) ?? LiveLineAt(buffer, absolute);
            double bottom = Math.Min(Bounds.Height, Snap((row + 1) * _charHeight, scale));
            double left = 0;
            // On a stable text row the cached runs are already ordered and include the
            // same fills that PaintRowBackgrounds will replay. Images can overlap and
            // a sized block can hang down from another row, so keep those on the slow path.
            if (!_terminal.ReverseVideo && !buffer.HasMultiRowSizedRuns &&
                line is { HasImages: false, Cache: List<CachedTextRun> runs })
            {
                foreach (var run in runs)
                    if (run.Background != null)
                        LeaveGap(run.StartX, run.StartX + run.CellCount, 1);
            }
            else if (line != null)
            {
                int factor = line.LineAttribute == LineAttribute.Normal ? 1 : 2;
                int cols = Math.Min(line.Length, (_terminal.Cols + factor - 1) / factor);
                var anchors = row != rows && buffer.HasMultiRowSizedRuns
                    ? SurfaceAnchors(buffer, absolute, cols) : null;
                for (int x = 0; x < cols;)
                {
                    var source = anchors?[x] ?? line;

                    var cell = source[x];
                    int end = x + Math.Max(1, cell.Width);
                    if (cell.Width > 0 && (_terminal.ReverseVideo || cell.Attributes.IsInverse()
                        || cell.GetBackgroundColor(_palette).HasValue))
                        LeaveGap(x, end, factor);
                    x = end;
                }
            }
            if (left < Bounds.Width)
                context.FillRectangle(surface, new Rect(left, y, Bounds.Width - left, bottom - y));
            y = bottom;

            void LeaveGap(int first, int end, int factor)
            {
                double start = Math.Min(Bounds.Width, gutter + factor * Snap(first * _charWidth, scale));
                if (start > left)
                    context.FillRectangle(surface, new Rect(left, y, start - left, bottom - y));
                left = gutter + factor * Snap(end * _charWidth, scale);
            }
        }
        if (y < Bounds.Height)
            context.FillRectangle(surface, new Rect(0, y, Bounds.Width, Bounds.Height - y));
    }
}
