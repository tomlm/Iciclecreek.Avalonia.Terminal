using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Threading;
using Iciclecreek.Avalonia.Terminal;
using Porta.Pty;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using XTerm.Buffer;
using XTerm.Events;
using XT = global::XTerm;

namespace Iciclecreek.Terminal
{

    public partial class TerminalView
    {
        /// <summary>
        /// Return the view to the tail and resume following — what a host's "jump to bottom" affordance
        /// calls, and what typing does by default. A no-op in the alternate buffer, which has no scrollback
        /// of its own, and when <see cref="AutoScrollToBottom"/> is off.
        /// </summary>
        /// <remarks>
        /// <para>Public because a terminal that can pause its follow needs a way to resume it on demand, and
        /// the paired affordance — a button that appears once the user scrolls away — is the usual way that
        /// is surfaced. A host can get most of the way there with <c>ViewportY = MaxScrollback</c>; what this
        /// adds is the two guards, so the button does nothing rather than something surprising in the
        /// alternate buffer or with auto-scroll off.</para>
        /// <para>Deliberately NOT called from <c>SendToPtyAsync</c>. That writer is not limited to typed
        /// input — it also carries mouse-tracking reports, terminal query responses and focus notifications
        /// — so resuming there means merely moving the mouse over a mouse-reporting app snaps a user who is
        /// reading scrollback back to the bottom. Only the keyboard entry points call it.</para>
        /// </remarks>
        public void FollowTail()
        {
            if (!_autoScroll || _terminal == null || _terminal.IsAlternateBufferActive)
                return;

            _followBottom = true;

            // Through the ViewportY PROPERTY, not Buffer.ScrollToBottom(), so the change notification is
            // raised and a host scrollbar does not keep showing a stale position until something unrelated
            // moves the viewport again.
            var max = MaxScrollback;
            if (ViewportY < max)
                ViewportY = max;
        }

        private (TerminalBuffer Buffer, long Top, bool CheckRows)? _normalBaseline;
        private (BufferLine? Line, long Version)[] _normalRows = [];

        // Sample before writing on the normal screen, or at the first return to it
        // when starting on the alternate screen. Later switches must not erase
        // evidence of output earlier in the same read.
        private void NoteNormalReturn()
        {
            if (_normalBaseline != null)
                return;

            var buffer = _terminal.Buffer;
            _followBottom = _autoScroll && buffer.IsAtBottom;
            bool checkRows = _autoScroll && !_followBottom &&
                _scrollToBottomTriggers.HasFlag(ScrollToBottomTriggers.Output);
            _normalBaseline = (buffer, buffer.TrimmedLines + buffer.ViewportY, checkRows);
            if (!checkRows)
                return;

            // Only a parked reader with Output enabled needs to distinguish a
            // bare switch from a write. A restore alone can move the cursor.
            if (_normalRows.Length != _terminal.Rows)
                _normalRows = new (BufferLine?, long)[_terminal.Rows];
            for (int i = 0; i < _normalRows.Length; i++)
            {
                var line = buffer.GetLine(buffer.YBase + i);
                _normalRows[i] = (line, line?.Version ?? 0);
            }
        }

        private bool LiveRowsChanged(TerminalBuffer buffer)
        {
            for (int i = 0; i < _normalRows.Length; i++)
            {
                var line = buffer.GetLine(buffer.YBase + i);
                if (line != _normalRows[i].Line || (line?.Version ?? 0) != _normalRows[i].Version)
                    return true;
            }
            return false;
        }

        private (int Max, int Y, bool Alternate, long Top) BeginOutput()
        {
            _normalBaseline = null;
            bool alternate = _terminal.IsAlternateBufferActive;
            if (alternate)
                _followBottom = true;
            else
                NoteNormalReturn();

            var y = _terminal.Buffer.ViewportY;
            return (MaxScrollback, y, alternate, _terminal.Buffer.TrimmedLines + y);
        }

        private void ApplyOutputScroll(long top, bool wasAlternate)
        {
            var baseline = _normalBaseline;
            _normalBaseline = null;
            if (baseline is { } normal)
            {
                // A read can end on the alternate screen. Apply normal output to
                // its own buffer so the next read can restore the right viewport.
                var buffer = normal.Buffer;
                if (!_autoScroll)
                {
                    var normalTop = wasAlternate ? normal.Top : top;
                    buffer.ViewportY = (int)Math.Clamp(normalTop - buffer.TrimmedLines, 0, buffer.YBase);
                }
                else if (_followBottom || (normal.CheckRows && LiveRowsChanged(buffer)))
                    buffer.ScrollToBottom();

                if (normal.CheckRows)
                    Array.Clear(_normalRows);
            }
            _followBottom = _terminal.IsAlternateBufferActive || (_autoScroll && _terminal.Buffer.IsAtBottom);
        }

        /// <summary>Scroll the scrollback up by one screenful. Clamped at the top.</summary>
        /// <remarks>
        /// What Shift+Page Up does (Cmd+Page Up on macOS); public so a host can put the same action on a
        /// menu or a button. Nothing happens in the alternate buffer, which has no scrollback to show.
        /// </remarks>
        public void ScrollPageUp() => ScrollLines(-Math.Max(1, ViewportLines));

        /// <summary>Scroll the scrollback down by one screenful. Clamped at the live output.</summary>
        /// <remarks>What Shift+Page Down does (Cmd+Page Down on macOS).</remarks>
        public void ScrollPageDown() => ScrollLines(Math.Max(1, ViewportLines));

        /// <summary>Scroll to the oldest line in the scrollback.</summary>
        /// <remarks>What Ctrl+Shift+Home does (Cmd+Home on macOS).</remarks>
        public void ScrollToTop() => ScrollLines(int.MinValue);

