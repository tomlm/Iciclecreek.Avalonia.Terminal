using System;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Selection;

namespace Iciclecreek.Terminal;

/// <summary>Which rows to include in a <see cref="TerminalSnapshot"/>.</summary>
public enum TerminalSnapshotScope
{
    /// <summary>The visible rows, including any scrollback currently on screen.</summary>
    Viewport,
    /// <summary>The whole active buffer, including scrollback.</summary>
    Buffer,
    /// <summary>Only the rows touched by the selection.</summary>
    Selection,
    /// <summary>No rows. Use this to check selection or keyboard state cheaply.</summary>
    Metadata
}

/// <summary>
/// A point-in-time view of terminal text and attributes. Live rows are copied at capture.
/// History is copied one row at a time by <see cref="GetLine"/> and can expire.
/// </summary>
public sealed class TerminalSnapshot
{
    private readonly record struct Row(BufferLine Line, long? Version, bool Wrapped);

    private readonly object _terminalLock;
    private readonly Row[] _rows;

    private TerminalSnapshot(object terminalLock, XTerm.Terminal terminal, SelectionRange? selection,
        int first, Row[] rows)
    {
        _terminalLock = terminalLock;
        _rows = rows;
        FirstRow = first;
        Cols = terminal.Cols;
        Selection = selection;
        Colors = terminal.Colors.Take();
        KeyboardLocked = terminal.KeyboardLocked;
    }

    /// <summary>Absolute buffer index of the first captured row.</summary>
    public int FirstRow { get; }

    /// <summary>Number of consecutive rows, in their original order.</summary>
    public int RowCount => _rows.Length;

    /// <summary>Column count at capture, for selection spans.</summary>
    public int Cols { get; }

    /// <summary>Selection in absolute buffer coordinates, or null if absent or a screen switch is pending.</summary>
    public SelectionRange? Selection { get; }

    /// <summary>The immutable palette and default colours at capture.</summary>
    public ColorSnapshot Colors { get; }

    /// <summary>Whether the emulator had locked the keyboard at capture.</summary>
    public bool KeyboardLocked { get; }

    // Called under the same monitor used for subsequent history reads.
    internal static TerminalSnapshot? Capture(object terminalLock, XTerm.Terminal terminal,
        TerminalSnapshotScope scope, bool selectionCurrent)
    {
        var buffer = terminal.Buffer;
        SelectionRange? selection = selectionCurrent && terminal.Selection.TryGetSelection(out var selected)
            ? selected : null;
        var (first, count) = scope switch
        {
            TerminalSnapshotScope.Viewport => (buffer.ViewportY, terminal.Rows),
            TerminalSnapshotScope.Buffer => (0, buffer.Length),
            TerminalSnapshotScope.Selection when selection is { } range => (range.StartY, range.EndY - range.StartY + 1),
            TerminalSnapshotScope.Selection => (0, -1),
            TerminalSnapshotScope.Metadata => (0, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
        if (first < 0 || count < 0 || count > buffer.Length - first)
            return null;

        var rows = new Row[count];
        for (int i = 0; i < count; i++)
        {
            int y = first + i;
            if (buffer.GetLine(y) is not { } line)
                return null;
            rows[i] = y < buffer.BaseY
                ? new Row(line, line.Version, line.IsWrapped)
                : new Row(Copy(line), null, line.IsWrapped);
        }
        return new TerminalSnapshot(terminalLock, terminal, selection, first, rows);
    }

    /// <summary>
    /// Reads an absolute row in the captured buffer. Returns null outside the capture or if
    /// the history line was rewritten or recycled. Discard an incomplete export in that case.
    /// </summary>
    /// <remarks>
    /// Treat the returned cells as read-only. Live copies belong to this snapshot. For history
    /// only the version check and copy run under the reader's monitor.
    /// </remarks>
    public BufferLine? GetLine(int row)
    {
        if (row < FirstRow || row - FirstRow >= _rows.Length)
            return null;

        var entry = _rows[row - FirstRow];
        if (entry.Version is not long version)
            return entry.Line;

        lock (_terminalLock)
        {
            if (entry.Line.Version != version)
                return null;

            var copy = Copy(entry.Line);
            // Changing just the wrap flag does not advance BufferLine.Version.
            copy.IsWrapped = entry.Wrapped;
            return copy;
        }
    }

    private static BufferLine Copy(BufferLine line)
    {
        var copy = line.Clone();
        copy.Cache = null;
        return copy;
    }
}
