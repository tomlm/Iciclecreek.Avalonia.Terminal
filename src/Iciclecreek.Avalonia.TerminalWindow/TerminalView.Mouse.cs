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
        protected override async void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            await HandleButtonPressAsync(e).ConfigureAwait(false);
        }

        private async Task HandleButtonPressAsync(PointerEventArgs e)
        {
            try
            {
                var point = e.GetPosition(this);
                var col = PointerColumn(point.X);
                var row = PointerRow(point.Y);

                RefreshReportedPresses(e, point);
                _lastReportedMotion = null;

                // Any press hands selection back to the mouse — a later Shift+arrow re-anchors at the
                // cursor rather than extending whatever the pointer just drew. FIRST, so it still runs
                // when the Ctrl+Click path below returns early.
                _kbSelAnchor = null;
                _kbSelWholeInput = false;

                // Ctrl+Click (LinkClickModifiers) on a URL. Resolved from the press position rather than
                // the hover state, which goes stale whenever the viewport moves without the pointer
                // (wheel scroll, new output), and armed here but raised on release the way other
                // terminals do it.
                var props = e.GetCurrentPoint(this).Properties;
                var button = props.PointerUpdateKind == PointerUpdateKind.Other
                    ? ConvertPointerButton(props) : PressedButton(props.PointerUpdateKind);
                var left = button == XT.Input.MouseButton.Left;
                if (left)
                    _pendingUrlClicks.Remove(e.Pointer.Id);
                if (left && LinkModifiersHeld(e.KeyModifiers))
                {
                    var pressed = FindUrlAtColumn(_terminal.Buffer.ViewportY + row, col);
                    if (pressed != null)
                    {
                        _lastClick = null;
                        _pendingUrlClicks[e.Pointer.Id] = pressed;
                        e.Handled = true;
                        return;
                    }
                }

                if (!ShouldReportMouse(e.KeyModifiers))
                {
                    // Neither a second pointer nor a chorded button may take over
                    // a pending or active drag or turn it into a clipboard gesture.
                    if (_selectingPointerId is { } owner && (owner != e.Pointer.Id || button != _selectingButton))
                    {
                        e.Handled = true;
                        return;
                    }
                    if (!left)
                        _lastClick = null;

                    // Right-click: copy if selection exists, otherwise paste
                    if (button == XT.Input.MouseButton.Right)
                    {
                        // Claimed BEFORE the await, not after it.
                        //
                        // This handler is async void. The first await returns to the caller, and the
                        // routed event finishes bubbling right then -- with Handled still false,
                        // because the line that sets it has not run yet. It runs afterwards, on an
                        // event nothing is listening to any more. So the press was consumed here AND
                        // delivered to everything upstream: a host with its own context menu on
                        // right-click got both.
                        //
                        // Unconditional because both branches below claim it: copy when there is a
                        // selection, paste when there is not. There is no path here that declines.
                        e.Handled = true;

                        if (_terminal.Selection.HasSelection)
                        {
                            // Only once it is on the clipboard: a failed copy keeps the selection to retry.
                            if (await TryClipboardGestureAsync(ClipboardOperation.Copy, CopyAsync))
                                _terminal.Selection.ClearSelection();
                            RequestPaint();
                        }
                        else
                        {
                            await TryClipboardGestureAsync(ClipboardOperation.Paste, () => PasteAsync(PasteSource.RightClick));
                        }
                        return;
                    }

                    // Left-click clears existing selection before starting new one
                    if (left && _terminal.Selection.HasSelection)
                    {
                        _terminal.Selection.ClearSelection();
                        RequestPaint();
                    }

                    // Determine selection mode based on click count
                    var clickCount = left ? SelectionClickCount(e, point) : (e as PointerPressedEventArgs)?.ClickCount ?? 1;
                    var mode = clickCount switch
                    {
                        2 => XT.Selection.SelectionMode.Word,
                        3 => XT.Selection.SelectionMode.Line,
                        _ => XT.Selection.SelectionMode.Normal
                    };

                    _selectingPointerId = e.Pointer.Id;
                    _selectingButton = button;
                    if (mode == XT.Selection.SelectionMode.Normal && !ShowCaretOnClick)
                    {
                        // Defer single-click selection until the pointer actually moves;
                        // this avoids showing a single-cell caret on every click.
                        // The ABSOLUTE buffer row, not the viewport row. Output arriving between the
                        // press and the first movement scrolls the viewport, and a viewport row then
                        // names different content than it did when the user clicked -- so the
                        // selection began somewhere they had not pressed. Absolute rows do not move.
                        _pendingSelectionStart = (col, _terminal.Buffer.ViewportY + row);
                    }
                    else
                    {
                        // Word / line select, or ShowCaretOnClick=true — start immediately.
                        int viewportRow = row;
                        _terminal.Selection.StartSelection(col, viewportRow, mode);
                        _pendingSelectionStart = null;
                        RequestPaint();
                    }
                    e.Handled = true;
                    return;
                }

                await ReportButtonDownAsync(e, button, point, col, row).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error handling mouse press: {ex.Message}");
            }
        }

        private bool _resetMouseOnHover;

        private Task ReportButtonDownAsync(PointerEventArgs e, XT.Input.MouseButton button, Point point, int col, int row)
        {
            _lastClick = null;
            _lastReportedMotion = null;
            var key = (e.Pointer.Id, button);
            if (button == XT.Input.MouseButton.None || _reportedPresses.ContainsKey(key))
                return Task.CompletedTask;

            var session = SessionId;
            var sequence = _terminal.GenerateMouseEvent(button, col, row, PointerPixelX(point.X), PointerPixelY(point.Y),
                XT.Input.MouseEventType.Down, ConvertAvaloniaModifiers(e.KeyModifiers));
            if (string.IsNullOrEmpty(sequence))
                return Task.CompletedTask;

            _resetMouseOnHover = false;
            _reportedPresses[key] = new(session, button, point, e.KeyModifiers);
            return SendToPtyAsync(sequence, session: session);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            HandleButtonRelease(e, ReleasedButton(e, e.GetCurrentPoint(this).Properties.PointerUpdateKind));
        }

        private void HandleButtonRelease(PointerEventArgs e, XT.Input.MouseButton button)
        {
            try
            {
                RefreshReportedPresses(e, e.GetPosition(this));
                if (ReleaseReportedButton(e, button))
                    return;

                // Complete a Ctrl+Click armed on press. Handling the release too keeps a mouse-reporting
                // application from seeing an "up" with no matching "down".
                if (button == XT.Input.MouseButton.Left && _pendingUrlClicks.Remove(e.Pointer.Id, out var pendingUrl))
                {
                    var releasePoint = e.GetPosition(this);
                    var releaseCol = PointerColumn(releasePoint.X);
                    var releaseRow = PointerRow(releasePoint.Y);
                    var released = FindUrlAtColumn(_terminal.Buffer.ViewportY + releaseRow, releaseCol);

                    // Only fire if the pointer is still on the same link it was pressed on: the same url
                    // AND the same kind. A declared link over its own url text turns into the text match
                    // when DetectDeclaredLinks goes off between press and release, and reporting that
                    // click as declared would contradict the setting.
                    if (released != null && released.Url == pendingUrl.Url &&
                        released.FromSequence == pendingUrl.FromSequence)
                        UrlClicked?.Invoke(this,
                            new UrlClickedEventArgs(pendingUrl.Url, pendingUrl.FromSequence));

                    e.Handled = true;
                    return;
                }

                if (EndPointerSelection(e.Pointer.Id, button))
                    e.Handled = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error handling mouse release: {ex.Message}");
            }
        }

        protected override async void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);

            try
            {
                var point = e.GetPosition(this);
                var col = PointerColumn(point.X);
                var row = PointerRow(point.Y);
                _lastPointerCell = (row, col);

                if (_lastClick is { } last && !last.Area.Contains(point))
                    _lastClick = null;

                // Between the first down and the final up Avalonia can deliver
                // button changes on PointerMoved, even at a stationary position.
                var props = e.GetCurrentPoint(this).Properties;
                var pressed = PressedButton(props.PointerUpdateKind);
                if (pressed != XT.Input.MouseButton.None)
                {
                    await HandleButtonPressAsync(e).ConfigureAwait(false);
                    return;
                }
                var released = ReleasedButton(e, props.PointerUpdateKind);
                if (released != XT.Input.MouseButton.None)
                {
                    HandleButtonRelease(e, released);
                    return;
                }

                RefreshReportedPresses(e, point);

                // If we're selecting, update the selection
                if (_selectingPointerId == e.Pointer.Id)
                {
                    // Dragging out a selection isn't hovering — drop the hand cursor and underline
                    // rather than leaving them stuck for the length of the drag.
                    ClearHoveredUrl();

                    int viewportRow = row;
                    Rect? dragClip = null;
                    if (CellColors.PaddingFill is { } fill)
                    {
                        var inner = PaddingEdges.VisibleGrid(this, fill, _terminal.Rows, RenderScale,
                            out int left, out int right, out int top, out int bottom);
                        if (inner.Width <= Math.Max(0, GutterWidth - inner.Left) || inner.Height <= 0)
                            return;
                        dragClip = inner;
                        col = Math.Clamp(col, left, right);
                        viewportRow = Math.Clamp(row, top, bottom);
                    }
                    if (_pendingSelectionStart.HasValue)
                    {
                        // First movement after a single click — now actually start the selection.
                        // Back into viewport space against the CURRENT scroll position, since that is
                        // what the selection API takes. A row stored absolute and converted here
                        // names the same content it named at the press, however far the view has
                        // scrolled since.
                        var anchorRow = _pendingSelectionStart.Value.Row - _terminal.Buffer.ViewportY;
                        _terminal.Selection.StartSelection(_pendingSelectionStart.Value.Col, anchorRow,
                                                           XT.Selection.SelectionMode.Normal);
                        _pendingSelectionStart = null;
                    }
                    _terminal.Selection.UpdateSelection(col, viewportRow);

                    // Dragging past an edge scrolls the view, so the selection can reach content that
                    // is not on screen -- which is what dragging past an edge means in every other
                    // text surface. Without it the drag pinned itself to the edge row and the user
                    // had to let go, scroll, and start again.
                    ScrollForDragAt(point.Y, dragClip);

                    RequestPaint();
                    e.Handled = true;
                    return;
                }

                // URL hover detection
                int bufferLine = _terminal.Buffer.ViewportY + row;
                UpdateHoveredUrl(bufferLine, col, e.KeyModifiers);

                var button = ConvertPointerButton(props);
                var dragging = button != XT.Input.MouseButton.None;
                if (dragging)
                {
                    // A host press (including a link or clipboard gesture) never starts an application drag.
                    if (!_reportedPresses.TryGetValue((e.Pointer.Id, button), out var press) || press.Session != SessionId)
                        return;
                }
                else if (!ShouldReportMouse(e.KeyModifiers, hover: true))
                {
                    _lastReportedMotion = null;
                    return;
                }

                var modifiers = ConvertAvaloniaModifiers(e.KeyModifiers);
                var eventType = dragging ? XT.Input.MouseEventType.Drag : XT.Input.MouseEventType.Move;

                // Once per position the report can express, not once per pointer event.
                //
                // Cell reports are identical for every event inside one cell -- and a modern pointer
                // fires them at several hundred hertz. A program tracking the mouse was reading
                // hundreds of copies of "still at 40,12" a second, which is bandwidth through the
                // pty, parse work at the far end, and for anything that redraws on motion, a repaint
                // per event. Under SGR-Pixels (1016) the report carries pixels instead, and keying on
                // the cell there would swallow every movement within it -- the very thing the
                // application switched to pixels to see.
                //
                // Remembered per button state as well as position: a drag and a hover at the same
                // cell are different reports, and collapsing them would swallow the button change.
                var pixelX = PointerPixelX(point.X);
                var pixelY = PointerPixelY(point.Y);
                var encoding = _terminal.MouseEncoding;
                var pixels = encoding == XT.Input.MouseEncoding.SGRPixels;
                var here = (pixels ? pixelX : col, pixels ? pixelY : row, encoding,
                            eventType, _terminal.MouseTrackingMode, button, modifiers);
                if (_lastReportedMotion == here)
                    return;

                // XTerm remembers the last down even after we retire our presses. Feed
                // the encoder a local up, discarding its bytes. Wait for motion tracking
                // because X10 and disabled tracking ignore up events altogether.
                if (_resetMouseOnHover && !dragging && _terminal.MouseTrackingMode == XT.Input.MouseTrackingMode.AnyEvent)
                {
                    _terminal.GenerateMouseEvent(XT.Input.MouseButton.None, col, row, XT.Input.MouseEventType.Up);
                    _resetMouseOnHover = false;
                }

                var sequence = _terminal.GenerateMouseEvent(button, col, row, pixelX, pixelY, eventType, modifiers);
                if (!string.IsNullOrEmpty(sequence))
                {
                    // Remember only a report that actually went out. A move while tracking is off
                    // generates nothing; caching it would suppress the first real report if an
                    // application enables tracking before the pointer crosses into another cell.
                    _lastReportedMotion = here;
                    await SendToPtyAsync(sequence).ConfigureAwait(false);
                }
                else
                {
                    _lastReportedMotion = null;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error handling mouse move: {ex.Message}");
            }
        }

        /// <summary>
        /// Scrolls the viewport when a drag has gone past the top or bottom edge.
        /// </summary>
        /// <remarks>
        /// One row per move event, which is what makes it feel like a scroll rather than a jump: the
        /// pointer keeps producing events while it is held outside the control, so the view keeps
        /// creeping, and it stops the moment the pointer comes back inside.
        /// </remarks>
        private void ScrollForDragAt(double y, Rect? clip)
        {
            if (_charHeight <= 0)
                return;

            int delta = y < (clip?.Top ?? 0) ? -1
                      : y > (clip?.Bottom ?? _terminal.Rows * _charHeight) ? 1
                      : 0;

            if (delta == 0)
                return;

            var target = Math.Clamp(ViewportY + delta, 0, MaxScrollback);
            if (target != ViewportY)
                ViewportY = target;
        }

        protected override async void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            var vertical = double.IsFinite(e.Delta.Y) ? e.Delta.Y : 0;
            var horizontal = double.IsFinite(e.Delta.X) ? e.Delta.X : 0;
            if (vertical == 0 && horizontal == 0)
                return;

            var session = SessionId;
            var permit = _writePermit;
            var multiplier = WheelMultiplier(e);
            if (vertical != 0)
                e.Handled = true;
            if (_disposed || session != SessionId || permit != _writePermit)
                return;

            // Horizontal movement is used only where something consumes it: a report to an
            // application tracking the mouse, or alternate-scroll arrows. There is no horizontal
            // viewport to scroll locally, so anything else is left unhandled, as it always was,
            // for a scroller the host may have wrapped around the terminal. Decided before the
            // zero-multiplier exit, so a zero consumes a horizontal wheel this view would have
            // used, exactly as it consumes the vertical one.
            var useHorizontal = horizontal != 0 && (ReportsWheel(e.KeyModifiers) || AlternateScrolls);
            if (useHorizontal)
                e.Handled = true;
            if (multiplier == 0)
                return;

            var point = e.GetPosition(this);
            var text = WheelAxis(vertical * multiplier, vertical: true, e.KeyModifiers, point)
                     + (useHorizontal ? WheelAxis(horizontal * multiplier, vertical: false, e.KeyModifiers, point) : "");
            if (text.Length > 0)
                await SendToPtyAsync(text, session: session).ConfigureAwait(false);
        }

        /// <summary>Whether the wheel goes to the application as reports. X10 accepts only presses.</summary>
        private bool ReportsWheel(KeyModifiers keys)
            => ShouldReportMouse(keys) && _terminal.MouseTrackingMode != XT.Input.MouseTrackingMode.X10;

        /// <summary>
        /// Alternate scroll (DECSET 1007). The alternate screen has no scrollback, so scrolling locally
        /// does nothing there; a pager or full-screen program that never asked for the mouse scrolls by
        /// cursor keys instead. Not under any mouse tracking, press-only X10 and host-disabled reporting
        /// included: an application tracking the mouse reads arrows as cursor movement, not scrolling.
        /// </summary>
        private bool AlternateScrolls
            => !IsReadOnly
               && _terminal.IsAlternateBufferActive
               && _terminal.AlternateScroll
               && _terminal.MouseTrackingMode == XT.Input.MouseTrackingMode.None
               && IsLive;

        /// <summary>
        /// One axis of a wheel event: the bytes it sends, or empty. The vertical axis scrolls the local
        /// viewport when neither the application nor alternate scroll takes it.
        /// </summary>
        /// <remarks>
        /// Each axis keeps its own fractions, so a diagonal trackpad stroke does not pay one axis's
        /// remainder into the other. A positive horizontal delta is a scroll to the LEFT, as Avalonia's
        /// own ScrollViewer reads it (its offset moves by -Delta.X): wheel button 66 and the left arrow.
        /// </remarks>
        private string WheelAxis(double delta, bool vertical, KeyModifiers keys, Point point)
        {
            if (delta == 0)
                return string.Empty;

            if (ReportsWheel(keys))
            {
                // The app owns the wheel — report NOTCHES to it, and notches are what Delta.Y already
                // counts: one per detent. Accumulate so a trackpad's fractional stream turns into whole
                // notches instead of one report per micro-event (which flies a pager past the end) or none
                // at all.
                //
                // Deliberately NOT scaled by the local line count. That multiplier is the local scrollback's "three
                // lines per detent" convention and has no meaning here: an app receives discrete wheel
                // reports and applies its own step. Scaling it sent three reports per detent, tripling the
                // scroll speed of every mouse-tracking application — vim, less, htop — against a baseline
                // of exactly one.
                ref var residual = ref vertical ? ref _wheelResidualApp : ref _wheelResidualAppX;
                var notches = TakeWheelSteps(ref residual, delta);
                if (notches == 0)
                    return string.Empty;

                var col = PointerColumn(point.X);
                var row = PointerRow(point.Y);
                var modifiers = ConvertAvaloniaModifiers(keys);

                var pixelX = PointerPixelX(point.X);
                var pixelY = PointerPixelY(point.Y);

                var (button, eventType) = (vertical, notches > 0) switch
                {
                    (true, true) => (XT.Input.MouseButton.WheelUp, XT.Input.MouseEventType.WheelUp),
                    (true, false) => (XT.Input.MouseButton.WheelDown, XT.Input.MouseEventType.WheelDown),
                    (false, true) => (XT.Input.MouseButton.WheelLeft, XT.Input.MouseEventType.WheelLeft),
                    (false, false) => (XT.Input.MouseButton.WheelRight, XT.Input.MouseEventType.WheelRight),
                };

                var sequence = _terminal.GenerateMouseEvent(button, col, row, pixelX, pixelY, eventType, modifiers);
                if (!string.IsNullOrEmpty(sequence))
                    return string.Concat(Enumerable.Repeat(sequence, Math.Min(Math.Abs(notches), 12)));
            }

            if (AlternateScrolls)
            {
                // The arrows are keystrokes, so a keyboard the application locked (KAM) drops them.
                // The emulator refuses its own generators while locked, but the Win32 records are
                // built here, so without this they alone got through. Checked before accumulating,
                // so notches spun while locked are not replayed after the unlock.
                if (IsKeyboardLocked)
                    return string.Empty;

                // Alternate-scroll fractions belong to the screen they were spun on, like a selection:
                // a remainder left by one full-screen program must not become an arrow key in the
                // next. Compared against the switch count taken as each switch is parsed, so this
                // holds even before the UI thread has caught up with the switch.
                var screen = Volatile.Read(ref _screenSwitches);
                if (screen != _wheelKeysScreen)
                {
                    _wheelResidualKeys = _wheelResidualX = 0;
                    _wheelKeysScreen = screen;
                }

                var keysPerNotch = AlternateScrollKeysPerNotch;
                // Its own totals, not the local scrollback's: those count lines (three a notch) and
                // these count keys (one a notch on Windows), so a remainder carried from one into the
                // other would come out as a keystroke nobody scrolled for.
                ref var residual = ref vertical ? ref _wheelResidualKeys : ref _wheelResidualX;
                var lines = TakeWheelSteps(ref residual, delta * keysPerNotch);
                if (lines == 0)
                    return string.Empty;

                // Through the synthetic-key encoder, so the arrows arrive as INPUT_RECORDs under
                // Win32 input mode and as CSI-u under a negotiated Kitty protocol, like a real key.
                var arrow = (vertical, lines > 0) switch
                {
                    (true, true) => EncodeSyntheticKey(Key.Up, XT.Input.Key.UpArrow, "ArrowUp"),
                    (true, false) => EncodeSyntheticKey(Key.Down, XT.Input.Key.DownArrow, "ArrowDown"),
                    (false, true) => EncodeSyntheticKey(Key.Left, XT.Input.Key.LeftArrow, "ArrowLeft"),
                    (false, false) => EncodeSyntheticKey(Key.Right, XT.Input.Key.RightArrow, "ArrowRight"),
                };

                // Capped at twelve notches' worth, the application path's limit per event.
                return arrow.Length == 0
                    ? string.Empty
                    : string.Concat(Enumerable.Repeat(arrow, Math.Min(Math.Abs(lines), 12 * keysPerNotch)));
            }

            // A positive wheel delta moves the viewport toward older lines. There is no horizontal
            // viewport, so a horizontal delta does nothing here.
            if (vertical)
                ScrollLines(-TakeWheelSteps(ref _wheelResidual, delta * 3));
            return string.Empty;
        }

        /// <summary>
        /// Cursor keys one wheel notch sends under alternate scroll: one on Windows, as Windows Terminal
        /// sends, and three elsewhere, as Ghostty sends (which is also the local lines per notch).
        /// </summary>
        /// <remarks>
        /// Separate from <see cref="TerminalPointerOptions.MouseScrollMultiplier"/> on purpose: that
        /// scales every wheel path, and lowering it on Windows would also slow local scrolling and
        /// hand mouse-tracking applications one report per three notches. Internal and settable so
        /// tests can pin either platform's value.
        /// </remarks>
        internal int AlternateScrollKeysPerNotch { get; set; } = OperatingSystem.IsWindows() ? 1 : 3;

        /// <summary>
        /// Add <paramref name="step"/> to a running remainder and hand back the whole steps that have
        /// piled up, keeping the fraction for next time. A direction change drops the stale remainder so
        /// a reversal answers on the first event rather than paying off the old direction's debt first.
        /// </summary>
        private static int TakeWheelSteps(ref double residual, double step)
        {
            if (residual != 0 && Math.Sign(step) != Math.Sign(residual))
                residual = 0;

            // Adding a fraction to a clamped step can round to ±2^31. Clamp the sum
            // symmetrically so both negation and Math.Abs are safe for the caller.
            residual = Math.Clamp(residual + step, -int.MaxValue, int.MaxValue);

            var whole = Math.Truncate(residual);
            residual -= whole;
            return (int)whole;
        }

        private static XT.Input.MouseButton ConvertPointerButton(PointerPointProperties props)
        {
            if (props.IsLeftButtonPressed)
                return XT.Input.MouseButton.Left;
            if (props.IsMiddleButtonPressed)
                return XT.Input.MouseButton.Middle;
            if (props.IsRightButtonPressed)
                return XT.Input.MouseButton.Right;

            return XT.Input.MouseButton.None;
        }

        /// <summary>Whether every key in <see cref="LinkClickModifiers"/> is down in <paramref name="modifiers"/>.</summary>
        private bool LinkModifiersHeld(KeyModifiers modifiers)
        {
            var required = LinkClickModifiers;
            return (modifiers & required) == required;
        }

        private void UpdateHoveredUrl(int bufferLine, int col, KeyModifiers modifiers)
        {
            // Not armed: nothing is highlighted, whatever is under the pointer. Clearing also drops the
            // probe below, so pressing the modifier on the same cell scans it afresh.
            if (LinkHighlightRequiresModifier && !LinkModifiersHeld(modifiers))
            {
                ClearHoveredUrl();
                return;
            }

            // Pointer moves arrive far more often than they cross a cell boundary; scanning the line
            // again for the same cell would be pure waste.
            if (_lastHoverProbe is { } probe && probe.Line == bufferLine && probe.Col == col)
                return;
            _lastHoverProbe = (bufferLine, col);

            var found = FindUrlAtColumn(bufferLine, col);
            if (found == null)
            {
                ClearHoveredUrl();
                return;
            }

            if (found.SameAs(_hoveredLink))
                return;

            // One link straight to another is one change, not a leave and an enter.
            var previous = _hoveredLink;
            _hoveredLink = found;

            if (!_cursorOverridden)
            {
                _savedCursor = Cursor;
                _cursorOverridden = true;
            }
            SetCurrentValue(CursorProperty, HandCursor);
            RequestPaint();
            RaiseHoveredLinkChanged(previous, found);
        }

        private void ClearHoveredUrl()
        {
            _lastHoverProbe = null;

            // The cursor override is undone even when no link is current: Cursor defaults to null, so a
            // saved-value-only restore would leave the hand cursor stuck for the life of the control.
            if (_cursorOverridden)
            {
                SetCurrentValue(CursorProperty, _savedCursor);
                _savedCursor = null;
                _cursorOverridden = false;
            }

            if (_hoveredLink == null)
                return;

            var previous = _hoveredLink;
            _hoveredLink = null;
            // The underline is an overlay drawn after the text runs, so the cached runs stay valid.
            RequestPaint();
            RaiseHoveredLinkChanged(previous, null);
        }

        private void RaiseHoveredLinkChanged(HoveredUrl? previous, HoveredUrl? current)
        {
            var handler = HoveredLinkChanged;
            if (handler == null)
                return;

            try
            {
                handler(this, new HoveredLinkChangedEventArgs(previous?.Public, current?.Public));
            }
            catch (Exception ex)
            {
                // Raised from pointer and key handling, where an escaping exception would skip the mouse
                // report or key the program was owed, and from the link property setters, where it
                // would surface in the host as a failed assignment.
                Debug.WriteLine($"[TerminalView] HoveredLinkChanged handler threw: {ex}");
            }
        }

        /// <summary>
        /// A modifier key went down or up. With <see cref="LinkHighlightRequiresModifier"/> set that can
        /// arm or disarm the link under a pointer that has not moved, so the hover is looked at again.
        /// </summary>
        private void RefreshHoverForModifierKey(KeyEventArgs e, bool pressed)
        {
            if (!LinkHighlightRequiresModifier || _lastPointerCell is not { } cell || _selectingPointerId.HasValue)
                return;

            var key = e.Key switch
            {
                Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
                Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
                Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
                Key.LWin or Key.RWin => KeyModifiers.Meta,
                _ => KeyModifiers.None,
            };
            if (key == KeyModifiers.None)
                return;

            // From the key itself rather than e.KeyModifiers alone, because platforms disagree on
            // whether a modifier's own press and release already include it.
            var modifiers = pressed ? e.KeyModifiers | key : e.KeyModifiers & ~key;
            UpdateHoveredUrl(_terminal.Buffer.ViewportY + cell.Row, cell.Col, modifiers);
        }

        /// <summary>
        /// Kitty OSC 22: the program chose a pointer shape. The link-hover hand keeps the last
        /// word while a link is under the pointer — its save/restore already treats the current
        /// cursor as "whatever the rest of the world wanted", so the program's shape goes into
        /// the saved slot during a hover and takes effect the moment the hover ends.
        /// </summary>
        private void OnTerminalPointerShapeChanged(object? sender, XT.Events.TerminalEvents.PointerShapeEventArgs e)
        {
            // LAST ONE WINS, so a program cycling shapes queues one job rather than one per change.
            // Unlike a notification, an intermediate pointer shape is not an event anybody missed:
            // it is a state, and only the final value was ever going to be visible.
            _pendingPointerShape = e.Shape;

            // And one JOB for however many arrive, not one each. Coalescing the value alone still
            // queued a callback per sequence, each of which then applied the same final shape -- so
            // a program cycling a spinner through OSC 22 grew the queue exactly as before, just to
            // do redundant work when it drained.
            lock (_pendingHostCallbacks)
            {
                if (_pointerShapeQueued)
                    return;

                _pointerShapeQueued = true;
            }

            PostToHost(() =>
            {
                lock (_pendingHostCallbacks)
                {
                    _pointerShapeQueued = false;
                }

                var shape = _pendingPointerShape;
                var cursor = MapPointerShape(shape);

                // A reset restores what the CONTROL had, not null. MapPointerShape(null) is null, and so
                // is any name Avalonia has no cursor for, so restoring the mapped value would have made
                // "the program stopped asking for a shape" mean "the embedder never set a cursor" — a
                // <c>TerminalView Cursor="IBeam"</c> lost its cursor to the first program that used OSC 22.
                if (cursor is null)
                {
                    if (!_shapeOverridden)
                        return;
                    cursor = _preShapeCursor;
                    _preShapeCursor = null;
                    _shapeOverridden = false;
                }
                else if (!_shapeOverridden)
                {
                    // During a hover the control's own cursor is the one the hover saved, not Cursor,
                    // which is currently the hand.
                    _preShapeCursor = _cursorOverridden ? _savedCursor : Cursor;
                    _shapeOverridden = true;
                }

                if (_cursorOverridden)
                {
                    _savedCursor = cursor;
                    return;
                }
                SetCurrentValue(CursorProperty, cursor);
            });
        }

        /// <summary>
        /// Kitty's CSS pointer names onto Avalonia's cursors. Null (protocol reset) and any name
        /// without an Avalonia counterpart both fall back to null — the control's default
        /// pointer — because a wrong cursor misleads where a default merely underwhelms.
        /// </summary>
        private static Cursor? MapPointerShape(string? shape) => shape switch
        {
            "default" => Cursor.Default,
            "text" or "vertical-text" => new Cursor(StandardCursorType.Ibeam),
            "pointer" => new Cursor(StandardCursorType.Hand),
            "help" => new Cursor(StandardCursorType.Help),
            "wait" or "progress" => new Cursor(StandardCursorType.Wait),
            "crosshair" or "cell" => new Cursor(StandardCursorType.Cross),
            "not-allowed" or "no-drop" => new Cursor(StandardCursorType.No),
            "grab" or "grabbing" or "move" or "all-scroll" => new Cursor(StandardCursorType.SizeAll),
            "n-resize" or "s-resize" or "ns-resize" or "row-resize" => new Cursor(StandardCursorType.SizeNorthSouth),
            "e-resize" or "w-resize" or "ew-resize" or "col-resize" => new Cursor(StandardCursorType.SizeWestEast),
            "ne-resize" or "sw-resize" or "nesw-resize" => new Cursor(StandardCursorType.TopRightCorner),
            "nw-resize" or "se-resize" or "nwse-resize" => new Cursor(StandardCursorType.TopLeftCorner),
            "e" or "ne" or "n" or "nw" or "w" or "sw" or "s" or "se" => new Cursor(StandardCursorType.Arrow),
            _ => null,
        };

        /// <summary>
        /// The column a pointer position falls in, with the gutter taken off first.
        /// </summary>
        /// <remarks>
        /// The other end of the translation the render pushes. Without this a click lands one or two
        /// columns to the right of where it looks, and only when a gutter is switched on -- the kind
        /// of thing that gets reported as "selection is off by a bit" long after the change that did
        /// it.
        /// </remarks>
        private int PointerColumn(double x)
            => _charWidth > 0
                // Clamped at BOTH ends. Zero because a pointer inside the gutter is over no column,
                // and a negative one would flow into selection and mouse reporting as an index --
                // and Cols - 1 because the control is wider than a whole number of cells, so the
                // strip of padding at the right edge resolves to a column that does not exist. A
                // click there reported a column past the last one to the application, and asked the
                // selection for a cell off the end of the line.
                ? Math.Clamp((int)((x - Math.Max(0, GutterWidth)) / _charWidth), 0, Math.Max(0, _terminal.Cols - 1))
                : 0;

        /// <summary>The row under a pointer at <paramref name="y"/>, clamped to the grid.</summary>
        /// <remarks>
        /// The counterpart to <see cref="PointerColumn"/>, and it did not exist -- every caller
        /// divided by the row height and used the result unchecked. A pointer above the control gives
        /// a NEGATIVE row and one below the last line gives a row past the end, and both reached the
        /// selection and the application as if they were positions on screen. Both happen in ordinary
        /// use: a drag that leaves the control at speed reports well outside it, and a capture keeps
        /// delivering those events.
        /// </remarks>
        private int PointerRow(double y)
            => _charHeight > 0
                ? Math.Clamp((int)(y / _charHeight), 0, Math.Max(0, _terminal.Rows - 1))
                : 0;

        /// <summary>
        /// The pointer's horizontal offset into the cell area in device pixels, for SGR-Pixels
        /// (DECSET 1016) reports.
        /// </summary>
        /// <remarks>
        /// Scaled by the CELL metrics the application was told about (CSI 16 t), not by
        /// RenderScaling directly. Those are rounded, so a raw device-pixel position divided by them
        /// can land one cell off from <see cref="PointerColumn"/> near a boundary; scaling the
        /// fractional cell position by the same integer makes that division agree with the column
        /// exactly. Clamped like PointerColumn, to the grid and off the gutter.
        /// </remarks>
        private int PointerPixelX(double x)
            => _charWidth > 0
                ? ScaleToCellPixels((x - Math.Max(0, GutterWidth)) / _charWidth,
                                    _terminal.Cols, _terminal.Options.CellWidthPixels)
                : 0;

        /// <summary>The vertical counterpart to <see cref="PointerPixelX"/>.</summary>
        private int PointerPixelY(double y)
            => _charHeight > 0
                ? ScaleToCellPixels(y / _charHeight, _terminal.Rows, _terminal.Options.CellHeightPixels)
                : 0;

        private static int ScaleToCellPixels(double cells, int count, int cellPixels)
        {
            cellPixels = Math.Max(1, cellPixels);
            var last = Math.Max(0, count * cellPixels - 1);
            return Math.Clamp((int)(Math.Max(0, cells) * cellPixels), 0, last);
        }

    }
}