        /// <summary>
        /// Scroll back to the live output. Unlike <see cref="FollowTail"/> this moves the view whether or not
        /// <see cref="AutoScrollToBottom"/> is on: it is an explicit request, not a resumption.
        /// </summary>
        /// <remarks>What Ctrl+Shift+End does (Cmd+End on macOS).</remarks>
        public void ScrollToBottom() => ScrollLines(int.MaxValue);

        private void ScrollLines(int delta)
        {
            if (_terminal == null)
                return;

            // Saturating rather than overflowing, so the two edge-seekers can hand in the int extremes.
            long target = (long)ViewportY + delta;
            int clamped = (int)Math.Clamp(target, 0, Math.Max(0, MaxScrollback));
            if (clamped != ViewportY)
                ViewportY = clamped;
        }

        /// <summary>
        /// A multiplier on <see cref="FontSize"/>: 1.0 draws at the configured size, 1.2 a fifth larger, and so
        /// on. Clamped to 0.5–3.0. The grid re-measures and the process is told its new size, exactly as if
        /// <see cref="FontSize"/> itself had changed.
        /// </summary>
        /// <remarks>
        /// <para>Separate from <see cref="FontSize"/> on purpose. That property is configuration — usually
        /// template-bound from a <see cref="TerminalControl"/> or a <see cref="TerminalWindow"/> — and a
        /// keystroke that overwrote it would sever the binding, so the host's next change would never
        /// arrive. Zoom is view state, like <see cref="ViewportY"/>: it sits on top of whatever the host
        /// configured and goes back to 1.0 with <see cref="ResetZoom"/>.</para>
        /// <para>What Ctrl+Plus, Ctrl+Minus and Ctrl+0 drive (Cmd on macOS); see
        /// <see cref="TerminalKeyGestures"/>.</para>
        /// </remarks>
        public double Zoom
        {
            get => _zoom;
            set
            {
                var clamped = double.IsNaN(value) ? 1.0 : Math.Clamp(value, MinZoom, MaxZoom);
                SetAndRaise(ZoomProperty, ref _zoom, clamped);
            }
        }

        private double _zoom = 1.0;

        private const double MinZoom = 0.5;
        private const double MaxZoom = 3.0;
        private const double ZoomStep = 0.1;

        /// <summary>The font size actually drawn and measured: <see cref="FontSize"/> × <see cref="Zoom"/>.</summary>
        private double EffectiveFontSize => FontSize * _zoom;

        /// <summary>Make the text a tenth of the configured size larger, up to three times it.</summary>
        public void ZoomIn() => Zoom = Math.Round(Zoom + ZoomStep, 2);

        /// <summary>Make the text a tenth of the configured size smaller, down to half of it.</summary>
        public void ZoomOut() => Zoom = Math.Round(Zoom - ZoomStep, 2);

        /// <summary>Back to the configured <see cref="FontSize"/>.</summary>
        public void ResetZoom() => Zoom = 1.0;

        /// <summary>
        /// Searches the scrollback and highlights every match.
        /// </summary>
        /// <remarks>
        /// <para>Cheap enough to call per keystroke -- measured at 3.7 ms over 10,000 lines, allocating
        /// nothing -- so a find box can search as the user types and leave debouncing for buffers
        /// large enough to need it.</para>
        /// <para>Holds the terminal lock for the whole scan, so output waits for it too. At about
        /// 0.2 µs a row that is 21 ms over 100,000 lines and 210 ms over a million; for scrollback that
        /// size, <see cref="FindInBufferAsync"/> searches off the UI thread instead. Cancels a search
        /// that one has in flight.</para>
        /// </remarks>
        /// <returns>How many matches, capped at <see cref="XT.Search.BufferSearch.MaxHits"/>.</returns>
        public int FindInBuffer(string needle, XT.Search.SearchOptions options = default)
        {
            CancelSearchInFlight();

            // Under the lock because the reader writes under it: Find walks the rows the reader is
            // rewriting, and without the lock a search during output read lines mid-write. The UI
            // thread already takes this lock (ClearScreen, CurrentLineText), and the reader never
            // waits on the UI thread unbounded while holding it, so this cannot deadlock.
            int count;
            lock (_terminalLock)
            {
                _search ??= new XT.Search.BufferSearch(_terminal);
                count = _search.Find(needle, options);
            }

            _currentMatchId = -1;
            InvalidateVisual();
            return count;
        }

        /// <summary>
        /// Searches the scrollback off the UI thread, and highlights every match once it is done.
        /// </summary>
        /// <remarks>
        /// <para>For scrollback too large for <see cref="FindInBuffer"/>: this runs on the thread pool,
        /// holding the terminal lock for 4,096 rows at a time (about a millisecond) and letting go in
        /// between, so the reader waits at most one slice and the UI thread never waits at all.</para>
        /// <para>Output keeps arriving while it runs. Lines trimmed off the top mid-scan shift what was
        /// already found, and a switch to or from the alternate screen or a resize starts the scan
        /// again, since the rows it had no longer mean what they did.</para>
        /// <para>The result replaces the current one on the UI thread, leaving it as
        /// <see cref="FindInBuffer"/> would: <see cref="SearchHitCount"/>, <see cref="SearchTruncated"/>,
        /// and no match chosen. A newer search of either kind, <see cref="ClearSearch"/>, or the view
        /// unloading cancels it, and a cancelled search publishes nothing. Call it on the UI thread.</para>
        /// <para>An invalidated scan restarts from the top, so a buffer that keeps resizing or switching
        /// screens -- a long window drag over a huge scrollback -- delays the result until it settles.
        /// The call stays cancellable throughout, and a caller that searches again on each change
        /// supersedes the old search anyway.</para>
        /// </remarks>
        /// <returns>How many matches, capped at <see cref="XT.Search.BufferSearch.MaxHits"/>. Cancelled
        /// when superseded, cleared, or <paramref name="cancellationToken"/> fires first.</returns>
        public Task<int> FindInBufferAsync(string needle, XT.Search.SearchOptions options = default,
                                           CancellationToken cancellationToken = default)
        {
            CancelSearchInFlight();

            // NOT under the lock: taking it here would make the UI thread wait out whatever chunk the
            // reader is writing. Nothing here needs it. The scan binds to the buffer in its first Next,
            // which does hold the lock; the constructor only seeds a buffer and trim mark that Apply
            // and Find each record afresh; and _search is only ever written on the UI thread.
            var search = _search ??= new XT.Search.BufferSearch(_terminal);

            var inFlight = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _searchInFlight = inFlight;
            return FindInSlicesAsync(search, needle ?? string.Empty, options, inFlight);
        }

