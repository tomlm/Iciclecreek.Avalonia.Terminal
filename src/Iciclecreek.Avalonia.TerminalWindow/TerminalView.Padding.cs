using System;
using Avalonia;
using Avalonia.Media;
using Iciclecreek.Avalonia.Terminal;
using XTerm.Buffer;
using XTerm.Common;

namespace Iciclecreek.Terminal;

public partial class TerminalView
{
    private PaddingEdges? _paddingEdges;

    internal static bool HasPrompt(BufferLine? line) => HasMark(line, ShellIntegrationMark.PromptStart);

    private static bool HasPowerline(string text) =>
        text.AsSpan().IndexOfAnyInRange('\uE0A0', '\uE0D7') >= 0;

    // Record only the perimeter, as each path paints its resolved backgrounds. A later
    // read of the live buffer could already belong to the next frame.
    private sealed class PaddingEdges
    {
        private IBrush?[] _top = [], _bottom = [], _left = [], _right = [];
        private bool _always, _skipTop, _skipBottom, _doubleTop, _doubleBottom;
        private Rect _outer;
        private int _firstRow, _lastRow, _firstCol, _lastCol;
        private double _gutter;
        public Rect Inner { get; private set; }

        public PaddingEdges Begin(TerminalView view, TerminalPaddingFill fill, double scale, CapturedFrame? frame)
        {
            int cols = view._terminal.Cols;
            int rows = view._terminal.Rows + (view._statusLine == null ? 0 : 1);
            Reset(ref _top, cols);
            Reset(ref _bottom, cols);
            Reset(ref _left, rows);
            Reset(ref _right, rows);
            _always = fill.ExtendAlways || (frame?.IsAlternate ?? view._terminal.IsAlternateBufferActive);
            _doubleTop = _doubleBottom = false;
            _gutter = Math.Max(0, view.GutterWidth);
            _outer = fill.OuterBounds;
            Inner = VisibleGrid(view, fill, rows, scale, out _firstCol, out _lastCol, out _firstRow, out _lastRow);
            _skipTop = _firstRow == 0 && frame is { TopPrompt: true } && frame.Lines[0] != null;
            _skipBottom = _lastRow == rows - 1 && view._statusLine == null &&
                frame is { BottomPrompt: true } && frame.Lines[^1] != null;
            return this;

            static void Reset(ref IBrush?[] edge, int length)
            {
                if (edge.Length != length)
                    edge = new IBrush?[length];
                else
                    Array.Clear(edge);
            }
        }

        // Selection capture continues outside the input clip. Use the same
        // snapped cells as the edge paint, including partly visible cells.
        public static Rect VisibleGrid(TerminalView view, TerminalPaddingFill fill, int rows, double scale,
            out int firstCol, out int lastCol, out int firstRow, out int lastRow)
        {
            int cols = view._terminal.Cols;
            double gutter = Math.Max(0, view.GutterWidth);
            var grid = new Rect(0, 0, gutter + Snap(cols * view._charWidth, scale), Snap(rows * view._charHeight, scale));
            var inner = fill.InnerClip.Intersect(fill.OuterBounds).Intersect(grid).Intersect(new Rect(view.Bounds.Size));
            firstRow = firstCol = 0;
            lastRow = rows - 1;
            lastCol = cols - 1;
            while (firstRow < lastRow && Snap((firstRow + 1) * view._charHeight, scale) <= inner.Top) firstRow++;
            while (lastRow > firstRow && Snap(lastRow * view._charHeight, scale) >= inner.Bottom) lastRow--;
            while (firstCol < lastCol && gutter + Snap((firstCol + 1) * view._charWidth, scale) <= inner.Left) firstCol++;
            while (lastCol > firstCol && gutter + Snap(lastCol * view._charWidth, scale) >= inner.Right) lastCol--;
            return inner;
        }

