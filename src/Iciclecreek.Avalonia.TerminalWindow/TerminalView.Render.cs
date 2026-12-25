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
using SkiaSharp;
using XT = global::XTerm;

namespace Iciclecreek.Terminal
{

    public partial class TerminalView
    {
        private RowDraw DrawnRowAt(int screenY)
        {
            if ((uint)screenY < _rowDraws.Count && _rowDraws[screenY].ScreenY == screenY)
                return _rowDraws[screenY];

            // A disappearing scrollback row can leave a gap in the draw list.
            foreach (var row in _rowDraws)
                if (row.ScreenY == screenY)
                    return row;
            return default;
        }

        /// <summary>
        /// Paints the hits on the rows the viewport is showing.
        /// </summary>
        /// <remarks>
        /// An overlay after the text, exactly as the selection is, and cheap for the same structural
        /// reason the emulator stores hits by row: each visible row asks <c>HitsOnRow</c> once and
        /// the answer is almost always an empty span.
        /// </remarks>
        private void RenderSearchHighlights(DrawingContext context, int viewportY, double scale)
        {
            if (_search is null || _search.Count == 0)
                return;

            for (var screenY = 0; screenY < _terminal.Rows; screenY++)
            {
                var absoluteRow = viewportY + screenY;
                var hits = _search.HitsOnRow(absoluteRow);
                if (hits.IsEmpty)
                    continue;
                var row = DrawnRowAt(screenY);
                var line = row.Line ?? LiveLineAt(_terminal.Buffer, absoluteRow);
                var attribute = row.Line != null ? row.Attribute : line?.LineAttribute ?? LineAttribute.Normal;
                var cellScale = attribute == LineAttribute.Normal ? 1 : 2;
                foreach (var hit in hits)
                {
                    if (SearchColors(hit.MatchId) != default)
                        continue;
                    var brush = hit.MatchId == _currentMatchId ? SearchCurrentBrush : SearchHighlightBrush;
                    if (brush is null)
                        continue;

                    // Clamped to the grid. A hit is recorded against the buffer at the width the
                    // line had when it was searched, and a resize narrower than that leaves hits
                    // naming columns that no longer exist -- so the tint was painted hundreds of
                    // pixels past the right edge of the control, over whatever the host had there.
                    //
                    // Clamped to the columns VISIBLE on this row, which on a doubled row is half of
                    // them: each is drawn twice as wide, so the same count would reach twice the
                    // width. Clamping to Cols and then scaling would put the right edge of a hit at
                    // the far end of a control twice as wide as this one.
                    var visibleCols = _terminal.Cols / cellScale;

                    if (!ClampSpanToGrid(hit.Column, hit.EndColumn, visibleCols,
                                         out var startCol, out var endCol))
                        continue;

                    // A custom selection was already painted under its glyphs. Keep the legacy
                    // search overlay off those cells, including a partially selected hit.
                    if (_cellColors.Selection != default && SelectedColumns(absoluteRow, visibleCols,
                        line, out int left, out int right))
                    {
                        Fill(startCol, Math.Min(endCol, left));
                        Fill(Math.Max(startCol, right + 1), endCol);
                    }
                    else
                        Fill(startCol, endCol);

                    void Fill(int start, int end)
                    {
                        if (start >= end)
                            return;
                        var x1 = Snap(start * _charWidth * cellScale, scale);
                        var x2 = Snap(end * _charWidth * cellScale, scale);
                        var y1 = Snap(screenY * _charHeight, scale);
                        var y2 = Snap((screenY + 1) * _charHeight, scale);
                        context.FillRectangle(brush, new Rect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1)));
                    }
                }
            }
        }

        /// <summary>
        /// Gets the operating system process identifier of the launched PTY process.
        /// </summary>
        /// <summary>
        /// Ask for a frame, unless an application is mid-update.
        /// </summary>
        /// <remarks>
        /// <para>Where the atomic-update deadline is enforced, because this is the one place that
        /// already asks the question and it costs a timestamp comparison to answer. An update held
        /// open past the deadline is a broken application rather than a synchronised update — it
        /// set the mode and never cleared it — and the frame is drawn rather than withheld for
        /// ever.</para>
        /// <para>Called from both sides. The PTY reader thread reaches it when output arrives; the
        /// UI thread reaches it from the cursor blink and the animation clock, and from the mouse,
        /// keyboard and selection paths. Nothing here arms or cancels a dispatcher timer, which is
        /// the part the reader thread had no business doing — and a stale tick from that churn could
        /// end a LATER update early and tear the frame. That the flag is read from more than one
        /// thread is why it is volatile: see <c>BeginAtomicUpdate</c>.</para>
        /// <para>So an update left open outlives its deadline only until something asks for a
        /// frame, and output is not the only thing that asks: a blinking cursor on a focused view
        /// asks about twice a second, an animation asks every frame, and any mouse or key that
        /// reaches the view asks at once. Whichever comes first drops the hold and paints. With
        /// none of them — unfocused, nothing animating, no input, no output — the screen keeps the
        /// last COMPLETE frame rather than a half-written one, which is the better of the two and
        /// is not a wedge: the next byte of output recovers it, and both teardown paths clear the
        /// flag outright.</para>
        /// </remarks>
        private void RequestPaint()
        {
            if (_atomicUpdate)
            {
                if (AtomicUpdateClock.GetElapsedTime(_atomicUpdateStartedAt) < AtomicUpdateTimeout)
                    return;

                _atomicUpdate = false;
            }

            TerminalRenderThrottle.RequestInvalidate(this);
        }

        /// <summary>
        /// Move the emulator's live colour pair after it has been built, for a host that re-themes.
        /// </summary>
        private void SyncPaletteToBrushes()
        {
            if (_terminal == null)
                return;

            if (Foreground is ISolidColorBrush fg)
                _terminal.Colors.SetForeground(ToRgb(fg.Color));

            if (Background is ISolidColorBrush bg)
                _terminal.Colors.SetBackground(ToRgb(bg.Color));

            static int ToRgb(Color c) => (c.R << 16) | (c.G << 8) | c.B;
        }

        // ---- Host seams for the emulator's clipboard, notification, attention and pointer ----
        //
        // Every handler below is raised from Terminal.Write, and the read loop calls that from the pty
        // READER thread (see StartReading), never the UI thread. So they all marshal, exactly like
        // OnTerminalBellRang and the window handlers above: SetCurrentValue verifies dispatcher access
        // and throws off-thread, RaiseEvent does not verify and instead runs an application's handlers
        // on the reader thread, and Avalonia's Win32 clipboard is thread-affine on the set path. An
        // exception here unwinds through Terminal.Write into the read loop's catch-all, which ends the
        // loop - the terminal shows no further output for the rest of its life.

        /// <summary>Whether a run is nothing but blanks, and so has no ink to put down.</summary>
        /// <remarks>
        /// Spaces only, deliberately. A tab has already been expanded by the emulator, and anything
        /// else that LOOKS blank -- a zero-width space, an ideographic space -- still occupies its
        /// cell in a way a font may render, so it is left to draw.
        /// </remarks>
        private static bool IsBlankRun(string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != ' ')
                    return false;
            }

            return text.Length > 0;
        }

        /// <summary>Drops every cached run, so the next frame resolves its brushes again.</summary>
        private void InvalidateRunCaches()
        {
            _fontRevision++;
            if (_terminal == null)
                return;

            for (int y = 0; y < _terminal.Buffer.Length; y++)
            {
                var line = _terminal.Buffer.GetLine(y);
                if (line != null)
                    line.Cache = null;
            }

            // The DEC status row is not a buffer line, so the walk above never reaches it.
            if (_statusLine is { } statusLine)
                statusLine.Cache = null;

            // The captured lines carry their own copies of those caches, and would replay runs
            // resolved against the palette this invalidation is retiring.
            _frameCapture.InvalidateAll();

            InvalidateVisual();
        }

        /// <summary>
        /// Paints the marks for the rows on screen into the gutter lane.
        /// </summary>
        /// <remarks>
        /// A bar per prompt, coloured by how its command ended, and nothing at all where the host has
        /// set no brush for that case. There is no built-in palette here on purpose: a terminal
        /// picking its own red and green would be picking them for every theme it ever runs under.
        /// </remarks>
        private void DrawGutter(DrawingContext context, double gutter, double scale)
        {
            if (gutter <= 0 || _charHeight <= 0)
                return;

            // Straight over the visible lines rather than through VisibleMarks, which builds a list
            // -- fine for a host asking once, not for a render path asking per frame.
            var lines = _terminal.Buffer.Lines;
            var top = _terminal.Buffer.ViewportY;

            for (var row = 0; row < _terminal.Rows; row++)
            {
                var bufferRow = top + row;
                if (bufferRow < 0 || bufferRow >= lines.Length)
                    continue;

                if (lines[bufferRow] is not { } line || !line.HasMarks)
                    continue;

                // ONE bar for the row, decided by all of its marks together, rather than one fill
                // per mark into the same rectangle. A shell's prompt string carries OSC 133;D;<code>
                // for the command that just finished immediately before the OSC 133;A that opens the
                // next prompt, so both land on the same line -- and filling per mark painted the exit
                // status and then covered it with the prompt colour, which made success and failure
                // unreachable for any host that set GutterPromptBrush.
                //
                // The status wins the lane, because how a command ended is the one thing here the user
                // cannot read off the screen; where a prompt began is visible in the prompt itself.
                int? exitCode = null;
                bool anyMark = false;

                foreach (var mark in line.Marks)
                {
                    if (mark.Kind != XT.Common.ShellIntegrationMark.PromptStart
                        && mark.Kind != XT.Common.ShellIntegrationMark.CommandFinished)
                        continue;

                    anyMark = true;
                    if (mark.Kind == XT.Common.ShellIntegrationMark.CommandFinished
                        && mark.ExitCode is int code)
                        exitCode ??= code;
                }

                if (!anyMark)
                    continue;

                var brush = exitCode switch
                {
                    0 => GutterSuccessBrush,
                    int => GutterFailureBrush,
                    _ => null,
                };

                // A finish with no status to report is a prompt bar, as it was before; so is a finish
                // whose case the host left unstyled, which keeps a host that styled only the prompt
                // showing its bar on every prompt row rather than losing the ones a command ended on.
                brush ??= GutterPromptBrush;

                if (brush is null)
                    continue;

                // SNAPPED, from the same arithmetic every text row uses. Raw row * _charHeight is a
                // fractional pixel whenever the cell height is, and the rows themselves are snapped
                // to the device grid -- so the bars drifted against the text they annotate, growing
                // to nearly a pixel out by the bottom of the screen and landing between two rows.
                var barTop = Snap(row * _charHeight, scale);
                var barBottom = Snap((row + 1) * _charHeight, scale);

                context.FillRectangle(brush,
                    new Rect(0, barTop, gutter, Math.Max(0, barBottom - barTop)));
            }
        }

        /// <summary>
        /// Narrows a column span to the columns that currently exist, answering false when nothing
        /// of it is left.
        /// </summary>
        /// <remarks>
        /// Spans outlive the grid they were measured against. A search hit is recorded at the width
        /// the line had when it was searched, and a resize narrower than that leaves it naming
        /// columns that are gone -- painted, in the old geometry, past the right edge of the control
        /// and over whatever the host had beside it.
        /// </remarks>
        internal static bool ClampSpanToGrid(int start, int end, int cols, out int clampedStart, out int clampedEnd)
        {
            clampedStart = Math.Clamp(start, 0, cols);
            clampedEnd = Math.Clamp(end, clampedStart, cols);
            return clampedEnd > clampedStart;
        }

        /// <summary>
        /// How much of something starting at <paramref name="x"/> fits before <paramref name="right"/>.
        /// </summary>
        /// <remarks>
        /// For draws whose width is not decided by the grid. An IME composition is as long as the
        /// user makes it -- a whole phrase before it commits -- and drawing it at its measured width
        /// from the cursor ran it off the end of the control.
        /// </remarks>
        internal static double FitWidth(double x, double measured, double right)
            => Math.Min(measured, Math.Max(0, right - x));

        public override void Render(DrawingContext context)
        {
            _sizedBlockDraws.Clear();
            _frontImageDraws.Clear();
            _rowDraws.Clear();
            _pictureCrops.Clear();
            // The terminal's own background, painted once for the whole surface.
            //
            // Nothing else paints it. TerminalView is a plain Control, so Avalonia has no Background of its
            // own to draw, and the control template is a bare Grid with no Border in it. The only thing that
            // ever filled the surface was the per-cell fill — which no longer runs for a cell using the
            // default background, so Background became a property that was read and then thrown away, and
            // setting it did nothing at all.
            //
            // Painting it here rather than per cell keeps what that change was after: a host layering the
            // terminal over its own surface sets a Background with alpha and still sees through.
            //
            // ONE snapshot for the whole frame. Every colour on screen resolves against it, so the frame is
            // painted from a set of colours that belong to each other even if a program changes the palette
            // while it is being drawn.
            _palette = _terminal.Colors.Take();

            // Snapshotted with it, and for the same reason: one answer for the whole frame. It is an
            // ordinary settable option, so a program or a host can move it between frames, and half a
            // screen drawn under each rule would be worse than either.
            _boldIsBright = _terminal.Options.DrawBoldTextInBrightColors;
            _faintOpacity = FaintOpacity;

            // Same discipline for the contrast floor: one ratio for the whole frame. The snapshot
            // also owns the (fg, bg) -> adjusted cache, cleared when the ratio moves.
            _minimumContrast.SnapshotRatio(_terminal.Options.MinimumContrastRatio);

            var surface = GetValue(BackgroundProperty);
            // Through the shared test, which also asks about IBrush.Opacity -- a second way to be
            // translucent that this checked alpha alone for, and missed.
            if (BufferCellExtensions.IsFullyOpaque(surface))
            {
                // The terminal's default background is the emulator's, not this brush — they agree until a
                // program moves it with OSC 11, and then the program is the one that should win. A brush
                // carrying alpha is left alone: that is a host asking to be seen through, which no RGB
                // palette entry can express.
                //
                // DECSCNM is a property of the DISPLAY, not of the cells that happen to hold text, so
                // the surface inverts with them. Without this the mode reached only written cells and
                // an inverted screen kept a band of page colour across every row a program had not
                // reached -- the more visible half of the screen, on a screen that is mostly empty.
                surface = new SolidColorBrush(BufferCellExtensions.FromRgb(
                    _terminal.ReverseVideo ? _palette.Foreground : _palette.Background));
            }

            // Use the terminal buffer's ViewportY to determine what to render
            int viewportY = _terminal.Buffer.ViewportY;
            BeginCellColors(viewportY);
            int viewportLines = _terminal.Rows;
            int endLine = Math.Min(_terminal.Buffer.Length, viewportY + viewportLines);

            var scale = RenderScale;
            // Adjusted decorations and icon scales are cached in device pixels.
            if (_drawingScale != scale)
            {
                if (_drawingScale > 0 && _drawingMetrics != TerminalDrawingMetrics.Default)
                    InvalidateRunCaches();
                _drawingScale = scale;
            }

            // The frame this render draws from, when one is usable: complete, captured at a frame
            // boundary, still describing this viewport. Null sends every row to the live buffer,
            // which is exactly the path that existed before captures did. Pinned for as long as the
            // NEXT render might replay runs built from it, which the pool accounts for.
            var capturedFrame = _frameCapture.PinForRender(
                viewportY, _terminal.Cols, viewportLines,
                Interlocked.Read(ref _liveWriteGeneration), _atomicUpdate, _bufferWriteInProgress);

            // A keyboard selection has a UI-owned moving edge. Otherwise
            // cursor drawing and ligature boundaries share the published caret.
            _renderCaret = capturedFrame != null && !(_kbSelAnchor != null && _terminal.Selection.HasSelection)
                ? capturedFrame.Caret : CaretPosition;
            _renderCursorVisible = capturedFrame?.CursorVisible ?? _terminal.CursorVisible;

            var edges = _cellColors.PaddingFill is { } fill
                ? (_paddingEdges ??= new PaddingEdges()).Begin(this, fill, scale, capturedFrame)
                : null;
            RenderGrid(context, surface, capturedFrame, scale, viewportY, endLine, edges);
            edges?.Paint(this, context, surface, scale);
        }

        private void RenderGrid(DrawingContext context, IBrush? surface, CapturedFrame? capturedFrame,
                                double scale, int viewportY, int endLine, PaddingEdges? edges)
        {
            using var clip = edges is null ? default : context.PushClip(edges.Inner);
            PaintSurface(context, surface, capturedFrame, scale);

            // The gutter, and the shift that keeps the grid out of it.
            //
            // One transform rather than an offset threaded through every column-to-pixel sum in this
            // method. There are sixteen of those and they would each have to be found and changed;
            // a translation catches all of them at once and cannot be half-applied. The pointer maths
            // takes the offset off the other end -- see PointerColumn.
            var gutter = Math.Max(0, GutterWidth);
            DrawGutter(context, gutter, scale);

            using var gutterShift = gutter > 0
                ? context.PushTransform(Matrix.CreateTranslation(gutter, 0))
                : default;

            //Debug.WriteLine("======");
            //Debug.WriteLine(_terminal.Buffer.PrintViewport());

            // The picture layer reports afterwards that the backend would not lease a Skia canvas,
            // because there is no way to ask before enqueuing it. Read here, before this frame
            // decides, and from then on pictures go through DrawImage.
            if (_lastPictureLayer is { Unsupported: true })
            {
                _picturesUnsupported = true;
                _lastPictureLayer = null;
                RequestPaint();
            }

            try
            {
                // A block anchored ABOVE the viewport still hangs into it. The row pass below starts
                // at viewportY, so it never visits such a block's own line and _sizedBlockDraws would
                // never hear about it -- and the rows it covers are deliberately blank in the buffer,
                // SkipCellsCoveredFromAbove having steered text around them, so nothing else paints
                // there either. Scrolling one line through any output holding an s=2 heading would
                // blank the heading rather than clip it.
                //
                // At most MaxScale - 1 rows to walk, and only when the buffer has ever held a tall
                // block. The draw's StartYPos goes NEGATIVE, which is what puts the box back where it
                // belongs, and the PushClip in RenderSizedBlocks trims what falls above the top.
                if (_terminal.Buffer.HasMultiRowSizedRuns)
                {
                    for (int above = 1; above < XT.Common.TextSizing.MaxScale; above++)
                    {
                        int anchorRow = viewportY - above;
                        if (anchorRow < 0)
                            break;

                        var anchorLine = LiveLineAt(_terminal.Buffer, anchorRow);
                        if (anchorLine is null || !anchorLine.HasSizedRuns)
                            continue;

                        var hangStart = Snap(-above * _charHeight, scale);
                        var hangEnd = Snap((-above + 1) * _charHeight, scale);

                        foreach (var run in anchorLine.SizedRuns)
                        {
                            // Rows > above is the test TryGetSizedRunCovering applies: a run reaches
                            // this row only if it is taller than the distance up to its anchor.
                            if (run.Rows > above)
                                _sizedBlockDraws.Add(new SizedBlockDraw(
                                    anchorLine, run, hangStart, Math.Max(0, hangEnd - hangStart), -above));
                        }
                    }
                }

                for (int y = viewportY; y < endLine; y++)
                {
                    // A pinned row remains valid even if the live scrollback shrank.
                    var line = capturedFrame?.LineAt(y) ?? LiveLineAt(_terminal.Buffer, y);
                    if (line == null)
                        continue;

                    int screenY = y - viewportY;

                    // Calculate Y positions for this screen row
                    var startYPos = Snap(screenY * _charHeight, scale);
                    var endYPos = Snap((screenY + 1) * _charHeight, scale);
                    var rowHeight = Math.Max(0, endYPos - startYPos);

                    // Check for double-width/double-height line attributes
                    var lineAttr = line.LineAttribute;
                    if (lineAttr == LineAttribute.DoubleWidth ||
                             lineAttr == LineAttribute.DoubleHeightTop ||
                             lineAttr == LineAttribute.DoubleHeightBottom)
                    {
                        _rowDraws.Add(new RowDraw(line, screenY, startYPos, rowHeight, lineAttr, null));
                    }
                    else
                    {
                        _rowDraws.Add(PaintRowBackgrounds(context, line, screenY, startYPos, rowHeight, scale, edges));
                    }
                }

                // The DEC status line, drawn after the grid and before the overlays.
                //
                // Through RenderNormalLine like any other row, which is the point: vttest writes
                // graphic renditions into the status line, so it is not a text strip with a colour.
                // Sending it down the same path means bold, inverse, colours and underlines work
                // there because they already work everywhere else.
                //
                // It sits BELOW the grid, at the height the grid was already shortened by -- see
                // StatusLineHeight, taken off in ArrangeOverride before the rows were counted. No
                // clip: it occupies space nothing else was given.
                if (_statusLine is { } statusLine && _charHeight > 0)
                {
                    var statusTop = Snap(_terminal.Rows * _charHeight, scale);
                    var statusBottom = Snap((_terminal.Rows + 1) * _charHeight, scale);

                    _rowDraws.Add(PaintRowBackgrounds(context, statusLine, _terminal.Rows, statusTop,
                                                      Math.Max(0, statusBottom - statusTop), scale, edges));
                }

                MeasurePictureCrops(scale);

                // Every row's backgrounds are down; now the text and pictures, in the same order.
                // Two passes because a glyph can reach past its row -- a shortened row
                // (CellHeightAdjustment) leaves the font taller than the row, and a narrowed cell
                // leaves a glyph overhanging the next one -- and painting row by row let the
                // NEXT row's or run's background erase that overhang. Ghostty paints backgrounds
                // first for the same reason. A doubled row is still drawn whole, under its transform.
                foreach (var row in _rowDraws)
                {
                    if (row.Runs is null)
                        RenderDoubleWidthLine(context, row.Line, row.ScreenY, row.StartYPos, row.RowHeight, row.Attribute, scale, edges);
                    else
                        DrawLineRuns(context, row.Runs, row.StartYPos, row.RowHeight, scale,
                                     deferFrontImages: true, backgroundsPainted: true, highlightOverImages: row.Line.HasImages);
                }

                // OSC 66 blocks, after every row's background and text and before the overlays:
                // selection and the cursor still draw over scaled text, as they do over plain text.
                RenderSizedBlocks(context, scale, edges);

                // Pictures in front of the text, once every row's text -- sized blocks included -- is
                // down, and still under the overlays.
                RenderFrontImages(context, scale);

                // Search highlights under the selection, so a selected match still reads as selected.
                RenderSearchHighlights(context, viewportY, scale);

                // Render URL underline when hovering
                RenderHoveredUrl(context, viewportY, scale);

                // Render selection overlay
                if (_cellColors.Selection == default)
                    RenderSelection(context, viewportY, scale);

                RenderCursor(context, viewportY, scale);
                _rowDraws.Clear();
                _pictureCrops.Clear();

                // Render IME preedit (composition) text overlay
                RenderPreeditText(context, viewportY, scale);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TerminalView] Render error: {ex.Message}");
            }
        }

        /// <summary>
        /// Renders a normal (single-width, single-height) line.
        /// </summary>
        private RowDraw PaintRowBackgrounds(DrawingContext context, BufferLine line, int screenY, double startYPos, double rowHeight, double scale, PaddingEdges? edges)
        {
            // Try to use cached text runs for this line (but not when ReverseVideo mode is active as it affects all cells)
            var highlights = HighlightsFor(line, screenY);
            var caret = ShapingCaret(screenY);
            var checkEdge = edges?.CheckRow(screenY, line) == true;
            var cached = highlights == null ? line.Cache as FontRuns : HighlightedRuns(line, screenY, highlights);
            var textRuns = cached != null && !_terminal.ReverseVideo
                && cached.Caret == caret && cached.Revision == _fontRevision
                && (!checkEdge || cached.HasPowerline.HasValue)
                ? cached : CollectLineRuns(line, startYPos, rowHeight, screenY, highlights, caret, checkEdge);
            if (checkEdge && textRuns.HasPowerline == true)
                edges!.SkipVertical(screenY);

            foreach (var run in textRuns)
            {
                if (edges != null && run.Background != null && !IsDeferredFrontImage(run))
                    edges.Record(screenY, run.StartX, run.CellCount, run.Background);

                // A deferred front picture paints its own background with it, after every row.
                if ((run.Background is null && run.HighlightBackground is null) || IsDeferredFrontImage(run))
                    continue;

                var startX = Snap(run.StartX * _charWidth, scale);
                var endX = Snap((run.StartX + run.CellCount) * _charWidth, scale);
                var rect = new Rect(startX, startYPos, Math.Max(0, endX - startX), rowHeight);
                if (run.Background is not null)
                    FillCellBackground(context, run.Background, rect);
                if (run.HighlightBackground is not null && !line.HasImages)
                    context.FillRectangle(run.HighlightBackground, rect);
            }

            return new RowDraw(line, screenY, startYPos, rowHeight, LineAttribute.Normal, textRuns);
        }

        private static bool IsDeferredFrontImage(CachedTextRun run) =>
            run.IsStrip || (run.IsImage && run.Placement is { ZIndex: >= 0 });

        /// <summary>
        /// Draws the pictures whose z-index puts them in front of the text, after every row.
        /// </summary>
        /// <remarks>
        /// Rows render top to bottom, so anything a row draws past its own edge lands on the row
        /// above if that row was already finished. Text does that routinely -- block elements,
        /// antialiased glyph edges, tall scripts -- and for a picture BEHIND the text that is
        /// correct. For one in front of it, it is a strip of text showing through the picture at
        /// every row boundary. Each draw still goes through the same planning and clip as before;
        /// only the moment it happens has moved.
        /// </remarks>
        private void RenderFrontImages(DrawingContext context, double scale)
        {
            if (TryRenderFrontPicturesOnSkia(context, scale))
                return;

            foreach (var draw in _frontImageDraws)
            {
                var run = draw.Run;
                if (run.Background is not null)
                {
                    var startX = Snap(run.StartX * _charWidth, scale);
                    var endX = Snap((run.StartX + run.CellCount) * _charWidth, scale);
                    context.FillRectangle(run.Background,
                        new Rect(startX, draw.StartYPos, Math.Max(0, endX - startX), draw.RowHeight));
                }

                if (run.IsStrip)
                    DrawStripRun(context, run, draw.StartYPos, draw.RowHeight, scale);
                else
                    DrawImageRun(context, run, draw.StartYPos, draw.RowHeight, scale);
            }
        }

        /// <summary>
        /// Works out, for every placement on screen, the one rectangle of its picture that all of its
        /// rows show and the device-pixel rectangle that goes to.
        /// </summary>
        /// <remarks>
        /// <para>A placement may show a crop of its picture, and what lies outside the crop is not
        /// part of what was asked for. Consolonia sends pictures in blocks of cells, transparent where
        /// a cell has none, and places only the cells that have one. Mapping the WHOLE block onto the
        /// grid snaps the block's edges and not the crop's: with cells 12.3 pixels wide an edge inside
        /// the block lands up to a pixel off the cell it belongs to, and the clip then showed a line of
        /// the transparent pixels next to it -- black, over the terminal's background.</para>
        /// <para>Worked out over the whole frame, because every row of a placement has to be drawn
        /// with the same mapping (see TryPlanImageBlit) and a row knows only its own slice.</para>
        /// </remarks>
        private void MeasurePictureCrops(double scale)
        {
            _pictureCrops.Clear();
            foreach (var row in _rowDraws)
            {
                if (row.Runs is null || !row.Line.HasImages)
                    continue;

                foreach (var run in row.Runs)
                {
                    if (!run.IsImage || run.Placement is not { } placement ||
                        !TryPlanImageBlit(run, row.StartYPos, row.RowHeight, _charWidth, _charHeight, scale,
                                          out var source, out var destination, out var mapping))
                        continue;

                    var key = (placement.Serial, run.Image!, mapping);
                    _pictureCrops[key] = _pictureCrops.TryGetValue(key, out var crop)
                        ? (crop.Source.Union(source), crop.Destination.Union(destination))
                        : (source, destination);
                }
            }

            foreach (var (key, (source, destination)) in _pictureCrops)
            {
                var (left, width) = KeepSamplesInside(source.X, source.Width, key.Image.PixelWidth, destination.Width * scale);
                var (top, height) = KeepSamplesInside(source.Y, source.Height, key.Image.PixelHeight, destination.Height * scale);
                _pictureCrops[key] = (new Rect(left, top, width, height), destination);
            }
        }

        /// <summary>
        /// Narrows one axis of a crop so that linear filtering reads no pixel outside it.
        /// </summary>
        /// <remarks>
        /// A picture drawn larger than it is samples its edge less than half a pixel inside the crop,
        /// and the filter then mixes in the pixel beyond. The first and last device pixels are moved to
        /// sample the middle of the crop's first and last pixels, and the rest are spread evenly
        /// between. An edge that is the picture's own has nothing beyond it and stays put.
        /// </remarks>
        internal static (double Start, double Length) KeepSamplesInside(
            double start, double length, int pictureLength, double devicePixels)
        {
            if (devicePixels <= length || devicePixels <= 1)
                return (start, length);

            var half = length / devicePixels / 2;
            var first = start + (start > 0 ? Math.Min(0.5, length / 2) : half);
            var last = start + length - (start + length < pictureLength ? Math.Min(0.5, length / 2) : half);

            // Never empty: a crop one pixel wide samples that pixel's middle all the way across.
            var step = Math.Max((last - first) / (devicePixels - 1), 1e-4);
            return (first - step / 2, step * devicePixels);
        }

        /// <summary>One Kitty placement's rows this frame: the picture, its mapping, and the rows it shows.</summary>
        private sealed class PictureGroup
        {
            public required XT.Graphics.TerminalImage Image;
            public (Rect Source, Rect Destination) Crop;
            public int ZIndex;
            public int Serial;
            public readonly List<Rect> Clips = new();
        }

        /// <summary>
        /// The pictures in front of the text, drawn from GPU textures by one <see cref="Skia.PictureLayer"/>:
        /// every row's Sixel strip, then the Kitty pictures, each placement once. False when the
        /// backend has no Skia canvas, and the caller draws them through DrawImage instead.
        /// </summary>
        /// <remarks>
        /// <para>Planned here, on the UI thread, from the same runs and the same TryPlanImageBlit the
        /// DrawImage path uses, so the pixels are the same ones; the layer only draws.</para>
        /// <para>Strips first: a row draws its strip before the Kitty pictures in front of it, and rows
        /// never overlap, so all the strips may go first. Then each Kitty placement as ONE draw --
        /// clipped to its rows, which nearly always form a single rectangle -- back to front by z and
        /// then by placement serial. A row draws its pictures in z order and, within one z, in the
        /// order they were placed, and serials are taken in placement order and kept by a split, so
        /// (z, serial) is every row's own order at once: an older picture still showing under a
        /// newer one on some row cannot end up drawn over it. Rows that do not form one rectangle are
        /// drawn one draw per row; a path clip costs the GPU far more than the draws it saves.</para>
        /// <para>A background fill under a picture in front of the text never happens -- such a run has
        /// none -- but one is still drawn first, as the DrawImage path would.</para>
        /// </remarks>
        private bool TryRenderFrontPicturesOnSkia(DrawingContext context, double scale)
        {
            if (_picturesUnsupported)
                return false;

            var frame = ++_pictureFrame;
            var draws = new List<Skia.PictureDraw>();
            var groups = new Dictionary<(int Serial, XT.Graphics.TerminalImage Image, Rect Mapping), PictureGroup>();
            var order = new List<PictureGroup>();

            foreach (var draw in _frontImageDraws)
            {
                var run = draw.Run;
                if (run.Background is not null)
                {
                    var startX = Snap(run.StartX * _charWidth, scale);
                    var endX = Snap((run.StartX + run.CellCount) * _charWidth, scale);
                    context.FillRectangle(run.Background,
                        new Rect(startX, draw.StartYPos, Math.Max(0, endX - startX), draw.RowHeight));
                }

                if (run.IsStrip)
                {
                    var strip = run.Strip!;
                    if (_pictures.GetStrip(strip, frame) is not { } upload)
                        continue;

                    foreach (var (from, to) in PlanStripBlits(strip, run.CellCount, draw.StartYPos, draw.RowHeight, _charWidth, scale))
                        draws.Add(new Skia.PictureDraw(upload.AddRef(), ToSK(from), ToSK(to), null));
                    continue;
                }

                if (!run.IsImage || run.Placement is not { } placement)
                    continue;

                if (!TryPlanImageBlit(run, draw.StartYPos, draw.RowHeight, _charWidth, _charHeight, scale,
                                      out var source, out var destination, out var mapping))
                    continue;

                var key = (placement.Serial, run.Image!, mapping);
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new PictureGroup
                    {
                        Image = run.Image!,
                        Crop = _pictureCrops.TryGetValue(key, out var crop) ? crop : (source, destination),
                        ZIndex = placement.ZIndex,
                        Serial = placement.Serial,
                    };
                    groups[key] = group;
                    order.Add(group);
                }

                group.Clips.Add(destination);
            }

            // Stable on ties -- one placement whose rows planned different mappings -- which are rows of
            // one picture and never overlap.
            order.Sort((a, b) => a.ZIndex != b.ZIndex ? a.ZIndex.CompareTo(b.ZIndex) : a.Serial.CompareTo(b.Serial));

            foreach (var group in order)
            {
                if (_pictures.Get(group.Image, frame) is not { } upload)
                    continue;

                var source = ToSK(group.Crop.Source);
                var mapping = ToSK(group.Crop.Destination);

                if (OneRectangle(group.Clips, out var union))
                {
                    draws.Add(new Skia.PictureDraw(upload.AddRef(), source, mapping, ToSK(union)));
                }
                else
                {
                    foreach (var clip in group.Clips)
                        draws.Add(new Skia.PictureDraw(upload.AddRef(), source, mapping, ToSK(clip)));
                }
            }

            // Whatever this frame does not show is let go; the frame holds what it draws.
            _pictures.Sweep(frame);

            if (draws.Count == 0)
                return true;

            var layer = new Skia.PictureLayer(draws, new Rect(Bounds.Size),
                onUnsupported: () => Dispatcher.UIThread.Post(RequestPaint));
            context.Custom(layer);
            _lastPictureLayer = layer;
            return true;
        }

        /// <summary>Whether a placement's row rectangles stack into one rectangle, and that rectangle.</summary>
        internal static bool OneRectangle(List<Rect> rects, out Rect union)
        {
            union = rects[0];
            if (rects.Count == 1)
                return true;

            rects.Sort((a, b) => a.Top.CompareTo(b.Top));
            for (var i = 1; i < rects.Count; i++)
            {
                var previous = rects[i - 1];
                var next = rects[i];
                // Snapped edges, so an exact comparison is the right one: rows of one placement share
                // their left and right edges and meet on the same device pixel.
                if (next.Left != previous.Left || next.Right != previous.Right || next.Top != previous.Bottom)
                    return false;
            }

            union = new Rect(rects[0].Left, rects[0].Top, rects[0].Width, rects[^1].Bottom - rects[0].Top);
            return true;
        }

        private static SKRect ToSK(Rect rect) =>
            new((float)rect.X, (float)rect.Y, (float)rect.Right, (float)rect.Bottom);

        /// <summary>
        /// Splits a line's Sixel strip into its stretches of painted cells, each mapped onto exactly
        /// the device pixels of the cells it covers.
        /// </summary>
        /// <remarks>
        /// The cells between are transparent. Mapping the strip as one piece snaps only its two ends,
        /// so a picture's edge inside it lands up to a pixel off its cell and is filtered with the
        /// transparent pixels beyond: a line of the terminal's background down the picture's side.
        /// </remarks>
        internal static List<(Rect Source, Rect Destination)> PlanStripBlits(
            XT.Graphics.SixelStrip strip, int columns, double startYPos, double rowHeight, double charWidth, double scale)
        {
            var blits = new List<(Rect Source, Rect Destination)>();
            for (var column = 0; column < columns; column++)
            {
                if (!strip.HasPixelsAt(column))
                    continue;

                var first = column;
                while (column < columns && strip.HasPixelsAt(column))
                    column++;

                var left = Snap(first * charWidth, scale);
                var width = Snap(column * charWidth, scale) - left;
                if (width <= 0)
                    continue;

                var (sourceLeft, sourceWidth) = KeepSamplesInside(
                    first * strip.CellWidth, (column - first) * strip.CellWidth, strip.PixelWidth, width * scale);
                blits.Add((new Rect(sourceLeft, 0, sourceWidth, strip.CellHeight),
                           new Rect(left, startYPos, width, rowHeight)));
            }

            return blits;
        }

        /// <summary>
        /// Draws a line's Sixel pixels: one bitmap for the row, its painted cells mapped onto the
        /// grid's -- see <see cref="PlanStripBlits"/>. A strip painted at another cell size -- before a
        /// font change -- is stretched onto the current one, as a picture is.
        /// </summary>
        private void DrawStripRun(DrawingContext context, CachedTextRun run,
                                  double startYPos, double rowHeight, double scale)
        {
            if (_imageRenderingUnavailable)
                return;

            var strip = run.Strip!;
            var bitmap = GetOrCreateStripBitmap(strip);
            if (bitmap is null)
                return;

            try
            {
                foreach (var (source, destination) in PlanStripBlits(strip, run.CellCount, startYPos, rowHeight, _charWidth, scale))
                    context.DrawImage(bitmap, source, destination);
            }
            catch (Exception ex) when (IndicatesNoRasterBackend(ex))
            {
                // As for pictures: a backend with no raster surface (Consolonia, headless) will not
                // gain one, so stop asking and let the text carry on.
                _imageRenderingUnavailable = true;
                Debug.WriteLine($"[TerminalView] image rendering unavailable: {ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TerminalView] could not draw a Sixel strip: {ex.Message}");
            }
        }

        /// <summary>
        /// The bitmap for a line's Sixel pixels, uploaded again whenever the strip's version moves.
        /// </summary>
        /// <remarks>
        /// The strip can be painted by the pty thread while this copies it. The version is read before
        /// the copy and again after; if it moved, the copy may be torn, so it is used for this frame and
        /// not remembered -- the write that moved it asks for the frame that will upload it again.
        /// </remarks>
        internal Bitmap? GetOrCreateStripBitmap(XT.Graphics.SixelStrip strip)
        {
            var version = strip.Version;
            if (_stripBitmaps.TryGetValue(strip, out var cached) && cached.Version == version && cached.Bitmap is not null)
                return cached.Bitmap;

            Bitmap? bitmap;
            try
            {
                bitmap = CreateStripBitmap(strip);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TerminalView] could not upload a Sixel strip: {ex.Message}");
                return null;
            }

            if (cached is null)
            {
                cached = new CachedStripBitmap();
                _stripBitmaps.Add(strip, cached);
            }

            try { cached.Bitmap?.Dispose(); } catch { /* already gone */ }
            cached.Bitmap = bitmap;
            cached.Version = strip.Version == version ? version : -1;
            return bitmap;
        }

        /// <summary>Copies a strip's pixels into an immutable bitmap, for the same reason pictures are.</summary>
        /// <remarks>
        /// Up to the last painted cell, which is all a row draws, through a pooled buffer: the strip is
        /// held in blocks, and an upload per frame must not become a large allocation per frame.
        /// </remarks>
        internal static Bitmap CreateStripBitmap(XT.Graphics.SixelStrip strip)
        {
            int columns = Math.Max(1, strip.PaintedColumns);
            int stride = columns * strip.CellWidth * 4;
            int length = stride * strip.PixelHeight;
            var pooled = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                strip.CopyPixelsTo(pooled, stride, columns);
                Marshal.Copy(pooled, 0, buffer, length);

                return new Bitmap(
                    PixelFormat.Bgra8888,
                    AlphaFormat.Unpremul,
                    buffer,
                    new PixelSize(columns * strip.CellWidth, strip.PixelHeight),
                    new Vector(96, 96),
                    stride);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                System.Buffers.ArrayPool<byte>.Shared.Return(pooled);
            }
        }

        /// <summary>
        /// Paints a row from its runs -- the same list whether it was cached or collected a moment ago.
        /// </summary>
        /// <remarks>
        /// One draw path rather than two. Collecting used to paint as it went, so every change had to be
        /// made in both places and the two drifted: styled underlines were wired into the replay and
        /// missing from a freshly built row until something else invalidated it. Collecting now only
        /// READS, which is also what lets it be retried -- see <see cref="CollectLineRuns"/>.
        /// </remarks>
        private void DrawLineRuns(DrawingContext context, List<CachedTextRun> textRuns,
                                  double startYPos, double rowHeight, double scale,
                                  bool deferFrontImages = false, bool backgroundsPainted = false,
                                  bool highlightOverImages = false)
        {
            foreach (var run in textRuns)
            {
                // A picture in front of the text is in front of ALL of it, not just this row's -- see
                // RenderFrontImages. Drawn here, the next row's glyphs went down after it, and a font's
                // block elements reach a pixel past their cell: notcurses paints its gradients in
                // half blocks, and every row of a sprite over one carried a gradient-coloured seam
                // along its bottom edge.
                if (deferFrontImages && IsDeferredFrontImage(run))
                {
                    _frontImageDraws.Add(new FrontImageDraw(run, startYPos, rowHeight));
                    continue;
                }

                // Recalculate position based on current screen row
                var startX = Snap(run.StartX * _charWidth, scale);
                var endX = Snap((run.StartX + run.CellCount) * _charWidth, scale);
                var rect = new Rect(startX, startYPos, Math.Max(0, endX - startX), rowHeight);
                var position = new Point(startX, startYPos);

                // Glyphs go at the exact column, not the snapped one: snapping each run's origin moved every
                // letter after a colour change, so text jittered when an application re-coloured part of a line.
                var textPosition = new Point(run.StartX * _charWidth, startYPos);

                // The background goes down first either way: a Sixel drawn with background select 1 leaves
                // its unset pixels transparent, and the cell's own background is meant to show through them.
                // Already down when the frame painted every row's backgrounds first (PaintRowBackgrounds).
                if (run.Background is not null && !backgroundsPainted)
                    FillCellBackground(context, run.Background, rect);

                // Negative-z pictures precede text runs. Their highlights belong
                // above those images and below the corresponding glyphs.
                if (highlightOverImages && run.HighlightBackground != null)
                    context.FillRectangle(run.HighlightBackground, rect);

                if (run.IsStrip)
                    DrawStripRun(context, run, startYPos, rowHeight, scale);
                else if (run.IsImage)
                    DrawImageRun(context, run, startYPos, rowHeight, scale);
                else if (run.IsBlockArt)
                    DrawBlocks(context, run, startYPos, rowHeight, scale);
                else if (run.Icon is { } icon)
                {
                    using (context.PushTransform(ScaleIcon(icon.Scale, textPosition, run.CellCount * _charWidth)))
                        DrawRunText(context, run, textPosition);
                    if (icon.Decorations is not null)
                        DrawCellText(context, icon.Decorations, textPosition);
                }
                else
                    DrawRunText(context, run, textPosition);

                if (run.UnderlineStyle != XT.Common.UnderlineStyle.None)
                    DrawUnderline(context, run, position, rect.Width, rowHeight);
            }
        }

        /// <summary>
        /// Paints a run of block characters as rectangles, one cell at a time.
        /// </summary>
        /// <remarks>
        /// Every edge is snapped against the cell's own snapped edges -- the same Snap the backgrounds
        /// use -- so a shape reaching its cell's edge meets the neighbour's on the same device pixel,
        /// and a fill is never antialiased into a hairline. Drawing these from the font is what left
        /// seams through notcurses' block-character pictures: the glyph keeps the font's metrics,
        /// not the cell's.
        /// </remarks>
        private void DrawBlocks(DrawingContext context, CachedTextRun run,
                                double startYPos, double rowHeight, double scale)
        {
            var brush = run.Foreground;
            if (brush is null || run.Blocks is null)
                return;

            var adjustment = _drawingMetrics.BoxThickness;
            for (var i = 0; i < run.Blocks.Length; i++)
            {
                if (!BlockGlyphs.TryGet(run.Blocks[i], out var shapes))
                    continue;

                var col = run.StartX + i;
                foreach (var shape in shapes)
                {
                    if (shape.IsPolygon)
                    {
                        DrawBlockPolygon(context, brush, shape.Points!, col, startYPos, rowHeight, scale);
                        continue;
                    }

                    var left = Snap((col + shape.X0 / (double)BlockGlyphs.Units) * _charWidth, scale);
                    var right = Snap((col + shape.X1 / (double)BlockGlyphs.Units) * _charWidth, scale);
                    var top = Snap(startYPos + shape.Y0 * rowHeight / BlockGlyphs.Units, scale);
                    var bottom = Snap(startYPos + shape.Y1 * rowHeight / BlockGlyphs.Units, scale);

                    if (!adjustment.IsNone && run.Blocks[i] is >= 0x2500 and <= 0x257F)
                    {
                        if (shape.VerticalStroke)
                        {
                            (left, right) = AdjustStroke(col * _charWidth, _charWidth, shape.X0, shape.X1, adjustment, scale);
                            AdjustJoin(shape, shapes, startYPos, rowHeight, adjustment, scale, ref top, ref bottom);
                        }
                        else
                        {
                            (top, bottom) = AdjustStroke(startYPos, rowHeight, shape.Y0, shape.Y1, adjustment, scale);
                            AdjustJoin(shape, shapes, col * _charWidth, _charWidth, adjustment, scale, ref left, ref right);
                        }
                    }

                    // A stroke thinner than a device pixel (a box-drawing line in a small cell) can
                    // snap both edges to the same pixel; it gets that pixel rather than vanishing.
                    if (right <= left && shape.X1 > shape.X0) right = left + 1 / scale;
                    if (bottom <= top && shape.Y1 > shape.Y0) bottom = top + 1 / scale;
                    if (right <= left || bottom <= top)
                        continue;

                    var rect = new Rect(left, top, right - left, bottom - top);
                    if (shape.Alpha >= 1f)
                    {
                        context.FillRectangle(brush, rect);
                    }
                    else
                    {
                        // The shades: the foreground at a fraction, over whatever the cell's
                        // background already put down.
                        using (context.PushOpacity(shape.Alpha))
                            context.FillRectangle(brush, rect);
                    }
                }
            }
        }

        /// <summary>
        /// A wedge or triangle: every vertex snapped exactly as a rectangle's edges are, so the
        /// polygon's straight sides along the cell border meet the neighbouring cell's shapes, and only
        /// the diagonal itself is antialiased.
        /// </summary>
        private void DrawBlockPolygon(DrawingContext context, IBrush brush, byte[] points, int col,
                                      double startYPos, double rowHeight, double scale)
        {
            Point Vertex(int i) => new(
                Snap((col + points[i] / (double)BlockGlyphs.Units) * _charWidth, scale),
                Snap(startYPos + points[i + 1] * rowHeight / BlockGlyphs.Units, scale));

            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(Vertex(0), isFilled: true);
                for (var i = 2; i < points.Length; i += 2)
                    g.LineTo(Vertex(i));
                g.EndFigure(isClosed: true);
            }

            context.DrawGeometry(brush, null, geometry);
        }

        /// <summary>
        /// Reads a row's cells into runs, and publishes them as the line's cache only if the line held
        /// still while they were read.
        /// </summary>
        /// <remarks>
        /// <para>The pty reader thread writes into the buffer while this runs on the UI thread. It holds
        /// <c>_terminalLock</c> to do it and this does not take it, so a row can be REWRITTEN mid-read and
        /// the runs then describe a row that never existed -- part of it as it was, the rest as it became.
        /// Taking the lock here would be safe now that the reader no longer waits on the UI thread while
        /// holding it, but the reader would then be stopped for the length of every frame, which is a
        /// third of the clock at 30 FPS and is paid on every frame rather than on the rare torn one.</para>
        /// <para>A sprite moving LEFT is where that shows, because ncurses moves one with DCH: a delete
        /// that shifts the whole rest of the line at once. Read across that shift, the row comes out with
        /// fragments of the sprite smeared along it rather than one blurred cell -- the trail of leftover
        /// glyphs asciiquarium leaves behind.</para>
        /// <para>Worse than the frame it happened on: the mixture was then stored as the line's cache, and
        /// a cache is dropped only by the next WRITE to that line. A sprite that has moved away leaves a
        /// row nothing writes to again, so the smear stayed on screen until something else touched it.</para>
        /// <para>Every write to a line clears its <c>Cache</c>, which makes that field a read stamp as well
        /// as a cache: park a token in it, read the row, and a token still there means no write landed.
        /// Retried a couple of times, because a re-read costs only the read. When it will not settle the
        /// row is still drawn from what was read -- one frame of tearing is what any terminal does -- but
        /// it is NOT cached, and another frame is asked for.</para>
        /// </remarks>
        private FontRuns CollectLineRuns(BufferLine line, double startYPos, double rowHeight,
                                                     int screenY, Highlight[]? highlights, int caret, bool checkEdge)
        {
            // Three reads of one row, on the rare frame a write lands in the middle of one. Unbounded
            // retries would let a row being written continuously stall the whole frame.
            const int Attempts = 3;

            var deferredBefore = _sizedBlockDraws.Count;

            for (var attempt = 1; ; attempt++)
            {
                // Whatever an abandoned read deferred came from the row it misread, so it goes with it.
                if (_sizedBlockDraws.Count > deferredBefore)
                    _sizedBlockDraws.RemoveRange(deferredBefore, _sizedBlockDraws.Count - deferredBefore);

                // A valid content layout is already a unique write stamp. Leave
                // it in place while shaping a transient variant of the same row.
                var stamp = highlights != null ? line.Cache : null;
                if (stamp == null)
                    line.Cache = stamp = new object();

                var runs = BuildLineRuns(line, startYPos, rowHeight, screenY, highlights, caret, checkEdge, out var hasSizedRuns);

                if (!ReferenceEquals(line.Cache, stamp))
                {
                    if (attempt < Attempts)
                        continue;

                    line.Cache = null;
                    RequestPaint();
                    return runs;
                }

                // Sized lines are not cached: the cache stores finished draw calls and the blocks are
                // deliberately not among them -- they are painted in the deferred pass after every row.
                if (hasSizedRuns || _terminal.ReverseVideo)
                    line.Cache = null;
                else if (highlights == null)
                    line.Cache = runs;
                else if ((uint)screenY < _highlightedRows.Length)
                    _highlightedRows[screenY] = new(stamp, highlights.AsSpan(0, line.Length).ToArray(), runs, HighlightBlinkPhase(line));
                return runs;
            }
        }

        /// <summary>
        /// A line's picture runs, ordered back to front.
        /// </summary>
        /// <remarks>
        /// <para>Z-index first, then age, age being the order the emulator added the runs to the
        /// line. <c>OrderBy</c> is stable, so sorting on z alone leaves equal depths in the order
        /// they arrived — which is Kitty's rule that the placement made later is drawn on top.</para>
        /// <para>Nothing is collected or coalesced: a picture is already one run per line, so the
        /// emulator's storage IS the draw list and each run is a single blit. The list is copied
        /// only because it has to be sorted, and only on a line that has a picture on it.</para>
        /// </remarks>
        private static List<XT.Graphics.LinePlacement> OrderedPlacements(BufferLine line)
        {
            if (!line.HasImages)
                return EmptyPlacements;

            var placements = line.Placements;
            if (placements.Count == 1)
                return new List<XT.Graphics.LinePlacement>(placements);

            return placements.OrderBy(p => p.ZIndex).ToList();
        }

        /// <summary>
        /// The image a run shows, found among the ones its line holds.
        /// </summary>
        /// <remarks>
        /// A run names its picture by id rather than holding it, because the line owns the pixels and
        /// its death is what releases them. A line holds one or two images, so this is a scan of a
        /// list that is almost always length one.
        /// </remarks>
        private static XT.Graphics.TerminalImage? ImageFor(BufferLine line, XT.Graphics.LinePlacement placement)
        {
            foreach (var image in line.Images)
            {
                if (image.Id == placement.ImageId)
                    return image;
            }

            return null;
        }

        /// <summary>
        /// Adds one picture run to the row's runs.
        /// </summary>
        /// <remarks>
        /// One blit per run, which is one per row of a picture. There is no coalescing to do and no
        /// tile arithmetic left: the run already carries the source rectangle and the columns it
        /// covers, so the whole strip goes down in a single call.
        /// </remarks>
        private void AppendImageRun(BufferLine line,
                                    XT.Graphics.LinePlacement placement,
                                    List<CachedTextRun> textRuns,
                                    List<XT.Graphics.LinePlacement> alreadyPainted)
        {
            var image = ImageFor(line, placement);
            if (image is null)
                return;

            // Cols is the picture's NATURAL width and is deliberately not clipped by the emulator, so
            // the clipping happens here: a narrow window shows less of the picture and a wider one
            // shows more, without anything having been destroyed in between.
            var start = Math.Max(0, placement.Column);
            int limit = Math.Min(line.Length, _terminal.Cols);
            var end = Math.Min(placement.EndColumn, limit);
            var cellCount = end - start;
            if (cellCount <= 0)
                return;

            // Only the bottom placement backs each column. Keep the single image
            // blit even when its cells need several different background rectangles.
            IBrush? fill = null;
            if (placement.ZIndex < 0 && placement.Kind != XT.Graphics.PlacementKind.Sixel)
            {
                // A wide glyph suppresses its entire text fill on ANY overlap.
                // Back both columns once, without stretching the picture itself.
                int x = start > 0 && line.GetWidth(start) == 0 && line.GetWidth(start - 1) == 2
                    ? start - 1 : start;
                while (x < end)
                {
                    int first = x;
                    var cell = line[x];
                    int next = Math.Min(limit, x + Math.Max(1, cell.Width));
                    bool covered = OverlapsAny(alreadyPainted, x, next);
                    x = next;
                    while (x < end && line[x].Attributes == cell.Attributes)
                    {
                        next = Math.Min(limit, x + Math.Max(1, line.GetWidth(x)));
                        if (OverlapsAny(alreadyPainted, x, next) != covered)
                            break;
                        x = next;
                    }

                    bool swapped = cell.Attributes.IsInverse() != _terminal.ReverseVideo;
                    if (covered || (!swapped && !_terminal.ReverseVideo && !cell.GetBackgroundColor(_palette).HasValue))
                        continue;

                    var backing = swapped
                        ? cell.GetForegroundBrush(_palette, Foreground, _boldIsBright, faintOpacity: 1)
                        : cell.GetBackgroundBrush(_palette, Background);
                    if (first == start && x == end)
                        fill = backing;
                    else
                        textRuns.Add(new CachedTextRun(null, first, x - first, backing));
                }
            }

            textRuns.Add(new CachedTextRun(null, start, cellCount, fill, placement, image));
        }

        /// <summary>
        /// A cell's text decorations, its underline among them unless the underline is curly.
        /// </summary>
        /// <returns>The decorations for the run's text, and the brush for a curly underline to be drawn
        /// by hand (<see cref="DrawUnderline"/>), or null when there is none.</returns>
        /// <remarks>
        /// <para>Through Avalonia's TextDecorations, which draw the line where the text's own font puts
        /// it and as thick as the font says. It is also the only underline a console UI can see:
        /// Consolonia turns the line Avalonia draws for a decoration into SGR 4 on the cells. The
        /// rectangles that replaced it in #83 were just fills to Consolonia, a whole cell high, and
        /// landed on the row ABOVE the text.</para>
        /// <para>Curly is the exception, because Avalonia has no wavy decoration. Where the host
        /// cannot divide a cell (<see cref="DrawBlockGlyphs"/> off) every style, curly included, is a
        /// plain underline: a cell cannot show the difference.</para>
        /// <para>SGR 58's colour is the decoration's Stroke. Without it the Stroke stays unset and
        /// Avalonia uses the text's own brush, which has already been through faint, conceal and
        /// blink.</para>
        /// </remarks>
        private (TextDecorationCollection? Decorations, IBrush? CurlyBrush) DecorationsFor(
            BufferCell cell, IBrush foreground, double x, FontStyle style, FontWeight weight)
        {
            var decorations = OtherDecorations(cell, style, weight);
            var underline = cell.Attributes.GetUnderlineStyle();
            if (underline == XT.Common.UnderlineStyle.None)
                return (decorations, null);

            // Through the blink phase like the glyph: an SGR 58 colour resolves opaque, and stayed
            // lit through the off half of the phase under text that had gone dark.
            IBrush? stroke = cell.GetUnderlineColor(_palette) is { } uc
                ? cell.ApplyBlinkPhase(new ImmutableSolidColorBrush(uc), _cursorBlinkOn)
                : null;

            if (!_drawBlockGlyphs)
                underline = XT.Common.UnderlineStyle.Single;
            else if (underline == XT.Common.UnderlineStyle.Curly)
                return (decorations, stroke ?? foreground);

            var adjusted = AdjustUnderline;
            if (adjusted && underline == XT.Common.UnderlineStyle.Double && _charHeight * RenderScale < 3)
                underline = XT.Common.UnderlineStyle.Single;
            if (!adjusted && underline == XT.Common.UnderlineStyle.Single && stroke is null && decorations is null)
                return (global::Avalonia.Media.TextDecorations.Underline, null);

            var combined = decorations is null
                ? new TextDecorationCollection()
                : new TextDecorationCollection(decorations);

            const TextDecorationLocation location = TextDecorationLocation.Underline;
            var (offset, thickness) = adjusted
                ? DecorationMetrics(location, style, weight, underline == XT.Common.UnderlineStyle.Double)
                : (0.0, underline == XT.Common.UnderlineStyle.Single ? 0.0 : StyledUnderlineThicknessFor(style, weight));

            switch (underline)
            {
                case XT.Common.UnderlineStyle.Double:
                {
                    // The pair straddles where a single line sits; a second line below it falls out
                    // of the cell. Pixel offsets, because the font-recommended unit ignores them.
                    combined.Add(StrokeAt(location, stroke, offset - thickness, thickness));
                    combined.Add(StrokeAt(location, stroke, offset + thickness, thickness));
                    break;
                }

                case XT.Common.UnderlineStyle.Dotted:
                case XT.Common.UnderlineStyle.Dashed:
                {
                    // Dash lengths are in pen-thickness units. The offset carries the phase-lock to the
                    // run's absolute x, so a run does not restart the pattern and stamp a mark at every
                    // attribute boundary.
                    var pattern = underline == XT.Common.UnderlineStyle.Dotted
                        ? new global::Avalonia.Collections.AvaloniaList<double> { 1.0, 1.0 }
                        : new global::Avalonia.Collections.AvaloniaList<double> { 3.0, 2.0 };
                    var period = (pattern[0] + pattern[1]) * thickness;
                    var dashed = StrokeAt(location, stroke, offset, thickness);
                    dashed.StrokeDashArray = pattern;
                    dashed.StrokeDashOffset = x % period / thickness;
                    combined.Add(dashed);
                    break;
                }

                default:
                    combined.Add(adjusted ? StrokeAt(location, stroke, offset, thickness)
                        : new TextDecoration { Location = location, Stroke = stroke });
                    break;
            }

            return (combined, null);
        }

        /// <summary>
        /// How thick a double, dotted or dashed underline is drawn, in device-independent pixels: the
        /// font's own underline thickness, but never under one pixel.
        /// </summary>
        /// <remarks>
        /// The floor is the point. A font's underline is often thinner than a pixel at terminal sizes
        /// (Cascadia Mono's is, at 14), which a single line survives -- it is drawn a little lighter --
        /// but a pattern does not: a double underline's two lines and the gap between them, or a
        /// dotted line's dots and spaces, all under a pixel, antialias into one grey line. The
        /// hand-drawn lines these replaced had the same floor.
        /// </remarks>
        private double StyledUnderlineThicknessFor(FontStyle style, FontWeight weight)
        {
            if (GlyphTypefaceFor(style, weight)?.Metrics is { DesignEmHeight: > 0, UnderlineThickness: > 0 } metrics)
                return Math.Max(1.0, metrics.UnderlineThickness * EffectiveFontSize / metrics.DesignEmHeight);
            return Math.Max(1.0, _charHeight / 14.0);
        }

        /// <summary>
        /// How far down the cell the font's underline runs, measured to the middle of the line -- where
        /// Avalonia's own decoration puts it.
        /// </summary>
        private double UnderlineCentre(double cellHeight)
        {
            if (GlyphTypefaceFor(FontStyle.Normal, FontWeight.Normal)?.Metrics is { DesignEmHeight: > 0 } metrics)
                return TextOffsetY + _baseline + metrics.UnderlinePosition * EffectiveFontSize / metrics.DesignEmHeight;
            return cellHeight - Math.Max(1.0, cellHeight / 14.0) * 2;
        }

        /// <summary>
        /// Draws a curly underline, the one style Avalonia's TextDecorations cannot (see
        /// <see cref="DecorationsFor"/>).
        /// </summary>
        /// <remarks>
        /// <para>Width and height arrive ALREADY SNAPPED, from the same rect every other draw in
        /// this file paints with -- so an underline's edges land exactly where its neighbours' do.
        /// Re-deriving the width from a raw cell width here put an antialiased seam at every
        /// attribute change inside an underlined span.</para>
        /// <para>The geometry and the pen are built once per cached run and replayed with it. The
        /// geometry is kept relative to the run's origin and translated into place, because the
        /// run's row changes as the screen scrolls while the shape does not.</para>
        /// <para>Shaped to sit with the decorations around it: as thick as a dotted or dashed line,
        /// one wave per cell, and centred where the font puts its underline -- as Windows Terminal
        /// draws it. It used to make two waves a cell along the cell's bottom edge, which read as a
        /// heavier line, below every other underline on the screen.</para>
        /// </remarks>
        private void DrawUnderline(DrawingContext context, CachedTextRun run, Point position,
                                   double width, double cellHeight)
        {
            var brush = run.UnderlineBrush;
            if (brush is null || width <= 0 || run.UnderlineStyle != XT.Common.UnderlineStyle.Curly)
                return;

            var thickness = StyledUnderlineThicknessFor(FontStyle.Normal, FontWeight.Normal);
            var x = position.X;

            // Where the font puts its underline, but never so low that a lobe and half the pen
            // fall out of the row: chopped flat when the row below had its own background fill,
            // bleeding into its glyphs when it did not -- the same escape sequence rendered
            // differently depending on the line under it.
            var centre = UnderlineCentre(cellHeight);
            if (AdjustUnderline)
                (centre, thickness) = DecorationBand(centre, thickness, _drawingMetrics.UnderlinePosition,
                    _drawingMetrics.UnderlineThickness, cellHeight, RenderScale, triple: true);
            else
                centre = Math.Min(centre, cellHeight - 1.5 * thickness);
            var amplitude = AdjustUnderline ? Math.Min(thickness, Math.Max(0, (cellHeight - thickness) / 2)) : thickness;
            var baseY = position.Y + centre;

            var cellWidth = run.CellCount > 0 ? width / run.CellCount : width;
            var period = Math.Max(4.0, cellWidth);

            var geometry = run.UnderlineGeometry;
            if (geometry is null)
            {
                // One quadratic bezier per half-period lobe instead of eight line segments
                // per period: smoother, and a quarter of the verbs. The sine's phase keeps
                // ABSOLUTE x in its argument so two adjacent runs continue one wave
                // instead of each restarting their own.
                double Wave(double dx) => amplitude * Math.Sin((x + dx) / period * Math.PI * 2.0);

                var half = period / 2.0;
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    ctx.BeginFigure(new Point(0, Wave(0)), false);

                    // First boundary of a whole lobe at or after the run's left edge.
                    var firstEdge = (Math.Floor(x / half) + 1) * half - x;
                    if (firstEdge > 0 && firstEdge < width)
                        ctx.QuadraticBezierTo(
                            new Point(firstEdge / 2.0, Wave(0) + (Wave(firstEdge) - Wave(0)) / 2.0
                                      + LobeSign(x, half) * amplitude / 2.0),
                            new Point(firstEdge, Wave(firstEdge)));

                    var dx = Math.Max(0.0, firstEdge);
                    while (dx + half <= width)
                    {
                        // A full lobe: endpoints on the axis, control at twice the peak.
                        ctx.QuadraticBezierTo(
                            new Point(dx + half / 2.0, LobeSign(x + dx, half) * amplitude * 2.0),
                            new Point(dx + half, 0));
                        dx += half;
                    }

                    if (dx < width)
                        ctx.QuadraticBezierTo(
                            new Point(dx + (width - dx) / 2.0,
                                      LobeSign(x + dx, half) * amplitude / 2.0 + Wave(width) / 2.0),
                            new Point(width, Wave(width)));

                    ctx.EndFigure(false);
                }
                geometry = g;
                run.UnderlineGeometry = geometry;
            }

            var pen = run.UnderlinePen ??= new ImmutablePen(brush.ToImmutable(), thickness);
            using var clip = AdjustUnderline ? context.PushClip(new Rect(position, new Size(width, cellHeight))) : default;
            using (context.PushTransform(Matrix.CreateTranslation(x, baseY)))
                context.DrawGeometry(null, pen, geometry);
        }

        /// <summary>Which way the sine lobe starting at this absolute position points.</summary>
        private static double LobeSign(double absoluteX, double halfPeriod)
            => Math.Floor(absoluteX / halfPeriod) % 2 == 0 ? 1.0 : -1.0;

        /// <summary>
        /// Blits one strip of a picture into the cells it belongs to.
        /// </summary>
        /// <remarks>
        /// The destination is derived from the cell grid rather than from the image's own pixel size, so a
        /// picture stays locked to the text it was placed among even after a font or DPI change has moved the
        /// grid out from under it. Tiles on the right and bottom edges cover only part of a cell, so the
        /// destination is scaled by how much of one the source actually holds -- stretching a half-tile over a
        /// whole cell is the difference between a picture and a smeared one.
        /// </remarks>
        private void DrawImageRun(DrawingContext context, CachedTextRun run,
                                  double startYPos, double rowHeight, double scale)
        {

            if (_imageRenderingUnavailable)
                return;

            if (!TryPlanImageBlit(run, startYPos, rowHeight, _charWidth, _charHeight, scale,
                                  out var source, out var destination, out var mapping))
                return;

            if (!_pictureCrops.TryGetValue((run.Placement!.Value.Serial, run.Image!, mapping), out var crop))
                crop = (source, destination);

            var bitmap = GetOrCreateBitmap(run.Image!);
            if (bitmap is null)
                return;

            try
            {
                // The whole placement's mapping, clipped to this row -- see MeasurePictureCrops. Nine
                // rows drawn this way sample identically to one draw, which is what keeps a
                // fractional display scale from putting a hairline at every strip boundary.
                using (context.PushClip(destination))
                    context.DrawImage(bitmap, crop.Source, crop.Destination);
            }
            catch (Exception ex) when (IndicatesNoRasterBackend(ex))
            {
                // The backend cannot draw a bitmap at all -- Consolonia runs this same control over text
                // cells, and the headless platform's recording context is the same. That will not change
                // on the next frame, so stop trying rather than throwing out of Render thirty times a
                // second, and let the text carry on drawing.
                _imageRenderingUnavailable = true;
                Debug.WriteLine($"[TerminalView] image rendering unavailable: {ex.Message}");
            }
            catch (Exception ex)
            {
                // Anything else is about THIS picture rather than the platform: a bitmap that will not
                // blit, a frame that ran out of memory. Remember the failure against the image so only
                // that one is skipped. Latching here instead would let a single bad picture turn every
                // picture off for the life of the control, and hide whatever caused it.
                if (_imageBitmaps.TryGetValue(run.Image!, out var cached))
                {
                    try { cached.Bitmap?.Dispose(); } catch { /* already gone; nothing to salvage */ }
                    cached.Bitmap = null;
                }

                Debug.WriteLine($"[TerminalView] could not draw image {run.Image!.Id}: {ex.Message}");
            }
        }

        /// <summary>
        /// Whether an exception from <c>DrawImage</c> means the platform has no raster surface at all,
        /// as opposed to something being wrong with one picture.
        /// </summary>
        /// <remarks>
        /// The distinction decides whether images are abandoned for the life of the control or only for
        /// the image that failed, so it is kept as a named predicate rather than an inline type test --
        /// it is a policy, and it is worth being able to assert on it directly.
        /// </remarks>
        internal static bool IndicatesNoRasterBackend(Exception exception)
            => exception is NotImplementedException or PlatformNotSupportedException or NotSupportedException;

        /// <summary>
        /// Whether a picture has already been drawn UNDER the columns <paramref name="start"/> to
        /// <paramref name="end"/>, so painting a background there would erase it.
        /// </summary>
        /// <remarks>
        /// Only the negative-z placements reach this list at the point it is asked, because the row
        /// pass draws those before the text and the rest after it. That is the whole distinction: a
        /// picture in front of the text is allowed to cover a background, a picture behind it is what
        /// the background was covering.
        /// </remarks>
        private static bool CoveredByBackdrop(List<XT.Graphics.LinePlacement> painted, int start, int end)
            => OverlapsAny(painted, start, end);

        /// <summary>
        /// The line's negative-z placements — the pictures its text sits ON TOP of. The row pass
        /// accumulates this list as it paints; the deferred sized-block pass runs after every row
        /// and has no such running state, so it derives the same set from the line directly.
        /// OrderedPlacements sorts by z, which is why the walk can stop at the first non-negative.
        /// </summary>
        private static List<XT.Graphics.LinePlacement> BackdropPlacements(BufferLine line)
        {
            var ordered = OrderedPlacements(line);
            if (ordered.Count == 0 || ordered[0].ZIndex >= 0)
                return EmptyPlacements;

            var backdrops = new List<XT.Graphics.LinePlacement>();
            foreach (var placement in ordered)
            {
                if (placement.ZIndex >= 0)
                    break;
                backdrops.Add(placement);
            }

            return backdrops;
        }

        private static bool OverlapsAny(List<XT.Graphics.LinePlacement> earlier, int start, int end)
        {
            foreach (var placement in earlier)
            {
                if (placement.Column < end && placement.EndColumn > start)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Works out which pixels of a picture a run shows and where on screen they go.
        /// </summary>
        /// <remarks>
        /// <para>Separated from the drawing so the arithmetic can be asserted directly. It is the part with
        /// something to get wrong, and it cannot be observed through a rendered frame: the headless platform's
        /// recording context throws from DrawImage.</para>
        /// <para>The destination comes off the cell grid rather than the picture's own pixel size, so an
        /// image stays locked to the text it was placed among after a font or DPI change has moved the
        /// grid.</para>
        /// <para>A run's <c>Cols</c> is its natural width and the caller has already clipped the columns to
        /// what the line can show, so the SOURCE has to be narrowed by the same proportion — otherwise a
        /// narrow window would squeeze the whole picture into fewer cells instead of showing less of it.</para>
        /// </remarks>
        internal static bool TryPlanImageBlit(CachedTextRun run, double startYPos, double rowHeight,
                                              double charWidth, double charHeight, double scale,
                                              out Rect source, out Rect destination)
            => TryPlanImageBlit(run, startYPos, rowHeight, charWidth, charHeight, scale,
                                out source, out destination, out _);

        /// <summary>
        /// Plans one row's blit: the strip of the picture it shows (<paramref name="source"/>,
        /// <paramref name="destination"/>) and the ONE mapping of the whole picture that every row
        /// of the placement shares (<paramref name="unifiedDest"/>).
        /// </summary>
        /// <remarks>
        /// The unified mapping is why fractional display scales stopped showing hairlines. Each row
        /// is its own DrawImage, and a sampler resamples each call independently, clamping at the
        /// source strip's edges instead of reading the neighbouring row's pixels -- so nine strips
        /// are not pixel-identical to one picture except at integer scales, which is why macOS at
        /// 2.0 looked perfect while Windows at 1.25 showed seams. Drawing every row as the WHOLE
        /// picture's mapping clipped to the row makes the nine draws mathematically one draw.
        /// The mapping is never snapped PER ROW: that would hand each row a slightly different
        /// transform -- the disease again. What is snapped is the whole picture's edges, worked out
        /// from the ideal row grid so every row gets the same ones; that is what lets two pictures
        /// side by side meet without a hairline. The CLIP (<paramref name="destination"/>) lands on
        /// device pixels too.
        /// </remarks>
        internal static bool TryPlanImageBlit(CachedTextRun run, double startYPos, double rowHeight,
                                              double charWidth, double charHeight, double scale,
                                              out Rect source, out Rect destination, out Rect unifiedDest)
        {
            source = default;
            destination = default;
            unifiedDest = default;

            if (run.Placement is not { } placement || run.Image is null)
                return false;
            if (run.CellCount <= 0 || charWidth <= 0 || charHeight <= 0)
                return false;
            if (placement.Cols <= 0 || placement.SrcWidth <= 0 || placement.SrcHeight <= 0)
                return false;

            // How much of the run's natural width is actually being drawn, and the slice of the
            // source that corresponds to it.
            var shown = Math.Min(run.CellCount, placement.Cols);
            var sourceWidth = (double)placement.SrcWidth * shown / placement.Cols;
            if (sourceWidth <= 0)
                return false;

            // The offsets shift the picture inside its first cell without enlarging the box, so what
            // overflows the last cell is clipped. They are in image pixels, and the cell they shift
            // within is a screen cell, so they cross over as a fraction of one.
            var cell = run.Image.CellWidth > 0 ? run.Image.CellWidth : 1;
            var cellHigh = run.Image.CellHeight > 0 ? run.Image.CellHeight : 1;
            var offsetX = placement.OffsetX / (double)cell * charWidth;
            var offsetY = placement.OffsetY / (double)cellHigh * charHeight;

            // How many source pixels one cell of THIS placement covers. For a natural placement it
            // is the image's own cell metric -- one image pixel per screen-cell pixel, edges left
            // unstretched. For a c/r-stretched placement it is the placement's share of its box, so
            // a full row's strip fills exactly one row and a full run fills its columns: drawing
            // those at natural size was the striping in every scaled picture, and the clipping in
            // every shrunken one. Zero means an emulator from before the field existed -- natural.
            // Zero means a NATURAL placement (or an emulator from before the field existed):
            // the image's own cell metric, edges unstretched. Non-zero means stretched into a
            // c/r box -- and then the destination is taken from the ROW GEOMETRY, not converted
            // back from source pixels: the emulator slices strips to whole pixels, and a 37px
            // strip against a 37.375px/row ratio drawn by conversion comes out a fraction of a
            // pixel short of its row. Repeated every row, that is a hairline seam across every
            // scaled picture. The strip is one full row of the box by construction, so fill the
            // row and let the rounding be a sub-pixel sampling shift instead.
            var stretched = placement.PxPerCellX > 0 || placement.PxPerCellY > 0;
            double pxPerCellX = placement.PxPerCellX > 0 ? placement.PxPerCellX : cell;
            double pxPerCellY = placement.PxPerCellY > 0 ? placement.PxPerCellY : cellHigh;

            // The destination is the picture's OWN size expressed in screen pixels, not the box of
            // cells it was assigned. Those agree for every full cell and disagree at the edges, which
            // is exactly where the stretching showed.
            //
            // A picture whose width is not a whole number of cells still occupies a whole number of
            // cells in the buffer, so drawing it across all of them stretched it sideways to fill the
            // remainder. Worse vertically: the LAST row of a picture usually has fewer pixels left
            // than a cell is tall, and that short strip was being stretched over a full text row --
            // so the bottom of every picture was subtly taller than the rest of it.
            //
            // srcWidth and srcHeight are in image pixels and cell/cellHigh say how many of those make
            // one cell, which is the same conversion the offsets above already use.
            var drawnWidth = stretched ? shown * charWidth : sourceWidth / pxPerCellX * charWidth;

            // rowHeight, NOT charHeight, and that is the whole of the hairline bug on Windows.
            // The row's box is snapped to device pixels -- startYPos and startYPos + rowHeight are
            // both Snap() results -- while charHeight is the unsnapped ideal. At a fractional
            // display scale the two disagree: 13.0 at 1.25 makes rows alternate 16 and 17 device
            // pixels, so on every stretched row a strip measured in charHeight stops one pixel short
            // of the row it fills, the next row's clip starts at the row boundary, and the terminal
            // background shows through the gap. Measured: pure black 1px lines every fourth row,
            // 65 device pixels apart, on natural placements only -- the stretched branch has filled
            // rowHeight since the c/r-box fix and never showed them.
            //
            // Only the CLIP moves. mapScaleY below stays on charHeight, because that is the shared
            // transform every row of the placement draws through, and rowHeight varies row to row.
            var drawnHeight = stretched ? rowHeight : placement.SrcHeight / pxPerCellY * rowHeight;

            // Clip the shifted destination to the cell box. Cropping the source by the same
            // proportions is essential: merely shortening the destination would squeeze the full
            // source into it and recreate the edge stretching this method is meant to remove.
            var boxLeft = run.StartX * charWidth;
            var boxRight = (run.StartX + shown) * charWidth;
            var rawLeft = boxLeft + offsetX;
            var rawTop = startYPos + offsetY;
            var clippedLeft = Math.Max(boxLeft, rawLeft);
            var clippedRight = Math.Min(boxRight, rawLeft + drawnWidth);
            var clippedTop = Math.Max(startYPos, rawTop);
            var clippedBottom = Math.Min(startYPos + rowHeight, rawTop + drawnHeight);

            if (clippedRight <= clippedLeft || clippedBottom <= clippedTop)
                return false;

            var sourceX = clippedLeft == rawLeft
                ? placement.SrcX
                : placement.SrcX + (clippedLeft - rawLeft) / drawnWidth * sourceWidth;
            var sourceY = clippedTop == rawTop
                ? placement.SrcY
                : placement.SrcY + (clippedTop - rawTop) / drawnHeight * placement.SrcHeight;
            var clippedSourceWidth = clippedLeft == rawLeft && clippedRight == rawLeft + drawnWidth
                ? sourceWidth
                : (clippedRight - clippedLeft) / drawnWidth * sourceWidth;
            var clippedSourceHeight = clippedTop == rawTop && clippedBottom == rawTop + drawnHeight
                ? placement.SrcHeight
                : (clippedBottom - clippedTop) / drawnHeight * placement.SrcHeight;

            // The shared whole-picture mapping. rawLeft is where THIS strip's source origin lands,
            // so walking back by the source origin itself gives where image pixel (0,0) lands.
            //
            // Its EDGES are snapped, the same way the cell grid is. The clip lands on device
            // pixels, and a picture edge that did not -- a whole-cell picture whose cells are 12.6
            // device pixels wide ends at x.8 -- covered its last device column only partly; that
            // column blended with the background, a hairline wherever two pictures meet, across a
            // tiled picture at every tile boundary. An edge on a cell boundary now lands exactly
            // where the clip does, both being Snap of the same position.
            //
            // The vertical position comes from the ideal row top rather than the snapped startYPos:
            // startYPos is Snap(row * charHeight), whose rounding differs row to row, and the mapping
            // must be the same from every row of the placement.
            var mapScaleX = charWidth / pxPerCellX;
            var mapScaleY = charHeight / pxPerCellY;
            var idealRowTop = Math.Round(startYPos / charHeight) * charHeight;
            var pictureLeft = rawLeft - placement.SrcX * mapScaleX;
            var pictureTop = idealRowTop + offsetY - placement.SrcY * mapScaleY;
            var snappedLeft = Snap(pictureLeft, scale);
            var snappedTop = Snap(pictureTop, scale);
            unifiedDest = new Rect(
                snappedLeft,
                snappedTop,
                Snap(pictureLeft + run.Image.PixelWidth * mapScaleX, scale) - snappedLeft,
                Snap(pictureTop + run.Image.PixelHeight * mapScaleY, scale) - snappedTop);

            var startX = Snap(clippedLeft, scale);
            var endX = Snap(clippedRight, scale);
            var topY = Snap(clippedTop, scale);
            var endY = Snap(clippedBottom, scale);

            destination = new Rect(startX, topY, Math.Max(0, endX - startX), Math.Max(0, endY - topY));
            if (destination.Width <= 0 || destination.Height <= 0)
            {
                destination = default;
                return false;
            }

            source = new Rect(sourceX, sourceY, clippedSourceWidth, clippedSourceHeight);
            return true;
        }

        /// <summary>
        /// Gets the bitmap for a picture, uploading its pixels the first time it is seen.
        /// </summary>
        /// <remarks>
        /// Internal rather than private so the cache rule can be asserted directly. It cannot be
        /// observed through a rendered frame -- the headless platform's recording context throws
        /// from DrawImage -- and "re-uploads when the frame changes, and only then" is exactly the
        /// kind of rule that silently stops holding.
        /// </remarks>
        internal Bitmap? GetOrCreateBitmap(XT.Graphics.TerminalImage image)
        {
            // A cached null is a remembered failure — worth keeping, so a picture that cannot be uploaded is not
            // retried thirty times a second.
            if (_imageBitmaps.TryGetValue(image, out var existing))
            {
                // An animated picture changes under a cache keyed on the image. The emulator bumps a
                // serial whenever the visible pixels move, so comparing that is enough to spot a
                // stale upload without comparing the pixels themselves. A still picture never moves,
                // and its serial stays zero, so this costs it an integer comparison per frame.
                if (existing.FrameSerial == image.FrameSerial)
                    return existing.Bitmap;

                try { existing.Bitmap?.Dispose(); } catch { /* already gone; nothing to salvage */ }

                existing.Bitmap = TryCreateBitmap(image);
                existing.FrameSerial = image.FrameSerial;
                return existing.Bitmap;
            }

            var bitmap = TryCreateBitmap(image);
            _imageBitmaps.Add(image, new CachedBitmap { Bitmap = bitmap, FrameSerial = image.FrameSerial });
            return bitmap;
        }

        /// <summary>Uploads a picture's current pixels, or remembers that it cannot be done.</summary>
        private static Bitmap? TryCreateBitmap(XT.Graphics.TerminalImage image)
        {
            try
            {
                return CreateBitmap(image);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TerminalView] could not upload image {image.Id}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Disposes every cached bitmap and empties the cache.
        /// </summary>
        /// <remarks>
        /// The weak table drops its entries by itself once the emulator lets go of the pictures, but that only
        /// makes the bitmaps collectable -- it does not free what they hold on the GPU until a finaliser runs.
        /// A terminal being torn down knows it is finished with all of them, and a program animating with Sixel
        /// produces one per frame, so it is worth saying so rather than waiting.
        /// </remarks>
        private void ReleaseImageBitmaps()
        {
            foreach (var entry in _imageBitmaps)
            {
                if (entry.Value is not { } cached)
                    continue;

                cached.Bitmap?.Dispose();
                cached.Bitmap = null;
            }

            _imageBitmaps.Clear();

            foreach (var entry in _stripBitmaps)
            {
                entry.Value.Bitmap?.Dispose();
                entry.Value.Bitmap = null;
            }

            _stripBitmaps.Clear();

            _pictures.Clear();
        }

        /// <summary>
        /// Uploads a decoded picture's pixels into a bitmap.
        /// </summary>
        /// <remarks>
        /// Separated from the caching so the upload itself can be asserted: the byte order and the stride
        /// handling are the two things here that fail silently, as a picture with its colours swapped or its
        /// rows sheared rather than as an error.
        /// <para>Immutable, not a <see cref="WriteableBitmap"/>. A picture never changes once uploaded
        /// -- an animation frame gets a new upload -- and on a GPU-backed surface Skia can keep an
        /// immutable image's texture and reuse it, where a mutable bitmap's pixels may change at any
        /// time, so it is copied and sent again on every draw. With a SixelBuffer app on screen that
        /// is hundreds of pictures, drawn a row at a time, every frame.</para>
        /// </remarks>
        internal static Bitmap CreateBitmap(XT.Graphics.TerminalImage image)
        {
            int rowBytes = image.PixelWidth * 4;
            var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(rowBytes * image.PixelHeight);
            try
            {
                CopyPixels(image, buffer, rowBytes);

                // The constructor copies the pixels into the bitmap, so the buffer is ours to free.
                return new Bitmap(
                    PixelFormat.Bgra8888,
                    AlphaFormat.Unpremul,
                    buffer,
                    new PixelSize(image.PixelWidth, image.PixelHeight),
                    new Vector(96, 96),
                    rowBytes);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// Draws a cached glyph run at <paramref name="position"/>.
        /// </summary>
        /// <remarks>
        /// Through a TRANSFORM rather than by moving the run. A cached run is replayed at a different
        /// screen row every time the buffer scrolls, so its origin has to change -- and the two ways
        /// to do that are not equivalent. Setting BaselineOrigin measured at 2,914ns and 1,032 bytes
        /// against 1,948ns and 32 for a translate, because assigning it discards what the run had
        /// worked out about itself. It is also a write to an object the context may not have consumed
        /// yet, which a transform never is.
        /// </remarks>
        private void DrawGlyphs(DrawingContext context, CachedTextRun run, Point position)
        {
            using (context.PushTransform(Matrix.CreateTranslation(position.X, position.Y)))
            {
                if (_variableFonts?.DrawGlyphs(context, run.Glyphs!, run.Foreground ?? Brushes.Transparent, VariationStroke) == true)
                    return;
                context.DrawGlyphRun(run.Foreground ?? Brushes.Transparent, run.Glyphs!);
                DrawOutlines(context, run.Foreground, run, null);
            }
        }

        /// <summary>
        /// Draws shaped text whose first cell's top-left is <paramref name="origin"/>, on the adjusted
        /// grid -- see <see cref="CellWidthAdjustmentProperty"/>.
        /// </summary>
        /// <remarks>
        /// <para>The shaper lays a run out at the FONT's advance, so with the cell made narrower or
        /// wider each glyph after the first lands further from its column -- a fraction of a pixel per
        /// cell, a whole column across a long ligature run. FormattedText has no letter spacing to
        /// correct that with, so the run is drawn under a horizontal scale of adjusted cell over font
        /// cell: the run's natural width, which is its cell count times the font's cell, becomes its
        /// cell count times the adjusted one, and every glyph lands on its own column. The glyphs are
        /// narrowed or widened by the same few percent, where the glyph-run path keeps them as drawn.</para>
        /// <para>Vertically it is placed like every glyph, centred in the adjusted row.</para>
        /// <para>With no adjustment this is exactly the DrawText it replaced.</para>
        /// </remarks>
        private void DrawCellText(DrawingContext context, FormattedText text, Point origin,
                                  IBrush? ink = null, CachedTextRun? run = null, bool varied = false)
        {
            var variations = (run?.Varied ?? varied) ? _variableFonts : null;
            var stretch = _fontCellWidth > 0 && _charWidth > 0 ? _charWidth / _fontCellWidth : 1.0;
            if (stretch == 1.0 && TextOffsetY == 0 && (ink is null || _fontOptions?.Thicken != true))
            {
                if (variations?.DrawText(context, text, origin, ink is null ? 0 : VariationStroke) != true)
                    context.DrawText(text, origin);
                return;
            }

            var place = Matrix.CreateScale(stretch, 1.0) * Matrix.CreateTranslation(origin.X, origin.Y + TextOffsetY);
            using (context.PushTransform(place))
            {
                if (variations?.DrawText(context, text, default, ink is null ? 0 : VariationStroke) == true)
                    return;
                context.DrawText(text, default);
                DrawOutlines(context, ink, run, text);
            }
        }

        /// <summary>
        /// A glyph run for <paramref name="text"/>, or null when this run has to go through
        /// <see cref="FormattedText"/> instead.
        /// </summary>
        /// <remarks>
        /// <para>WHY AT ALL: FormattedText is lazy. Building one costs 33ns because it does nothing;
        /// the shaping happens inside DrawText, on every frame, for every run -- measured at 14,777ns
        /// and 4,032 bytes a call, which is essentially the whole cost of a frame. A terminal does not
        /// need that, because a run's TEXT never changes between frames, only where it is drawn. So
        /// the shaping is done once here and the result blitted: 1,948ns and 32 bytes.</para>
        /// <para>WHY A FAST PATH RATHER THAN A REPLACEMENT: everything FormattedText does that this
        /// does not is real. It picks fallback fonts for characters the primary font lacks, it shapes
        /// clusters, it handles bidi. This takes only the runs where none of that applies and hands
        /// back null for the rest, which is the same division XTerm.NET's print path draws for the
        /// same reason.</para>
        /// <para>The conditions, and what each one is protecting:</para>
        /// <list type="bullet">
        /// <item>ONE CHAR PER CELL. A cluster puts several chars in one cell, so the char count and
        /// the column count stop agreeing and per-cell advances cannot be assigned.</item>
        /// <item>NO SURROGATES. An astral codepoint is two chars and is usually an emoji, which needs
        /// a fallback font and often a colour one.</item>
        /// <item>EVERY GLYPH PRESENT. Glyph 0 is .notdef -- the tofu box. The primary font not having
        /// a character is exactly when fallback is needed, so it is exactly when to decline.</item>
        /// <item>NO DECORATIONS. Those are set on the FormattedText itself.</item>
        /// </list>
        /// <para>Advances are set explicitly to the cell width rather than taken from the font. For a
        /// monospace face the two agree, and pinning them means they agree by construction rather
        /// than by assumption -- a fraction of a pixel of drift per cell would be a hundred and twenty
        /// of them across a line.</para>
        /// </remarks>
        private GlyphRun? TryBuildGlyphRun(string text, int cellCount, Typeface face)
        {
            if (!GlyphRunFastPathEnabled)
                return null;

            if (text.Length == 0 || text.Length != cellCount || _charWidth <= 0)
                return null;

            var glyphTypeface = GlyphTypefaceFor(face);
            if (glyphTypeface is null)
                return null;

            if (IsVaried(face))
                return ShapeVariableCells(text, glyphTypeface);

            var map = glyphTypeface.CharacterToGlyphMap;
            var glyphs = new GlyphInfo[text.Length];

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsSurrogate(c))
                    return null;

                if (!map.TryGetGlyph(c, out var glyph) || glyph == 0)
                    return null;

                glyphs[i] = new GlyphInfo(glyph, i, _charWidth, default);
            }

            return new GlyphRun(glyphTypeface, EffectiveFontSize, text.AsMemory(), glyphs,
                                baselineOrigin: new Point(0, _baseline));
        }

        /// <summary>
        /// A glyph run drawing one cell's <paramref name="codePoint"/> from the font fallback would
        /// pick, fitted to the cell; null when no font has it, which leaves it to FormattedText.
        /// </summary>
        /// <remarks>
        /// <para>The same reasoning as <see cref="TryBuildGlyphRun"/>, applied to the one cell that
        /// path declines: drawn through FormattedText, the cell got the fallback font's advance and
        /// baseline instead of the grid's. Here it is positioned by the grid's baseline, its ink is
        /// centred in the cell, and ink wider than the cell is drawn at a smaller size so it stays
        /// inside it instead of running over the next one.</para>
        /// <para>Fallback is the font chain first, in order, and then whatever the platform offers --
        /// the order FormattedText searches in, so the glyph is the one it would have drawn.</para>
        /// </remarks>
        private GlyphRun? TryBuildFallbackGlyphRun(int codePoint, string text, FontStyle style, FontWeight weight, Typeface face)
        {
            // One glyph for one codepoint: a run that picked up anything more is the shaper's.
            if (!GlyphRunFastPathEnabled || _charWidth <= 0 || text.Length != (codePoint > 0xFFFF ? 2 : 1))
                return null;

            var key = (codePoint, style, weight);
            if (!_fallbackGlyphs.TryGetValue(key, out var fallback))
                _fallbackGlyphs[key] = fallback = ResolveFallbackGlyph(codePoint, face);
            if (fallback is null)
                return null;

            // By the INK, not the advance. A symbol font's advance carries generous side bearings --
            // U+23F5's is nearly two cells, its ink well under one -- and fitting the advance drew
            // the glyph at half the size it needed to be.
            var size = EffectiveFontSize;
            if (fallback.InkWidthEm * size > _charWidth)
                size = _charWidth / fallback.InkWidthEm;

            // Centred in the cell as drawn. DrawLineRuns moves every glyph run by _glyphOffset, which
            // is where an ordinary glyph sits in an adjusted cell; this one is centred on its own, so
            // that move is taken back out of it.
            var offset = (_charWidth - fallback.InkWidthEm * size) / 2 - fallback.InkLeftEm * size - _glyphOffset.X;
            var glyphs = new[] { new GlyphInfo(fallback.Glyph, 0, _charWidth, new Vector(offset, 0)) };
            return new GlyphRun(fallback.Typeface, size, text.AsMemory(), glyphs,
                                baselineOrigin: new Point(0, _baseline));
        }

        /// <summary>
        /// The glyph the shaper draws for one codepoint on its own under <paramref name="features"/>,
        /// or <paramref name="cmapGlyph"/> when it does not shape to exactly one real glyph.
        /// </summary>
        internal static ushort ShapedGlyph(GlyphTypeface typeface, int codePoint, IReadOnlyList<FontFeature> features,
                                           ushort cmapGlyph)
        {
            try
            {
                var shaped = TextShaper.Current.ShapeText(char.ConvertFromUtf32(codePoint).AsMemory(),
                    new TextShaperOptions(typeface, 16, fontFeatures: features));
                return shaped.Length == 1 && shaped[0].GlyphIndex != 0 ? shaped[0].GlyphIndex : cmapGlyph;
            }
            catch
            {
                return cmapGlyph;
            }
        }

        private FallbackGlyph? ResolveFallbackGlyph(int codePoint, Typeface face)
        {
            try
            {
                foreach (var name in face.FontFamily.FamilyNames)
                {
                    if (FontManager.Current.TryGetGlyphTypeface(InFamily(face, new FontFamily(name)), out var candidate)
                        && Fallback(candidate) is { } found)
                        return found;
                }

                if (FontManager.Current.TryMatchCharacter(codePoint, face.Style, face.Weight, face.Stretch, face.FontFamily,
                                                          CultureInfo.CurrentCulture, out var matched)
                    && FontManager.Current.TryGetGlyphTypeface(matched, out var platform))
                    return Fallback(platform);
            }
            catch
            {
                // As in GlyphTypefaceFor: a font the manager cannot open sends the cell to
                // FormattedText, which is where it went before.
            }
            return null;

            FallbackGlyph? Fallback(GlyphTypeface typeface)
            {
                if (!typeface.CharacterToGlyphMap.TryGetGlyph(codePoint, out var glyph) || glyph == 0)
                    return null;

                // The host's features apply to a fallback face as much as to the primary one: a
                // slashed zero or a stylistic set's alternate replaces the cmap glyph here too. One
                // codepoint in one cell, so only a substitution of the character alone can apply.
                if (_shaping is { Requested: true, Features: { } features })
                    glyph = ShapedGlyph(typeface, codePoint, features, glyph);

                // The ink from the glyph's outline, measured once at a size of 1 em. GlyphMetrics
                // is no help: its Width is the advance and its Height is 0.
                using var probe = new GlyphRun(typeface, 1, char.ConvertFromUtf32(codePoint).AsMemory(),
                                         new[] { new GlyphInfo(glyph, 0, 0) }, baselineOrigin: new Point(0, 0));
                if (probe.BuildGeometry() is { Bounds: { Width: > 0 } ink })
                    return new FallbackGlyph(typeface, glyph, ink.X, ink.Width);

                var em = (double)typeface.Metrics.DesignEmHeight;
                return em > 0 && typeface.TryGetHorizontalGlyphAdvance(glyph, out var advance)
                    ? new FallbackGlyph(typeface, glyph, 0, advance / em)
                    : null;
            }
        }

        /// <summary>The glyph typeface for a style and weight, resolved once per font.</summary>
        private GlyphTypeface? GlyphTypefaceFor(FontStyle style, FontWeight weight)
            => GlyphTypefaceFor(new Typeface(FontFamily, style, weight));

        private GlyphTypeface? GlyphTypefaceFor(Typeface face)
        {
            if (_glyphTypefaces.TryGetValue(face, out var cached))
                return cached;

            GlyphTypeface? resolved;
            try
            {
                resolved = face.GlyphTypeface;
            }
            catch
            {
                // A font that cannot produce a glyph typeface is not an error worth surfacing from a
                // render: it means this run takes the FormattedText path, which is where it would
                // have gone anyway before any of this existed.
                resolved = null;
            }

            _glyphTypefaces[face] = resolved;
            return resolved;
        }

        private void RenderHoveredUrl(DrawingContext context, int viewportY, double scale)
        {
            var link = _hoveredLink;
            if (link == null) return;

            Pen? pen = null;
            foreach (var segment in link.Segments)
            {
                int screenRow = segment.Line - viewportY;
                if (screenRow < 0 || screenRow >= _terminal.Rows) continue;

                var cellScale = RowCellScale(segment.Line);
                var startX = Snap(segment.StartCol * _charWidth * cellScale, scale);
                var endX = Snap((segment.EndCol + 1) * _charWidth * cellScale, scale);
                var y = Snap((screenRow + 1) * _charHeight - 1, scale);

                pen ??= new Pen(Foreground, 1);
                context.DrawLine(pen, new Point(startX, y), new Point(endX, y));
            }
        }

        /// <summary>
        /// Draws every OSC 66 block the row pass recorded. Each cell with content inside a run is
        /// its own block (w=0 gives every grapheme one; a single w&gt;0 block is one wide anchor
        /// cell), drawn at <c>scale * n/d</c> times the base size inside a box of the cell's
        /// columns by the run's rows, aligned per the sizing's v and h — the parts of the
        /// protocol the emulator stores but only a renderer can honour.
        /// </summary>
        private void RenderSizedBlocks(DrawingContext context, double scale, PaddingEdges? edges)
        {
            if (_sizedBlockDraws.Count == 0)
                return;

            // Clipped to the content area, because a sized block is deliberately BIGGER than the
            // cells it was placed in -- that is what OSC 66 is for. A block near the top row extends
            // above it and one on the last row extends below, and both were painted outside the
            // control entirely, over whatever the host had above or below the terminal.
            //
            // Around the whole pass rather than per block: they are drawn together, after every row,
            // so one clip covers all of them for one push.
            var content = new Rect(0, 0, _terminal.Cols * _charWidth, _terminal.Rows * _charHeight);

            using var clip = context.PushClip(content);

            foreach (var draw in _sizedBlockDraws)
            {
                if (!_highlightCells || draw.Run.Rows == 1)
                {
                    PaintBlock(draw, draw.ScreenY);
                    continue;
                }

                // The box and glyph stay anchored. Only the clip and highlight
                // follow the visible row, including blocks starting above it.
                for (int y = Math.Max(0, draw.ScreenY); y < Math.Min(_terminal.Rows, draw.ScreenY + draw.Run.Rows); y++)
                {
                    double top = Snap(y * _charHeight, scale);
                    double bottom = Snap((y + 1) * _charHeight, scale);
                    using var slice = context.PushClip(new Rect(0, top, content.Width, bottom - top));
                    PaintBlock(draw, y);
                }
            }

            void PaintBlock(SizedBlockDraw draw, int screenY)
            {
                var line = draw.Line;
                var run = draw.Run;
                var sizing = run.Sizing;
                var highlights = HighlightsFor(line, screenY, sized: true);

                // Once per block, and only when the floor is on — the common frame pays nothing.
                var blockBackdrops = _minimumContrast.Active ? BackdropPlacements(line) : EmptyPlacements;

                var fraction = sizing.Numerator > 0 && sizing.Denominator > 0
                    ? sizing.Numerator / (double)sizing.Denominator
                    : 1.0;
                var magnify = sizing.Scale * fraction;
                if (magnify <= 0)
                    return;

                for (int x = run.Column; x < run.EndColumn && x < line.Length;)
                {
                    var cell = line[x];
                    // Only a continuation cell is skipped outright -- it has no box of its own.
                    if (cell.Width <= 0)
                    {
                        x++;
                        continue;
                    }

                    var boxX = Snap(x * _charWidth, scale);
                    var boxRight = Snap((x + cell.Width) * _charWidth, scale);
                    // Snap the far edge independently, just like the surface
                    // gaps and highlight slices. Rounded row heights do not add.
                    var boxBottom = Snap((draw.ScreenY + run.Rows) * _charHeight, scale);
                    var box = new Rect(boxX, draw.StartYPos,
                        Math.Max(0, boxRight - boxX), Math.Max(0, boxBottom - draw.StartYPos));

                    var background = cell.GetBackgroundBrush(_palette, this.Background);
                    var foreground = cell.GetForegroundBrush(_palette, this.Foreground, _boldIsBright, faintOpacity: 1.0);
                    // The same swap ladder the normal run path applies: inverse, DECSCNM, blink.
                    bool swapped = false;
                    if (cell.Attributes.IsInverse())
                        (foreground, background, swapped) = (background, foreground, !swapped);
                    if (_terminal.ReverseVideo)
                        (foreground, background, swapped) = (background, foreground, !swapped);

                    // The contrast floor applies wherever a cell's text is drawn, in the same slot:
                    // after the swaps, before conceal. A sized block is one cell's glyph, so the
                    // exemption test sees just that. The backdrop check is the run path's rule,
                    // rebuilt from the line because this deferred pass has no running painted list.
                    if (_minimumContrast.Active
                        && !CoveredByBackdrop(blockBackdrops, x, x + cell.Width)
                        && !MinimumContrast.IsExemptRun(cell.Content)
                        && foreground is ISolidColorBrush blockFgSolid
                        && background is ISolidColorBrush blockBgSolid
                        && BufferCellExtensions.IsFullyOpaque(background))
                    {
                        var contrasted = _minimumContrast.Apply(blockFgSolid.Color, blockBgSolid.Color);
                        if (contrasted != blockFgSolid.Color)
                            foreground = new SolidColorBrush(contrasted, blockFgSolid.Opacity);
                    }

                    // And here, the third place a cell's text is drawn. OSC 66 blocks shape their
                    // own runs too.
                    // Faint after the swaps too: it dims the glyph, never the fill. See ApplyFaint.
                    IBrush? highlight = null;
                    if (highlights != null)
                    {
                        var kind = highlights[x];
                        for (int i = x + 1; i < Math.Min(x + cell.Width, line.Length); i++)
                            if (highlights[i] > kind)
                                kind = highlights[i];
                        highlight = HighlightBrush(kind, ref foreground, background);
                    }
                    foreground = cell.ApplyFaint(foreground, _faintOpacity);
                    foreground = cell.ApplyConceal(foreground);
                    foreground = cell.ApplyBlinkPhase(foreground, this._cursorBlinkOn);

                    // ReverseVideo for the reason the run path gives: a cancelled double swap leaves
                    // the cell's background differing from the inverted surface.
                    var hasFill = swapped || _terminal.ReverseVideo || cell.GetBackgroundColor(_palette).HasValue;
                    if (screenY == draw.ScreenY || (screenY == 0 && draw.ScreenY < 0))
                        edges?.RecordSized(draw.ScreenY, x, cell.Width, run.Rows, hasFill ? background : null, cell);
                    if (hasFill)
                        FillCellBackground(context, background, box);
                    if (highlight != null)
                        context.FillRectangle(highlight, box);

                    // A blank cell has nothing to shape, but its background belongs to the block and is
                    // already down. This pass is the ONLY thing that paints inside the run -- the row
                    // pass skipped every column of it -- so skipping a space before the fill punched an
                    // unpainted notch between the words of a coloured heading.
                    if (string.IsNullOrEmpty(cell.Content) || cell.Content == " ")
                    {
                        x += cell.Width;
                        continue;
                    }

                    var typeface = CellFace(cell, MappedFamily(cell.CodePoint));
                    var formatted = new FormattedText(
                        cell.Content, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        typeface, EffectiveFontSize, foreground);
                    ApplyFontFeatures(formatted);

                    // The glyph is drawn at base size under a scale transform, exactly as
                    // DECDWL/DECDHL lines are — the transform is what makes it big, so hinting,
                    // fallback and shaping all behave as they do everywhere else.
                    // Fitted to the adjusted grid like every other shaped run (see DrawCellText): the
                    // font's advance times adjusted cell over font cell, so a narrowed cell scales the
                    // glyph into its box rather than clipping it.
                    var stretch = _fontCellWidth > 0 && _charWidth > 0 ? _charWidth / _fontCellWidth : 1.0;
                    var drawnWidth = formatted.Width * stretch * magnify;
                    var drawnHeight = draw.RowHeight * magnify;

                    var alignX = sizing.HorizontalAlignment switch
                    {
                        XT.Common.TextSizeHorizontalAlignment.Right => box.Right - drawnWidth,
                        XT.Common.TextSizeHorizontalAlignment.Center => box.X + (box.Width - drawnWidth) / 2,
                        _ => box.X,
                    };
                    var alignY = sizing.VerticalAlignment switch
                    {
                        XT.Common.TextSizeVerticalAlignment.Bottom => box.Bottom - drawnHeight,
                        XT.Common.TextSizeVerticalAlignment.Center => box.Y + (box.Height - drawnHeight) / 2,
                        _ => box.Y,
                    };

                    using (context.PushClip(box))
                    {
                        var toOrigin = Matrix.CreateTranslation(-alignX, -alignY);
                        var grow = Matrix.CreateScale(magnify * stretch, magnify);
                        var back = Matrix.CreateTranslation(alignX, alignY);
                        using (context.PushTransform(toOrigin * grow * back))
                        {
                            // Down by the row's glyph offset, which the transform magnifies with the row.
                            var iconScale = LimitIcon(cell) ? IconScale(null, formatted) : 1;
                            using var icon = iconScale < 1
                                ? context.PushTransform(ScaleIcon(iconScale, new Point(alignX, alignY), formatted.Width))
                                : default;
                            var origin = new Point(alignX, alignY + TextOffsetY);
                            if (!IsVaried(typeface) ||
                                _variableFonts?.DrawText(context, formatted, origin, VariationStroke) != true)
                            {
                                context.DrawText(formatted, origin);
                                if (_fontOptions?.Thicken == true)
                                    using (context.PushTransform(Matrix.CreateTranslation(origin.X, origin.Y)))
                                        DrawOutlines(context, foreground, null, formatted);
                            }
                        }
                    }

                    x += cell.Width;
                }
            }
        }

        private static Matrix DoubledTransform(LineAttribute attribute, double top, double height)
        {
            var shift = attribute == LineAttribute.DoubleHeightBottom ? -height : 0;
            return Matrix.CreateTranslation(0, -top)
                * Matrix.CreateScale(2, attribute.IsDoubleHeight() ? 2 : 1)
                * Matrix.CreateTranslation(0, top + shift);
        }

        /// <summary>
        /// Renders a double-width or double-height line using transforms and clipping.
        /// </summary>
        private void RenderDoubleWidthLine(DrawingContext context, BufferLine line, int screenY, double startYPos, double rowHeight, LineAttribute lineAttr, double scale, PaddingEdges? edges)
        {
            var caret = ShapingCaret(screenY);
            var checkEdge = edges?.CheckRow(screenY, line) == true;
            // Don't cache double-width lines (transform makes caching complex)
            line.Cache = null;

            // Calculate the clip rect for this row
            var clipRect = new Rect(0, startYPos, _terminal.Cols * _charWidth, rowHeight);

            using (context.PushClip(clipRect))
            {
                using (context.PushTransform(DoubledTransform(lineAttr, startYPos, rowHeight)))
                {
                    // Render the line content at normal size - the transform will scale it
                    // Only render the first half of the columns since they'll be doubled
                    // Rounded UP, because the division truncates and the cell it truncates away is
                    // the rightmost one on screen. An odd number of columns leaves half a cell of
                    // room at the right edge; a doubled row that reaches the edge -- the border of
                    // a box, which is exactly what vttest draws -- puts its last character there,
                    // and walking Cols / 2 dropped it. The box lost its right-hand side, and only
                    // at odd widths, which is why resizing the window appeared to fix and unfix it.
                    //
                    // Drawing it is safe: the PushClip above trims whatever hangs past the edge, so
                    // the extra cell is clipped rather than spilling.
                    int effectiveCols = (_terminal.Cols + 1) / 2;

                    // Pictures, which this path used to skip entirely -- so a picture on a line a
                    // program had doubled simply disappeared, and the text still stored in those
                    // cells was drawn in its place. Vanishing would have been the lesser bug.
                    //
                    // Inside the transform with everything else, so a doubled picture is doubled by
                    // the same matrix that doubles the text around it. The runs are collected into a
                    // list that is thrown away: this path sets line.Cache = null a few lines up,
                    // because a transform is not something a cached draw list can carry.
                    var highlights = HighlightsFor(line, screenY);
                    var dwPlacements = OrderedPlacements(line);
                    var dwPainted = new List<XT.Graphics.LinePlacement>();
                    var dwScratch = new List<CachedTextRun>();
                    var dwNext = 0;

                    for (; dwNext < dwPlacements.Count && dwPlacements[dwNext].ZIndex < 0; dwNext++)
                    {
                        AppendImageRun(line, dwPlacements[dwNext], dwScratch, dwPainted);
                        dwPainted.Add(dwPlacements[dwNext]);
                    }

                    // Drawn on the spot rather than left to a later pass: collecting no longer paints
                    // anything by itself, and these have to go down inside the transform that doubles
                    // them, before the text that sits on top of them.
                    if (edges != null)
                        foreach (var backing in dwScratch)
                            if (backing.Background != null)
                                edges.Record(screenY, 2 * backing.StartX, 2 * backing.CellCount, backing.Background);
                    DrawLineRuns(context, dwScratch, startYPos, rowHeight, scale);
                    dwScratch.Clear();

                    for (int x = 0; x < effectiveCols && x < line.Length;)
                    {
                        var cell = line[x];
                        string text = String.Empty;
                        int cellCount = 0;
                        int runStartX = 0;
                        var mapped = MappedFamily(cell.CodePoint);
                        var typeface = CellFace(cell, mapped);
                        var dwRunHasBackdrop = CoveredByBackdrop(dwPainted, x, x + Math.Max(1, cell.Width));

                        // Skip placeholder cells (width 0) that follow wide characters
                        if (cell.Width == 0)
                        {
                            x++;
                            continue;
                        }
                        else if (cell.Width == 1)
                        {
                            // Collect consecutive cells with same attributes
                            var textBuilder = new StringBuilder();
                            cellCount = 0;
                            runStartX = x;
                            while (x < line.Length && x < effectiveCols)
                            {
                                var currentCell = line[x];
                                if (currentCell.Width != 1 || currentCell.Attributes != cell.Attributes
                                    || (x > runStartX && FontBoundary(currentCell, mapped, typeface, x, caret))
                                    || (highlights != null && highlights[x] != highlights[runStartX])
                                    || CoveredByBackdrop(dwPainted, x, x + 1) != dwRunHasBackdrop
                                    || (x > runStartX && (LimitIcon(cell) || LimitIcon(currentCell))))
                                    break;
                                textBuilder.Append(currentCell.Content);
                                cellCount += currentCell.Width;
                                x += currentCell.Width;
                            }
                            text = textBuilder.ToString();
                        }
                        else
                        {
                            text = cell.Content;
                            cellCount = cell.Width;
                            runStartX = x;
                            x += cell.Width;
                        }

                        var startX = Snap(runStartX * _charWidth, scale);
                        var endX = Snap((runStartX + cellCount) * _charWidth, scale);
                        var rect = new Rect(startX, startYPos, Math.Max(0, endX - startX), rowHeight);
                        var background = cell.GetBackgroundBrush(_palette, this.Background);
                        var foreground = cell.GetForegroundBrush(_palette, this.Foreground, _boldIsBright, faintOpacity: 1.0);
                        // Apply cell-level inverse attribute
                        bool swapped = false;
                        if (cell.Attributes.IsInverse())
                            (foreground, background, swapped) = (background, foreground, !swapped);
                        // Apply terminal-wide reverse video mode (DECSCNM)
                        if (_terminal.ReverseVideo)
                            (foreground, background, swapped) = (background, foreground, !swapped);

                        // The contrast floor, in the same slot as the run path: after the swaps,
                        // before conceal. Doubled lines draw their own text, so without this a
                        // program's unreadable colour became readable everywhere EXCEPT its
                        // double-width headings -- which are the text it most wanted seen.
                        if (_minimumContrast.Active
                            && !dwRunHasBackdrop
                            && !MinimumContrast.IsExemptRun(text)
                            && foreground is ISolidColorBrush dwFgSolid
                            && background is ISolidColorBrush dwBgSolid
                            && BufferCellExtensions.IsFullyOpaque(background))
                        {
                            var contrasted = _minimumContrast.Apply(dwFgSolid.Color, dwBgSolid.Color);
                            if (contrasted != dwFgSolid.Color)
                                foreground = new SolidColorBrush(contrasted, dwFgSolid.Opacity);
                        }

                        // After the swaps, as everywhere else. A DECDWL/DECDHL row draws its own
                        // text rather than going through the run path, so conceal has to be applied
                        // here too -- otherwise a concealed password shows in full on any line a
                        // program happened to double.
                        // Faint after the swaps too: it dims the glyph, never the fill. See ApplyFaint.
                        var highlight = highlights is null ? null
                            : HighlightBrush(highlights[runStartX], ref foreground, background);
                        foreground = cell.ApplyFaint(foreground, _faintOpacity);
                        foreground = cell.ApplyConceal(foreground);
                        foreground = cell.ApplyBlinkPhase(foreground, this._cursorBlinkOn);

                        var position = new Point(startX, startYPos);

                        var hasFill = (swapped || _terminal.ReverseVideo || cell.GetBackgroundColor(_palette).HasValue)
                            && !dwRunHasBackdrop;
                        if (checkEdge && HasPowerline(text))
                            edges!.SkipVertical(screenY);
                        if (hasFill)
                        {
                            edges?.Record(screenY, 2 * runStartX, 2 * cellCount, background);
                            FillCellBackground(context, background, rect);
                        }
                        if (highlight != null)
                            context.FillRectangle(highlight, rect);

                        // The same decorations as the run path, so a doubled line underlines the same way.
                        // In the run's pre-stretch coordinates, as the run path does: see DrawCellText.
                        var (td, curlyBrush) = DecorationsFor(cell, foreground, runStartX * _fontCellWidth,
                                                              cell.GetFontStyle(), cell.GetFontWeight());
                        if (td == null && curlyBrush == null && (text.Length == 0 || IsBlankRun(text)))
                            continue;

                        var formattedText = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, EffectiveFontSize, foreground);
                        ApplyFontFeatures(formattedText);
                        var icon = LimitIcon(cell)
                            ? LayoutIcon(null, formattedText, td, cellCount, typeface, foreground) : null;
                        if (td != null && icon is null)
                            formattedText.SetTextDecorations(td);

                        if (icon is not null)
                        {
                            using (context.PushTransform(ScaleIcon(icon.Scale, position, cellCount * _charWidth)))
                                DrawCellText(context, formattedText, position, foreground, varied: IsVaried(typeface));
                            if (icon.Decorations is not null)
                                DrawCellText(context, icon.Decorations, position);
                        }
                        else
                            DrawCellText(context, formattedText, position, foreground, varied: IsVaried(typeface));

                        // Curly is the one underline drawn by hand, and this loop paints cells too:
                        // leaving it out here un-underlined every DECDWL/DECDHL line. Untransformed
                        // geometry on purpose -- the matrix pushed above doubles it along with the
                        // glyphs. The run is per-frame because double-width lines are never cached,
                        // so the geometry cache dies with it; these lines are rare enough not to matter.
                        if (curlyBrush is not null)
                        {
                            var dwRun = new CachedTextRun(null, runStartX, cellCount, null,
                                                          UnderlineStyle: XT.Common.UnderlineStyle.Curly,
                                                          UnderlineBrush: curlyBrush);
                            DrawUnderline(context, dwRun, position, Math.Max(0, endX - startX), rowHeight);
                        }
                    }

                    // The Sixel pixels, over the text and under the Kitty pictures in front of it, as
                    // on an ordinary row -- and inside the transform, so they are doubled with it.
                    // Only the columns a doubled row can show.
                    if (line.Sixel is { } dwStrip)
                    {
                        var dwStripCols = Math.Min(dwStrip.PaintedColumns, Math.Min(line.Length, effectiveCols));
                        if (dwStripCols > 0)
                            dwScratch.Add(new CachedTextRun(null, 0, dwStripCols, null, Strip: dwStrip));
                    }

                    // And the ones in FRONT of the text, after it, so the layering means the same
                    // thing here as it does on an ordinary row.
                    for (; dwNext < dwPlacements.Count; dwNext++)
                    {
                        AppendImageRun(line, dwPlacements[dwNext], dwScratch, dwPainted);
                        dwPainted.Add(dwPlacements[dwNext]);
                    }

                    DrawLineRuns(context, dwScratch, startYPos, rowHeight, scale);
                }
            }
        }

        /// <summary>
        /// Renders the selection overlay.
        /// </summary>
        private void RenderSelection(DrawingContext context, int viewportY, double scale)
        {
            if (!_terminal.Selection.HasSelection)
                return;

            int viewportLines = _terminal.Rows;

            // The selection API takes a row relative to the LIVE scroll position -- it adds YDisp
            // itself -- while the frame around this was composed against the viewportY the caller
            // snapshotted. Output arriving mid-frame moves YDisp, and the highlight was then drawn
            // over rows the text underneath it no longer occupied: a band of selection sitting one or
            // two lines away from the selected words.
            //
            // Shifting by the difference asks about the snapshot's rows in the API's own terms.
            int toLiveRows = viewportY - _terminal.Buffer.YDisp;

            for (int screenY = 0; screenY < viewportLines; screenY++)
            {
                // Find cells that are selected in this row
                int? selectionStartX = null;
                int? selectionEndX = null;

                for (int x = 0; x < _terminal.Cols; x++)
                {
                    if (_terminal.Selection.IsCellSelected(x, screenY + toLiveRows))
                    {
                        if (!selectionStartX.HasValue)
                            selectionStartX = x;
                        selectionEndX = x;
                    }
                    else if (selectionStartX.HasValue)
                    {
                        // End of a selection run - draw it
                        DrawSelectionRect(context, selectionStartX.Value, selectionEndX!.Value + 1, screenY, scale,
                                          RowCellScale(viewportY + screenY));
                        selectionStartX = null;
                        selectionEndX = null;
                    }
                }

                // Draw remaining selection at end of row
                if (selectionStartX.HasValue)
                {
                    DrawSelectionRect(context, selectionStartX.Value, selectionEndX!.Value + 1, screenY, scale,
                                      RowCellScale(viewportY + screenY));
                }
            }
        }

        /// <summary>How many columns the cell at this position occupies; 1 when there is nothing there.</summary>
        private int CellWidthAt(int absoluteRow, int col)
        {
            var line = LiveLineAt(_terminal.Buffer, absoluteRow);
            if (line == null || col < 0 || col >= line.Length)
                return 1;

            // GetWidth rather than line[col].Width: the indexer hands back a copy of the whole cell
            // to read one field, which this file has paid for before.
            return Math.Max(1, line.GetWidth(col));
        }

        /// <summary>
        /// How many normal cell widths one cell on <paramref name="absoluteRow"/> actually occupies
        /// on screen: 2 on a DECDWL or DECDHL row, 1 everywhere else.
        /// </summary>
        /// <remarks>
        /// <para>The row pass draws doubled rows inside a 2x transform, so the cells themselves come
        /// out right. Everything drawn as an OVERLAY -- the cursor, the selection, the hovered-link
        /// underline -- is drawn afterwards, outside that transform, and so has to double its own
        /// geometry. None of it did.</para>
        /// <para>The result is visible rather than subtle: on a doubled row the selection covered the
        /// left half of what was selected, the link underline stopped halfway along the link, and the
        /// cursor sat at half the column it marked -- so at column 40 it was twenty cells to the left
        /// of its own character.</para>
        /// </remarks>
        private double RowCellScale(int absoluteRow)
        {
            var line = LiveLineAt(_terminal.Buffer, absoluteRow);
            if (line == null)
                return 1.0;

            var attr = line.LineAttribute;
            return attr == LineAttribute.DoubleWidth || attr.IsDoubleHeight() ? 2.0 : 1.0;
        }

        private void DrawSelectionRect(DrawingContext context, int startX, int endX, int screenY, double scale,
                                       double cellScale)
        {
            var x1 = Snap(startX * _charWidth * cellScale, scale);
            var x2 = Snap(endX * _charWidth * cellScale, scale);
            var y1 = Snap(screenY * _charHeight, scale);
            var y2 = Snap((screenY + 1) * _charHeight, scale);

            var rect = new Rect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
            context.FillRectangle(SelectionBrush, rect);
        }

        private void RenderCursor(DrawingContext context, int viewportY, double scale)
        {
            // No process, no cursor. The checks below are all about what the BUFFER says, and a buffer says
            // the same thing whether or not anything is attached to it — so a view that has never launched,
            // or whose process has exited, paints a block cursor in its top-left corner with nothing behind
            // it. A cursor represents a shell waiting for input; when there is no shell there is nothing for
            // it to represent, and offering one to type at is a lie.
            if (!IsLive || SuppressCursor)
                return;

            // Nowhere meaningful to put it — see CaretHidden.
            if (CaretHidden)
                return;

            // Only show cursor if terminal wants it visible (controlled by escape sequences)
            if (!_renderCursorVisible)
                return;

            // Only show cursor if in "on" phase of blink cycle (or not blinking)
            if (!_cursorBlinkOn)
                return;

            var (cursorX, absoluteCursorY) = _renderCaret;

            // Check if cursor is visible in current viewport
            if (absoluteCursorY < viewportY || absoluteCursorY >= viewportY + _terminal.Rows)
                return;

            int screenY = absoluteCursorY - viewportY;
            // Use the same row for geometry, colour and ink. During synchronized
            // output the live cell may already have a different width or scale.
            var row = DrawnRowAt(screenY);

            // A doubled row draws each cell twice as wide, and this pass runs outside the transform
            // that does it -- so the caret has to double its own geometry or it lands half a screen
            // to the left of the character it marks.
            double cellScale = row.Line == null ? RowCellScale(absoluteCursorY)
                : row.Attribute == LineAttribute.Normal ? 1 : 2;

            // And a WIDE character occupies two cells. A block caret one cell wide over a two-cell
            // glyph repainted the whole glyph in the background colour and then filled only its left
            // half, so the right half of the character was simply erased.
            int cursorCells = row.Line == null ? CellWidthAt(absoluteCursorY, cursorX)
                : Math.Max(1, row.Line.GetWidth(cursorX));

            double posX = Snap(cursorX * _charWidth * cellScale, scale);
            double rowTop = Snap(screenY * _charHeight, scale);
            double posY = rowTop;
            double nextX = Snap((cursorX + cursorCells) * _charWidth * cellScale, scale);
            double nextY = Snap((screenY + 1) * _charHeight, scale);

            // An adjusted row height leaves the cursor the FONT's height, centred where the text is --
            // Ghostty's adjust-cell-height: "The cursor will remain the same size as the font". Taller
            // than a shortened row, it reaches into the rows either side, as it does there.
            if (_charHeight != _fontCellHeight && _fontCellHeight > 0)
            {
                posY = Snap(screenY * _charHeight + _glyphOffset.Y, scale);
                nextY = Snap(screenY * _charHeight + _glyphOffset.Y + _fontCellHeight, scale);
            }

            double cellWidth = Math.Max(0, nextX - posX);
            double cellHeight = Math.Max(0, nextY - posY);
            if (!_drawingMetrics.CursorHeight.IsNone)
            {
                var rowHeight = Snap((screenY + 1) * _charHeight, scale) - rowTop;
                cellHeight = AdjustLength(_drawingMetrics.CursorHeight, _fontCellHeight, rowHeight, scale);
                posY = Snap(rowTop + (rowHeight - cellHeight) / 2, scale);
            }
            if (cellWidth <= 0 || cellHeight <= 0)
                return;

            var style = CursorStyle;
            bool filledBlock = style == XT.Common.CursorStyle.Block && IsFocused && !HollowBlockCursor;
            var cursorBrush = new SolidColorBrush(CursorFillColor(row.Line, cursorX));

            switch (style)
            {
                case XT.Common.CursorStyle.Block:
                    if (filledBlock)
                    {
                        // Filled block when focused
                        context.FillRectangle(cursorBrush, new Rect(posX, posY, cellWidth, cellHeight));

                        // A shorter block must only invert the part it covers.
                        using var clip = _drawingMetrics.CursorHeight.IsNone && cellScale == 1
                            ? default : context.PushClip(new Rect(posX, posY, cellWidth, cellHeight));

                        var line = row.Line;
                        if (line != null && (uint)cursorX < line.Length)
                        {
                            var cell = line[cursorX];
                            var charContent = cell.Content ?? " ";
                            var typeface = _fontOptions is null
                                ? new Typeface(FontFamily, FontStyle, FontWeight)
                                : CellFace(cell, MappedFamily(cell.CodePoint));
                            var invertedBrush = cell.ApplyFaint(CursorTextBrush(cell), _faintOpacity);
                            invertedBrush = cell.ApplyConceal(invertedBrush);
                            var formattedText = new FormattedText(
                                charContent,
                                CultureInfo.CurrentCulture,
                                FlowDirection.LeftToRight,
                                typeface,
                                EffectiveFontSize,
                                invertedBrush);
                            // Redrawn over the cell, so it must be the glyph the cell drew: a slashed
                            // zero under the cursor stays slashed.
                            ApplyFontFeatures(formattedText);
                            // Where, and how, the row drew the same glyph. A shaped (FormattedText) run is
                            // stretched onto the adjusted grid from the cell's exact column, so the glyph
                            // is too; a glyph run keeps the font's shapes, placed in the adjusted cell.
                            var run = TextRunAt(row.Runs, cursorX);
                            var position = new Point(cursorX * _charWidth, rowTop);
                            using var doubled = cellScale == 1 ? default
                                : context.PushTransform(DoubledTransform(row.Attribute, rowTop, row.RowHeight));
                            if (cellScale != 1)
                                position = position.WithX(Snap(position.X, scale));
                            var factor = run?.Icon?.Scale ?? (cellScale != 1 && LimitIcon(cell)
                                ? IconScale(null, formattedText) : 1);
                            using var icon = factor < 1
                                ? context.PushTransform(ScaleIcon(factor, position, cursorCells * _charWidth))
                                : default;
                            if (cellScale != 1 || run?.Text is not null)
                                DrawCellText(context, formattedText, position, varied: IsVaried(typeface));
                            else if (run?.Glyphs is { } glyphs && (_fontOptions != null || run.Icon != null)
                                && run.CellCount == cursorCells && run.StartX == cursorX)
                            {
                                using var place = context.PushTransform(Matrix.CreateTranslation(
                                    position.X + _glyphOffset.X, rowTop + TextOffsetY));
                                if (_variableFonts?.DrawGlyphs(context, glyphs, invertedBrush, stroke: 0) != true)
                                    context.DrawGlyphRun(invertedBrush, glyphs);
                            }
                            else
                            {
                                var origin = new Point(posX + _glyphOffset.X, rowTop + TextOffsetY);
                                if (!IsVaried(typeface) ||
                                    _variableFonts?.DrawText(context, formattedText, origin, stroke: 0) != true)
                                    context.DrawText(formattedText, origin);
                            }
                        }
                    }
                    else if (HollowBlockCursor || !_drawingMetrics.CursorThickness.IsNone || !_drawingMetrics.CursorHeight.IsNone)
                    {
                        DrawHollowCursor(context, cursorBrush, new Rect(posX, posY, cellWidth, cellHeight), scale);
                    }
                    else
                    {
                        // Outline block when not focused
                        var pen = new Pen(cursorBrush, 1);
                        context.DrawRectangle(pen, new Rect(posX, posY, cellWidth, cellHeight));
                    }
                    break;

                case XT.Common.CursorStyle.Underline:
                    {
                        var underlineHeight = CursorStroke(2, cellHeight, scale);
                        context.FillRectangle(cursorBrush, new Rect(posX, posY + cellHeight - underlineHeight, cellWidth, underlineHeight));
                    }
                    break;

                case XT.Common.CursorStyle.Bar:
                    {
                        var barWidth = CursorStroke(2, cellWidth, scale);
                        context.FillRectangle(cursorBrush, new Rect(posX, posY, barWidth, cellHeight));
                    }
                    break;
            }
        }

        /// <summary>
        /// The run whose text geometry the focused cursor must reproduce.
        /// </summary>
        private static CachedTextRun? TextRunAt(List<CachedTextRun>? runs, int col)
        {
            if (runs is null)
                return null;
            foreach (var run in runs)
                if (col >= run.StartX && col < run.StartX + run.CellCount && (run.Text is not null || run.Glyphs is not null))
                    return run;
            return null;
        }

        private static double Snap(double value, double scale)
        {
            return Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;
        }

        /// <summary>
        /// Renders the IME preedit (composition) text overlay at the cursor position.
        /// This displays the uncommitted text that the IME is composing, with an underline
        /// to indicate it is not yet committed.
        /// </summary>
        private void RenderPreeditText(DrawingContext context, int viewportY, double scale)
        {
            var preeditText = _inputMethodClient?.PreeditText;
            if (string.IsNullOrEmpty(preeditText))
                return;

            int cursorX = _terminal.Buffer.X;
            int cursorY = _terminal.Buffer.Y;
            int absoluteCursorY = _terminal.Buffer.YBase + cursorY;

            // Only render if cursor is visible in current viewport
            if (absoluteCursorY < viewportY || absoluteCursorY >= viewportY + _terminal.Rows)
                return;

            int screenY = absoluteCursorY - viewportY;
            var cellScale = RowCellScale(absoluteCursorY);
            double posX = Snap(cursorX * _charWidth * cellScale, scale);
            double posY = Snap(screenY * _charHeight, scale);
            double cellHeight = Snap((screenY + 1) * _charHeight, scale) - posY;

            var typeface = new Typeface(FontFamily, FontStyle, FontWeight);
            var foreground = GetValue(ForegroundProperty) ?? Brushes.White;

            // The same rule the cell renderer follows, which is not "always the palette": a default
            // background resolves to the emulator's colour only when the host's own brush is fully
            // opaque, and otherwise stays the host's. A translucent or gradient host is asking to be
            // seen through, and no RGB palette entry can express that.
            //
            // Claiming to follow that rule and then using the palette unconditionally was worse than
            // either choice on its own: it made the composition box the one opaque rectangle on an
            // otherwise see-through terminal. Through the same IsFullyOpaque the cell path uses, so
            // there is one rule rather than a copy of it here.
            var styled = GetValue(BackgroundProperty) ?? Brushes.Black;
            var background = BufferCellExtensions.IsFullyOpaque(styled)
                ? new SolidColorBrush(BufferCellExtensions.FromRgb(_palette.Background))
                : styled;

            var formattedText = new FormattedText(
                preeditText,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                EffectiveFontSize,
                foreground);
            ApplyFontFeatures(formattedText);

            // Bounded by the right edge, and CLIPPED to it. A composition is as long as the user
            // makes it -- an IME buffers a whole phrase before committing -- and this drew it at its
            // full measured width from the cursor, so a long one ran off the end of the control and
            // painted over whatever the host had beside the terminal.
            //
            // The SCALED width is what gets bounded: on a doubled row the composition is drawn twice
            // as wide, so bounding its unscaled measurement would let the drawn glyphs run past an
            // edge the box stopped at.
            double textWidth = FitWidth(posX, formattedText.Width * cellScale, _terminal.Cols * _charWidth);
            if (textWidth <= 0)
                return;

            // The composition is not on the grid, so it keeps the font's advances; only its line is
            // placed as the row's text is, centred in an adjusted row. A row shortened below the
            // font leaves that line taller than the row, so the box covers both -- clipped to the
            // row alone, a strongly shortened row showed a sliver of the text.
            var textY = posY + TextOffsetY;
            double boxTop = Math.Min(posY, Snap(textY, scale));
            double boxBottom = Math.Max(posY + cellHeight, Snap(textY + _fontCellHeight, scale));
            double boxHeight = boxBottom - boxTop;

            using (context.PushClip(new Rect(posX, boxTop, textWidth, boxHeight)))
            {
                // Draw background behind preedit text to cover existing content
                context.FillRectangle(background, new Rect(posX, boxTop, textWidth, boxHeight));

                // Draw the preedit text
                if (cellScale == 1.0)
                {
                    context.DrawText(formattedText, new Point(posX, textY));
                }
                else
                {
                    // The row's text is drawn under the same horizontal scale. This overlay is
                    // outside that row transform, so apply it around the preedit origin as well;
                    // scaling only the background geometry would leave the composing glyphs at half
                    // width. Inside the clip, so a doubled composition is still bounded by the edge.
                    var toOrigin = Matrix.CreateTranslation(-posX, -posY);
                    var widen = Matrix.CreateScale(cellScale, 1.0);
                    var back = Matrix.CreateTranslation(posX, posY);
                    using (context.PushTransform(toOrigin * widen * back))
                        context.DrawText(formattedText, new Point(posX, textY));
                }

                // Draw underline to indicate uncommitted composition text
                double underlineY = boxBottom - Math.Max(1.0, scale);
                var pen = new Pen(foreground, Math.Max(1.0, scale));
                context.DrawLine(pen, new Point(posX, underlineY), new Point(posX + textWidth, underlineY));
            }
        }

    }
}