        /// <summary>Rows <see cref="FindInBufferAsync"/> searches per hold of the terminal lock.</summary>
        internal const int SearchSliceRows = 4096;

        /// <summary>
        /// Test seam: raised on the scanning thread after each slice of <see cref="FindInBufferAsync"/>,
        /// with the terminal lock released. The argument says whether that slice was the last.
        /// </summary>
        internal Action<bool>? SearchSliceScanned;

        /// <summary>The <see cref="FindInBufferAsync"/> still allowed to publish. UI thread only.</summary>
        private CancellationTokenSource? _searchInFlight;

        /// <summary>Test seam: the source of the search still allowed to publish, if any.</summary>
        internal CancellationTokenSource? SearchInFlight => _searchInFlight;

        private async Task<int> FindInSlicesAsync(XT.Search.BufferSearch search, string needle,
                                                  XT.Search.SearchOptions options, CancellationTokenSource inFlight)
        {
            var token = inFlight.Token;
            try
            {
                var scan = await Task.Run(() => ScanInSlices(search, needle, options, token), token).ConfigureAwait(false);

                // No cancellation check between the last slice and here: the one that counts is on the UI
                // thread, where a newer search or a clear can no longer slip in behind it.
                var count = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_searchInFlight, inFlight) || !ReferenceEquals(_search, search)
                        || inFlight.IsCancellationRequested)
                        return (int?)null;

                    _searchInFlight = null;