        public bool CheckRow(int row, BufferLine line)
        {
            if (row != _firstRow && row != _lastRow)
                return false;

            bool doubled = line.LineAttribute != LineAttribute.Normal;
            if (row == _firstRow) _doubleTop = doubled;
            if (row == _lastRow) _doubleBottom = doubled;
            if (_always)
                return false;
            if (HasPrompt(line))
                SkipVertical(row);
            return true;
        }

        public void SkipVertical(int row)
        {
            if (row == _firstRow) _skipTop = true;
            if (row == _lastRow) _skipBottom = true;
        }

        public void Record(int row, int column, int width, IBrush? fill)
        {
            if ((uint)row >= _left.Length || (uint)column >= _top.Length)
                return;
            width = Math.Min(width, _top.Length - column);
            if (column <= _firstCol && column + width > _firstCol) _left[row] = fill;
            if (column <= _lastCol && column + width > _lastCol) _right[row] = fill;
            if (row == _firstRow) Array.Fill(_top, fill, column, width);
            if (row == _lastRow) Array.Fill(_bottom, fill, column, width);
        }

        public void RecordSized(int row, int column, int width, int height, IBrush? fill, BufferCell cell)
        {
            for (int y = Math.Max(0, row); y < Math.Min(row + height, _left.Length); y++)
            {
                Record(y, column, width, fill);
                if (!_always && cell.CodePoint is >= 0xE0A0 and <= 0xE0D7)
                    SkipVertical(y);
            }
        }

        public void Paint(TerminalView view, DrawingContext context, IBrush? surface, double scale)
        {
            if (_top.Length == 0 || _left.Length == 0 || Inner.Width <= 0 || Inner.Height <= 0)
                return;

            // Side strips stop at the grid's top and bottom. Only vertical strips
            // own the corners, so a translucent brush is never composited twice.
            for (int row = _firstRow; row <= _lastRow; row++)
            {
                var y = Math.Max(Inner.Top, Snap(row * view._charHeight, scale));
                var end = Math.Min(Inner.Bottom, Snap((row + 1) * view._charHeight, scale));
                Fill(_gutter > 0 ? null : _left[row], _outer.Left, y, Inner.Left, end);
                Fill(_right[row], Inner.Right, y, _outer.Right, end);
            }
            Vertical(_top, _outer.Top, Inner.Top, _skipTop, _doubleTop);
            Vertical(_bottom, Inner.Bottom, _outer.Bottom, _skipBottom, _doubleBottom);

            void Vertical(IBrush?[] edge, double top, double bottom, bool skip, bool doubled)
            {
                if (bottom <= top)
                    return;
                if (!_always && (skip || Array.IndexOf(edge, null) >= 0))
                {
                    Fill(null, _outer.Left, top, _outer.Right, bottom);
                    return;
                }

                double left = _outer.Left;
                if (_gutter > 0)
                {
                    Fill(null, left, top, _gutter, bottom);
                    left = _gutter;
                }
                int factor = doubled ? 2 : 1;
                for (int first = _firstCol; first <= _lastCol;)
                {
                    int end = first + 1;
                    while (end <= _lastCol && ReferenceEquals(edge[end], edge[first]))
                        end++;
                    var right = end > _lastCol ? _outer.Right
                        : _gutter + factor * Snap(end * view._charWidth / factor, scale);
                    Fill(edge[first], left, top, right, bottom);
                    left = right;
                    first = end;
                }
            }

            void Fill(IBrush? brush, double left, double top, double right, double bottom)
            {
                left = Math.Max(left, _outer.Left);
                top = Math.Max(top, _outer.Top);
                right = Math.Min(right, _outer.Right);
                bottom = Math.Min(bottom, _outer.Bottom);
                if (right <= left || bottom <= top)
                    return;
                var rect = new Rect(left, top, right - left, bottom - top);
                // Match the surface beneath a translucent edge cell in the grid.
                if (surface != null && (brush == null || (view._paintSurfaceUnderCells &&
                    (view._cellOpacity < 1 || !BufferCellExtensions.IsFullyOpaque(brush)))))
                    context.FillRectangle(surface, rect);
                if (brush != null)
                    view.FillCellBackground(context, brush, rect);
            }
        }
    }
}