                    search.Apply(scan);
                    _currentMatchId = -1;
                    InvalidateVisual();
                    return search.Count;
                });

                return count ?? throw new OperationCanceledException(token);
            }
            finally
            {
                // However it ended -- published, cancelled, superseded or faulted -- the search is the
                // one owner of its source, and lets go of it here, on the UI thread where
                // _searchInFlight lives. Otherwise a search only the caller's token stopped would keep
                // its registration on that token until the next search. Posted rather than awaited, so
                // a search stopped on the worker ends there without waiting for the UI thread.
                Dispatcher.UIThread.Post(() => EndSearch(inFlight));
            }
        }

        private void EndSearch(CancellationTokenSource inFlight)
        {
            if (ReferenceEquals(_searchInFlight, inFlight))
                _searchInFlight = null;

            inFlight.Dispose();
        }

        /// <summary>
        /// Steps a scan a slice at a time, holding the terminal lock only for each slice. The scan
        /// keeps its own hits and position in step with lines trimmed between slices.
        /// </summary>
        private XT.Search.BufferScan ScanInSlices(XT.Search.BufferSearch search, string needle,
                                                  XT.Search.SearchOptions options, CancellationToken token)
        {
            var scan = search.BeginScan(needle, options);

            while (true)
            {
                token.ThrowIfCancellationRequested();

                XT.Search.BufferScanStatus status;
                lock (_terminalLock)
                    status = scan.Next(SearchSliceRows);

                // The screen switched or the buffer was resized between slices, so the rows found so
                // far no longer mean what they did. Start over on the buffer there is now.
                if (status == XT.Search.BufferScanStatus.Invalidated)
                    scan = search.BeginScan(needle, options);

                var last = status is XT.Search.BufferScanStatus.Done or XT.Search.BufferScanStatus.Truncated;
                SearchSliceScanned?.Invoke(last);

                if (last)
                    return scan;
            }
        }

        private void CancelSearchInFlight()
        {
            var inFlight = _searchInFlight;
            if (inFlight is null)
                return;

            // Cancelled, not disposed: the search may still be reading its token, and it disposes the
            // source itself when it ends (EndSearch).
            _searchInFlight = null;
            inFlight.Cancel();
        }

        /// <summary>Moves to the next match and scrolls it into view. Wraps at the end.</summary>
        public bool FindNext() => MoveSearch(next: true);

        /// <summary>Moves to the previous match and scrolls it into view. Wraps at the start.</summary>
        public bool FindPrevious() => MoveSearch(next: false);

        /// <summary>Forgets the search and removes the highlights, cancelling one still running.</summary>
        public void ClearSearch()
        {
            CancelSearchInFlight();
            _search?.Clear();
            _currentMatchId = -1;
            InvalidateVisual();
        }

        private bool MoveSearch(bool next)
        {
            if (_search is null)
                return false;

            XT.Search.SearchHit hit;
            var moved = next ? _search.TryMoveNext(out hit) : _search.TryMovePrevious(out hit);
            if (!moved)
                return false;

            _currentMatchId = hit.MatchId;

            // Scroll only when the match is off screen, and then put it mid-viewport rather than on
            // the edge -- a match on the last row with nothing after it is a match with no context.
            var top = _terminal.Buffer.ViewportY;
            if (hit.BufferRow < top || hit.BufferRow >= top + _terminal.Rows)
            {
                // Clamped at BOTH ends: a match near the bottom of the buffer, centred naively,
                // asks for a viewport past MaxScrollback and leaves blank rows under the output.
                ViewportY = Math.Clamp(hit.BufferRow - _terminal.Rows / 2, 0, Math.Max(0, MaxScrollback));
            }

            InvalidateVisual();
            return true;
        }

        // ---- shell integration, for a host to drive ------------------------------------------
        //
        // Methods and data rather than gestures. Nothing here binds a key, opens a menu or decides
        // what a mark should look like: the terminal knows where the prompts are and what the
        // commands exited with, and the host decides what that is worth on screen. A keybinding
        // baked in here would be one the host cannot move.

        /// <summary>
        /// Scrolls to the nearest prompt above what is on screen.
        /// </summary>
        /// <returns>False when there is no earlier prompt, so a host can leave the gesture unhandled.</returns>
        public bool ScrollToPreviousPrompt()
        {
            if (!_terminal.TryFindPreviousPrompt(_terminal.Buffer.ViewportY, out var row))
                return false;

            ViewportY = row;
            return true;
        }

        /// <summary>Scrolls to the nearest prompt below what is on screen.</summary>
        /// <returns>False when there is no later prompt.</returns>
        public bool ScrollToNextPrompt()
        {
            if (!_terminal.TryFindNextPrompt(_terminal.Buffer.ViewportY, out var row))
                return false;

            ViewportY = row;
            return true;
        }

        /// <summary>
        /// Selects the output of the command that ran at <paramref name="bufferRow"/>.
        /// </summary>
        /// <remarks>
        /// <para>Output means what the command PRODUCED, not the line it was typed on: the range runs
        /// from the row after the command was executed to the row before the next prompt begins. So
        /// selecting the output of a build gives the build log without the command that started it or
        /// the prompt that followed.</para>
        /// <para>A command still running has no next prompt, and its output runs to the end of what
        /// has arrived so far — which is the useful answer rather than a refusal.</para>
        /// </remarks>
        /// <returns>False when that row is not part of a command, or the command produced nothing.</returns>
        public bool SelectCommandOutput(int bufferRow)
        {
            var lines = _terminal.Buffer.Lines;
            if (bufferRow < 0 || bufferRow >= lines.Length)
                return false;

            // Walk back to the command this row belongs to. A C mark is where output starts.
            var start = -1;
            for (var i = bufferRow; i >= 0; i--)
            {
                if (HasMark(lines[i], XT.Common.ShellIntegrationMark.CommandExecuted))
                {
                    start = i + 1;
                    break;
                }

                // A prompt above with no command between means this row is not output at all.
                if (i != bufferRow && HasMark(lines[i], XT.Common.ShellIntegrationMark.PromptStart))
                    return false;
            }

            if (start < 0)
                return false;

            var end = lines.Length - 1;
            for (var i = start; i < lines.Length; i++)
            {
                if (HasMark(lines[i], XT.Common.ShellIntegrationMark.PromptStart))
                {
                    end = i - 1;
                    break;
                }
            }

            if (end < start)
                return false;

            _terminal.Selection.StartSelection(0, start, XT.Selection.SelectionMode.Normal);
            _terminal.Selection.UpdateSelection(Math.Max(0, _terminal.Cols - 1), end);
            _terminal.Selection.EndSelection();
            InvalidateVisual();
            return true;
        }

        private static bool HasMark(BufferLine? line, XT.Common.ShellIntegrationMark kind)
        {
            if (line is null || !line.HasMarks)
                return false;

            foreach (var mark in line.Marks)
            {
                if (mark.Kind == kind)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The caret boundary just past the last non-blank cell on <paramref name="from"/>'s row.
        /// </summary>
        /// <remarks>
        /// End means "end of what is written", not "end of the grid". A terminal row is padded out to the
        /// full width with blanks, so jumping to the row edge selects a screenful of spaces after the
        /// prompt — the same surprise as walking a word chord into empty space.
        /// </remarks>
        private int LineEndBoundary(int from, int cols)
        {
            int row = from / cols;
            var line = _terminal.Buffer.GetLine(_terminal.Buffer.ViewportY + row);
            if (line == null)
                return from;

            // Past the WHOLE glyph, not just its first cell. A width-2 character is followed by a width-0
            // placeholder, so recording only the column the glyph starts in leaves the boundary — and the
            // selection edge with it — in the middle of one character.
            int lastContent = -1;
            for (int x = 0; x < Math.Min(line.Length, cols); x++)
            {
                var cell = line[x];
                if (!string.IsNullOrWhiteSpace(cell.Content))
                    lastContent = x + Math.Max(0, cell.Width - 1);
            }

            // Nothing on the row, or the caret is already past the content: stay put.
            int edge = row * cols + lastContent + 1;
            return edge > from ? edge : from;
        }

        /// <summary>
        /// The next word boundary from <paramref name="from"/> in <paramref name="direction"/>, as a caret
        /// boundary ordinal.
        /// </summary>
        /// <remarks>
        /// <para>Readline's rule, which is what a shell user already has in their fingers: skip any run of
        /// separators, then skip the run of word characters beyond it. Moving left looks at the cell BEFORE
        /// the caret and moving right at the cell after, because a caret sits between cells.</para>
        /// <para>Stays put when the scan finds no word that way. A terminal's grid is mostly empty cells,
        /// so without that a chord at the prompt selects the whole rest of the screen.</para>
        /// </remarks>
        private int WordBoundary(int from, int direction, int cols, int lastBoundary)
        {
            // What counts as a word is XTerm.NET's definition, not a second one kept here: the same
            // SelectionManager.IsWordChar double-click expansion uses, WordSeparators included. A terminal
            // that disagreed with itself about where "foo-bar" ends depending on whether you reached for
            // the mouse or the keyboard would be worse than either answer on its own.
            bool IsWordChar(string? content) => _terminal.Selection.IsWordChar(content);

            // A wide glyph — CJK, emoji — occupies two cells: the glyph, then a width-0 PLACEHOLDER whose
            // content is empty. Read as content that placeholder is not a word character, so a word scan
            // stops between the two halves of one character and the selection covers half a glyph. It is
            // part of the glyph before it, so it is never a separator.
            bool IsSeparator((string? Content, int Width) cell)
                => cell.Width != 0 && !IsWordChar(cell.Content);

            (string? Content, int Width) CellAt(int boundary)
            {
                int row = boundary / cols;
                int col = boundary % cols;
                var line = _terminal.Buffer.GetLine(_terminal.Buffer.ViewportY + row);
                if (line == null || col < 0 || col >= line.Length) return (null, 1);
                return (line[col].Content, line[col].Width);
            }

            int i = Math.Clamp(from, 0, lastBoundary);
            bool foundWord = false;

            if (direction < 0)
            {
                while (i > 0 && IsSeparator(CellAt(i - 1))) i--;
                while (i > 0 && !IsSeparator(CellAt(i - 1))) { i--; foundWord = true; }
            }
            else
            {
                while (i < lastBoundary && IsSeparator(CellAt(i))) i++;
                while (i < lastBoundary && !IsSeparator(CellAt(i))) { i++; foundWord = true; }
            }

            // Nothing but blanks that way, so there is no word to move to. Stay put rather than running to
            // the edge of the grid: a terminal's buffer is mostly empty cells, so without this a chord at
            // the prompt selects the whole rest of the screen — which is what it did the first time.
            return foundWord ? i : from;
        }


        private void AnswerWindowInfo(XT.Events.TerminalEvents.WindowInfoRequestedEventArgs e) =>
            CopyWindowInfo(AskHost(e.Request), e);

        private WindowInfoRequestedEventArgs AskHost(XT.Common.WindowInfoRequest request)
        {
            // Raise routed event so any parent can handle it without custom plumbing.
            var args = new WindowInfoRequestedEventArgs(request)
            {
                RoutedEvent = WindowInfoRequestedEvent
            };

            RaiseEvent(args);

            // Keep CLR event for back-compat.
            _windowInfoRequested?.Invoke(this, args);
            return args;
        }

        private static void CopyWindowInfo(WindowInfoRequestedEventArgs args, XT.Events.TerminalEvents.WindowInfoRequestedEventArgs e)
        {
            // Copy response data back to the terminal's event args
            if (args.Handled)
            {
                e.Handled = true;
                e.IsIconified = args.IsIconified;
                e.X = args.X;
                e.Y = args.Y;
                e.WidthPixels = args.WidthPixels;
                e.HeightPixels = args.HeightPixels;
                e.CellWidth = args.CellWidth;
                e.CellHeight = args.CellHeight;
                e.Title = args.Title;
            }
        }

        /// <summary>The host's answers to the window queries the reader cannot wait for, or null before the first publish.</summary>
        private volatile PublishedWindowAnswers? _windowInfo;

        private sealed record PublishedWindowAnswers(
            WindowInfoRequestedEventArgs State,
            WindowInfoRequestedEventArgs Position,
            WindowInfoRequestedEventArgs IconTitle);

        /// <summary>Set when a window query in the chunk being written timed out; reset per chunk.</summary>
        private bool _windowInfoTimedOut;

        private int _windowInfoRefreshPending;

        /// <summary>The window this view's published answers follow, while it is in one.</summary>
        private TopLevel? _windowInfoSource;

        private WindowInfoRequestedEventArgs? PublishedWindowInfo(XT.Common.WindowInfoRequest request) =>
            _windowInfo is not { } answers ? null : request switch
            {
                XT.Common.WindowInfoRequest.State => answers.State,
                XT.Common.WindowInfoRequest.Position => answers.Position,
                XT.Common.WindowInfoRequest.IconTitle => answers.IconTitle,
                _ => null,
            };

        /// <summary>
        /// Asks the handlers for the window state, position and icon title, and publishes their
        /// answers for the reader thread to give without waiting.
        /// </summary>
        /// <remarks>
        /// <para>What <see cref="PublishCellPixelSize"/> does for pixel geometry, for the queries only
        /// the host can answer (CSI 11, 13 and 20 t). The emulator answers the rest -- size in
        /// characters, the window title -- from its own state and never asks.</para>
        /// <para>Taken whenever an answer can have changed: on attach, when the window moves, changes
        /// state or retitles, when a handler comes or goes, and after each change the program asks for
        /// (<see cref="PostWindowChange"/>). A host that answers from something
        /// else is caught up after each query by <see cref="RefreshWindowInfoSoon"/>, so at worst it
        /// is one query behind. A fresh args object per answer, never touched again once published,
        /// is what makes reading it from another thread safe.</para>
        /// </remarks>
        private void PublishWindowInfo()
        {
            if (_windowInfoSource is null || !Dispatcher.UIThread.CheckAccess())
                return;

            _windowInfo = new PublishedWindowAnswers(
                AskHost(XT.Common.WindowInfoRequest.State),
                AskHost(XT.Common.WindowInfoRequest.Position),
                AskHost(XT.Common.WindowInfoRequest.IconTitle));
        }

        private int _windowChangesPosted;
        private int _windowChangesPublished;

        /// <summary>False while a change the reader posted has not yet been applied and re-published.</summary>
        private bool WindowInfoIsCurrent =>
            Volatile.Read(ref _windowChangesPublished) == Volatile.Read(ref _windowChangesPosted);

        /// <summary>
        /// Posts something from the program that can change a window answer -- a title, a move, an
        /// iconify -- and re-publishes once the host has acted on it.
        /// </summary>
        /// <remarks>
        /// Counted on the way in and marked done after the publish, in the same job, so a query arriving
        /// in between knows the published answers are stale. The dispatcher runs posts in order, so
        /// marking this one done covers every change posted before it.
        /// </remarks>
        private void PostWindowChange(Action change)
        {
            var posted = Interlocked.Increment(ref _windowChangesPosted);
            Dispatcher.UIThread.Post(() =>
            {
                try { change(); }
                finally
                {
                    PublishWindowInfo();
                    Volatile.Write(ref _windowChangesPublished, posted);
                }
            });
        }

        /// <summary>Re-publishes after the reader answered from the snapshot; one pending at a time however many queries arrive.</summary>
        private void RefreshWindowInfoSoon()
        {
            if (Interlocked.Exchange(ref _windowInfoRefreshPending, 1) == 0)
                Dispatcher.UIThread.Post(() =>
                {
                    Volatile.Write(ref _windowInfoRefreshPending, 0);
                    PublishWindowInfo();
                });
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            AddHandler(PointerReleasedEvent, ObserveHandledRelease, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(PointerMovedEvent, ObserveHandledRelease, RoutingStrategies.Bubble, handledEventsToo: true);

            _windowInfoSource = TopLevel.GetTopLevel(this);
            if (_windowInfoSource is WindowBase window)
                window.PositionChanged += OnWindowInfoSourceMoved;
            if (_windowInfoSource is not null)
                _windowInfoSource.PropertyChanged += OnWindowInfoSourcePropertyChanged;

            PublishWindowInfo();
            TrackVisualAttachment(attached: true);
            ScheduleVisibilitySync();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            RemoveHandler(PointerReleasedEvent, ObserveHandledRelease);
            RemoveHandler(PointerMovedEvent, ObserveHandledRelease);
            base.OnDetachedFromVisualTree(e);

            // The last answers stay published: a view out of the tree (a hidden tab) still gets
            // queried, and what its window last said beats waiting on a lock-blocked UI thread.
            if (_windowInfoSource is WindowBase window)
                window.PositionChanged -= OnWindowInfoSourceMoved;
            if (_windowInfoSource is not null)
                _windowInfoSource.PropertyChanged -= OnWindowInfoSourcePropertyChanged;
            _windowInfoSource = null;
            TrackVisualAttachment(attached: false);
            ScheduleVisibilitySync();
        }

        private void OnWindowInfoSourceMoved(object? sender, PixelPointEventArgs e) => PublishWindowInfo();

        private void OnWindowInfoSourcePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.WindowStateProperty || e.Property == Window.TitleProperty)
                PublishWindowInfo();

            // Minimised or restored. The window is followed with this subscription, so a view that moves
            // to another window stops hearing the old one here. Hidden and shown arrive with every other
            // IsVisible change, through ObserveAncestorVisibility.
            if (e.Property == Window.WindowStateProperty)
                ScheduleVisibilitySync();
        }

        /// <summary>
        /// Flattens the logical line containing <paramref name="bufferLine"/> — following wrapped
        /// continuations in both directions — into text, along with a map from each character back to
        /// the cell it came from. The map is what keeps hit-testing honest: a wide (CJK/emoji) character
        /// occupies two columns but contributes one entry, and a combining sequence contributes several
        /// characters that all belong to the same column, so string offsets are never column numbers.
        /// </summary>
        private (string Text, List<(int Line, int Col)> Map)? BuildLogicalLine(int bufferLine)
        {
            var buffer = _terminal.Buffer;
            if (bufferLine < 0 || bufferLine >= buffer.Length)
                return null;

            // A line flagged IsWrapped is a continuation of the one above it, so walk back to the real start.
            int start = bufferLine;
            while (start > 0 && buffer.GetLine(start)?.IsWrapped == true)
                start--;

            int end = bufferLine;
            while (end + 1 < buffer.Length && buffer.GetLine(end + 1)?.IsWrapped == true)
                end++;

            var cols = _terminal.Cols;
            var sb = new StringBuilder(cols * (end - start + 1));
            var map = new List<(int Line, int Col)>(cols * (end - start + 1));

            for (int lineIndex = start; lineIndex <= end; lineIndex++)
            {
                var line = buffer.GetLine(lineIndex);
                if (line == null)
                    continue;

                for (int x = 0; x < cols; x++)
                {
                    // Placeholder cells trailing a wide character carry no content of their own.
                    if (x >= line.Length)
                    {
                        sb.Append(' ');
                        map.Add((lineIndex, x));
                        continue;
                    }

                    var cell = line[x];
                    if (cell.Width == 0)
                        continue;

                    var content = cell.Content;
                    if (string.IsNullOrEmpty(content))
                    {
                        sb.Append(' ');
                        map.Add((lineIndex, x));
                        continue;
                    }

                    sb.Append(content);
                    for (int i = 0; i < content.Length; i++)
                        map.Add((lineIndex, x));
                }
            }

            return (sb.ToString(), map);
        }

        /// <summary>
        /// Trims trailing characters that are legal in a url but far more often sentence punctuation,
        /// e.g. the period in "see https://example.com." Closing brackets survive only when the url
        /// opened them itself, so "https://en.wikipedia.org/wiki/Foo_(bar)" stays intact while
        /// "(see https://example.com)" does not swallow the closing paren.
        /// </summary>
        private static string TrimUrlEnd(string url)
        {
            while (url.Length > 0)
            {
                var last = url[url.Length - 1];
                if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
                {
                    url = url.Substring(0, url.Length - 1);
                    continue;
                }

                char open = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
                if (open != '\0' && CountChar(url, open) < CountChar(url, last))
                {
                    url = url.Substring(0, url.Length - 1);
                    continue;
                }

                break;
            }

            return url;
        }

        /// <summary>
        /// The link under a cell: one the program declared with OSC 8, or failing that one the text
        /// happens to look like.
        /// </summary>
        /// <remarks>
        /// <para>The declared one wins, and it is not a tie-break between two ways of doing the same
        /// thing. A regular expression can only find a link whose DISPLAY TEXT is the URL, and the
        /// whole point of OSC 8 is the case where it is not — "click here", a filename, a commit
        /// subject. The two are complementary, and only the program knows which cells it meant.</para>
        /// <para>Everything downstream of here — the underline, the hand cursor, requiring press and
        /// release on the same link — takes a <see cref="HoveredUrl"/> and never asks where it came
        /// from, so OSC 8 gets all of it for the cost of this branch.</para>
        /// <para>With <see cref="DetectDeclaredLinks"/> off the branch is skipped, so the cells fall
        /// through to the pattern match as if the program had declared nothing.</para>
        /// </remarks>
        internal HoveredUrl? FindUrlAtColumn(int bufferLine, int col)
        {
            if (DetectDeclaredLinks && FindHyperlinkAtColumn(bufferLine, col) is { } declared)
                return declared;

            if (!DetectUrls)
                return null;

            var logical = BuildLogicalLine(bufferLine);
            if (logical == null)
                return null;

            var (text, map) = logical.Value;

            // Locate the character the pointer is over. Wide characters map two columns to one entry,
            // so accept the entry that starts at or just before the hovered column.
            int hitIndex = -1;
            for (int i = 0; i < map.Count; i++)
            {
                if (map[i].Line == bufferLine && map[i].Col == col)
                {
                    hitIndex = i;
                    break;
                }
            }

            if (hitIndex < 0)
                return null;

            foreach (Match m in UrlRegex.Matches(text))
            {
                var url = TrimUrlEnd(m.Value);
                if (url.Length == 0)
                    continue;

                int startIndex = m.Index;
                int endIndex = m.Index + url.Length - 1;      // inclusive, after trimming
                if (hitIndex < startIndex || hitIndex > endIndex)
                    continue;

                // Collapse the character range into one inclusive cell range per buffer line.
                var segments = new List<(int Line, int StartCol, int EndCol)>();
                for (int i = startIndex; i <= endIndex && i < map.Count; i++)
                {
                    var (line, cellCol) = map[i];
                    if (segments.Count > 0)
                    {
                        var lastSegment = segments[segments.Count - 1];
                        if (lastSegment.Line == line)
                        {
                            segments[segments.Count - 1] = (line, lastSegment.StartCol, Math.Max(lastSegment.EndCol, cellCol));
                            continue;
                        }
                    }
                    segments.Add((line, cellCol, cellCol));
                }

                return segments.Count > 0 ? new HoveredUrl(url, segments) : null;
            }

            return null;
        }

        /// <summary>
        /// The OSC 8 link covering a cell, if the program declared one there.
        /// </summary>
        /// <remarks>
        /// Simpler than the regular-expression path, because the emulator already stores the answer:
        /// the span is on the line, so there is no logical line to rebuild and no character indices
        /// to map back onto cells.
        ///
        /// <para>A link that wrapped is several spans carrying one <c>id=</c>, which is what that
        /// parameter is for. They are gathered so hovering either half underlines both — but only
        /// across CONTIGUOUS lines, so two unrelated uses of the same id elsewhere in the scrollback
        /// do not join up.</para>
        /// </remarks>
        private HoveredUrl? FindHyperlinkAtColumn(int bufferLine, int col)
        {
            var lines = _terminal.Buffer.Lines;
            if (bufferLine < 0 || bufferLine >= lines.Length)
                return null;

            if (lines[bufferLine] is not { } line || !line.HasLinks)
                return null;

            if (!line.TryGetLinkAt(col, out var link))
                return null;

            var segments = new List<(int Line, int StartCol, int EndCol)>
            {
                (bufferLine, link.Column, link.EndColumn - 1)
            };

            if (link.Id is not null)
            {
                for (var i = bufferLine - 1; i >= 0 && TryGetSpanWithId(lines[i], link.Id, out var above); i--)
                    segments.Insert(0, (i, above.Column, above.EndColumn - 1));

                for (var i = bufferLine + 1; i < lines.Length && TryGetSpanWithId(lines[i], link.Id, out var below); i++)
                    segments.Add((i, below.Column, below.EndColumn - 1));
            }

            return new HoveredUrl(link.Url, segments, fromSequence: true);
        }

        private static bool TryGetSpanWithId(BufferLine? line, string id, out XT.Buffer.LineHyperlink span)
        {
            if (line is not null && line.HasLinks)
            {
                foreach (var candidate in line.Links)
                {
                    if (string.Equals(candidate.Id, id, StringComparison.Ordinal))
                    {
                        span = candidate;
                        return true;
                    }
                }
            }

            span = default;
            return false;
        }

        private void UpdateTextMetrics()
        {
            var typeface = new Typeface(FontFamily, FontStyle, FontWeight);

            // The WHOLE chain, not FontFamily.Name, which is only the first name in it. The Skia
            // layer takes a string and splits it back into candidates; handed one name it has one
            // candidate, and a chain exists precisely because the first name is usually absent --
            // the default chain opens with Cascadia Mono, which no stock Linux has. SKTypeface
            // .FromFamilyName does not fail on a name it cannot find, it substitutes, so the Skia
            // path drew every cell in the platform's PROPORTIONAL default while this method, going
            // through Avalonia's own resolution, measured the grid from a monospace face further
            // down the chain. Grid monospace, glyphs not: columns land correctly and the characters
            // inside them do not.
            //
            // Built HERE so it cannot drift from the metrics: the two have to describe one font, and
            // this is the one place the font is resolved.
            _fontFamilyChain = FontFamily is null ? "monospace" : string.Join(",", FontFamily.FamilyNames);
            _measureText = new FormattedText(
                "W",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                EffectiveFontSize,
                Brushes.Black);

            var (oldWidth, oldHeight, oldOffset) = (_charWidth, _charHeight, _glyphOffset);

            // The font's cell, then the cell the grid uses: the font's changed by CellWidthAdjustment
            // and CellHeightAdjustment. Every cell calculation reads _charWidth/_charHeight, so it is
            // the ADJUSTED cell that goes there; only glyph placement needs the font's.
            _fontCellWidth = _measureText.Width;
            _fontCellHeight = _measureText.Height;
            _charWidth = CellWidthAdjustment.Apply(_fontCellWidth);
            _charHeight = CellHeightAdjustment.Apply(_fontCellHeight);

            // Where the font's own cell sits inside the adjusted one, as Ghostty places it. Vertically
            // centred, which its adjust-cell-height documents ("The font will be centered vertically in
            // the cell"). Horizontally centred only when the cell is WIDER -- Ghostty's renderers
            // centre the glyph in a wider cell and leave it at the left edge of a narrower one, where
            // it overhangs the next cell rather than the previous.
            _glyphOffset = new Vector(Math.Max(0, (_charWidth - _fontCellWidth) / 2),
                                      (_charHeight - _fontCellHeight) / 2);

            // Where the glyph path puts its baseline. FormattedText draws from a top-left origin and
            // works this out itself; a GlyphRun is positioned BY its baseline, so the difference has
            // to be known explicitly or every glyph sits a fraction of a line off.
            _baseline = _measureText.Baseline;

            // Cached glyph runs carry the cell width as their advances, and a fallback glyph its centring
            // in the cell, so a cell that changed makes every one of them wrong.
            if ((oldWidth > 0 || oldHeight > 0)
                && (oldWidth != _charWidth || oldHeight != _charHeight || oldOffset != _glyphOffset))
                InvalidateRunCaches();

            // The typefaces a run can ask for, invalidated with the font. Resolving one goes through
            // the font manager, and doing that per run per rebuild was measurable next to the draw
            // it precedes.
            _glyphTypefaces.Clear();
            _fallbackGlyphs.Clear();

            PublishCellPixelSize();
        }

        /// <summary>
        /// Tells the emulator how big a character cell is, in device pixels.
        /// </summary>
        /// <remarks>
        /// <para>XTerm.NET is headless and cannot measure a font, so this is the only way it can know how many
        /// columns a Sixel image of a given pixel width covers. It is also the answer given to a CSI 16 t query
        /// when nothing handles that, which is how an application decides what size picture to send. Both have to
        /// agree with what is actually drawn or images do not line up with the grid they were sized for.</para>
        /// <para><see cref="_charWidth"/> and <see cref="_charHeight"/> are layout units rather than device
        /// pixels, so the render scaling has to go in. That is also why this cannot be worked out once: moving a
        /// window to a display with different scaling changes the answer without changing the font.</para>
        /// </remarks>
        private void PublishCellPixelSize()
        {
            if (_terminal is null || _charWidth <= 0 || _charHeight <= 0)
                return;

            var scale = RenderScale;
            int cellWidth, cellHeight;
            if (CellPixelSize is { Width: > 0, Height: > 0 } known)
            {
                // The host says; see CellPixelSizeProperty.
                cellWidth = known.Width;
                cellHeight = known.Height;
            }
            else
            {
                cellWidth = Math.Max(1, (int)Math.Round(_charWidth * scale));
                cellHeight = Math.Max(1, (int)Math.Round(_charHeight * scale));
            }

            // The scale rides beside the pixel metrics it produced: iTerm2's ReportCellSize
            // speaks points, and the emulator divides by this to answer it. Set unconditionally,
            // because it is an answer to a query rather than a notification -- there is nobody to
            // over-notify by keeping it current.
            _terminal.Options.DisplayScale = scale;

            // Nothing moved, so nothing to say. This runs from UpdateTextMetrics, which
            // MeasureOverride calls on EVERY layout pass -- reporting unconditionally below would
            // send an application an in-band resize report every time the view was measured, which
            // is a flood rather than a notification.
            if (cellWidth == _terminal.Options.CellWidthPixels &&
                cellHeight == _terminal.Options.CellHeightPixels)
                return;

            _terminal.Options.CellWidthPixels = cellWidth;
            _terminal.Options.CellHeightPixels = cellHeight;

            // The metrics and the report are two halves of one event, and only the first half was
            // happening. Resize covers a grid that changed shape; this covers the case it cannot
            // see -- the pixel size of the text area changing while the grid does not. A DPI
            // switch from dragging the window to another monitor, or a font change that alters the
            // cell box, leaves the terminal 80x24 while every pixel dimension the application was
            // told about becomes wrong, and anything sizing images or Sixel output from the
            // reported geometry goes on drawing at the old scale.
            //
            // Unconditional by design: the emulator drops it unless an application asked for mode
            // 2048, which is what its own documentation says to rely on rather than guessing here.
            _terminal.NotifyTextAreaPixelsChanged();
        }

        /// <remarks>
        /// A terminal takes whatever it is given, so handing the constraint straight back is right
        /// for a container that offers a real one -- and wrong for the several that do not. A
        /// ScrollViewer measures its content with an INFINITE dimension to ask how big it wants to
        /// be, and so do StackPanel, an auto-sized Grid row and a WrapPanel. Returning that infinity
        /// as a desired size makes Avalonia throw out of the layout pass, which is a crash rather
        /// than a bad layout: the view could not be put inside any of them.
        ///
        /// Asked what it WANTS, it answers with the grid it is currently showing. Nothing else here
        /// knows a preferred size -- there is no content to measure, only a cell grid whose size is
        /// chosen by whatever space it was last given.
        /// </remarks>
        protected override Size MeasureOverride(Size availableSize)
        {
            UpdateTextMetrics();

            // 80x24 before the emulator exists, which is the only size a terminal has ever defaulted
            // to. MeasureOverride can run before OnInitialized has built it.
            var cols = _terminal?.Cols ?? 80;
            var rows = _terminal?.Rows ?? 24;

            var width = double.IsInfinity(availableSize.Width)
                ? cols * _charWidth + Math.Max(0, GutterWidth)
                : availableSize.Width;

            var height = double.IsInfinity(availableSize.Height)
                ? rows * _charHeight
                : availableSize.Height;

            return new Size(width, height);
        }

    }
}
