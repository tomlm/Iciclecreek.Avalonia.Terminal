using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using XT = global::XTerm;

namespace Iciclecreek.Terminal;

public partial class TerminalView
{
    /// <summary>Mouse reporting, scroll speed and multi-click timing. Replace the record to update a live view.</summary>
    public static readonly StyledProperty<TerminalPointerOptions> PointerOptionsProperty =
        AvaloniaProperty.Register<TerminalView, TerminalPointerOptions>(
            nameof(PointerOptions), new TerminalPointerOptions(), validate: value => value != null);

    /// <inheritdoc cref="PointerOptionsProperty"/>
    public TerminalPointerOptions PointerOptions
    {
        get => GetValue(PointerOptionsProperty);
        set => SetValue(PointerOptionsProperty, value);
    }

    private readonly record struct ReportedPress(long Session, XT.Input.MouseButton Button, Point Point, KeyModifiers Keys);
    private readonly Dictionary<int, ReportedPress> _reportedPresses = new();
    private (int PointerId, ulong Time, Rect Area, KeyModifiers Keys, int Count)? _lastClick;

    private bool ShouldReportMouse(KeyModifiers keys, bool hover = false)
    {
        if (_terminal.MouseTrackingMode == XT.Input.MouseTrackingMode.None || !PointerOptions.MouseReporting || !IsLive)
            return false;

        // Historically Shift overrides presses and wheel events, but free motion still carries Shift.
        return !keys.HasFlag(KeyModifiers.Shift) || (PointerOptions.MouseShiftCapture ?? (hover || _terminal.ShiftEscape));
    }

    private void ResetPointerHistory()
    {
        _lastClick = null;
        _lastReportedMotion = null;
        _wheelResidual = _wheelResidualApp = 0;
    }

    private void ClearPointerSession()
    {
        ResetPointerHistory();
        _reportedPresses.Clear();
        ClearLocalGestures();
    }

    private void ClearLocalGestures()
    {
        _pendingUrlClicks.Clear();
        _pendingSelectionStart = null;
        _selectingPointerId = null;
    }

    private void OnPointerOptionsChanged()
    {
        ResetPointerHistory();
        if (PointerOptions.MouseReporting || _reportedPresses.Count == 0)
            return;

        // Sending the first release can re-enter the view through InputSent.
        var presses = _reportedPresses.Values.ToArray();
        _reportedPresses.Clear();
        foreach (var press in presses)
            FinishReportedPress(press);
    }

    // A host can consume the release in the tunnel. Avalonia then skips OnPointerReleased
    // but still drops capture. Forget this press so that loss does not synthesize another up.
    private void ObserveHandledRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Handled && TryTakeReportedPress(e, out _))
            _lastReportedMotion = null;
    }

    private bool TryTakeReportedPress(PointerReleasedEventArgs e, out ReportedPress press)
    {
        if (!_reportedPresses.TryGetValue(e.Pointer.Id, out press))
            return false;

        return (press.Button, e.InitialPressMouseButton) is
            ((XT.Input.MouseButton.Left, MouseButton.Left) or
             (XT.Input.MouseButton.Middle, MouseButton.Middle) or
             (XT.Input.MouseButton.Right, MouseButton.Right)) &&
            _reportedPresses.Remove(e.Pointer.Id);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_reportedPresses.Remove(e.Pointer.Id, out var press))
        {
            FinishReportedPress(press);
            return;
        }

        _pendingUrlClicks.Remove(e.Pointer.Id);
        if (_selectingPointerId == e.Pointer.Id)
        {
            if (!_pendingSelectionStart.HasValue)
                _terminal.Selection.EndSelection();
            _pendingSelectionStart = null;
            _selectingPointerId = null;
            _lastClick = null;
        }
    }

    // A release belongs to the application that got the down, even if Shift changed in between.
    // Losing capture or disabling reporting ends the gesture at its last known position.
    private async void FinishReportedPress(ReportedPress press)
    {
        _lastReportedMotion = null;
        if (!IsLive || SessionId != press.Session)
            return;

        try
        {
            var point = press.Point;
            var sequence = _terminal.GenerateMouseEvent(press.Button, PointerColumn(point.X), PointerRow(point.Y),
                PointerPixelX(point.X), PointerPixelY(point.Y), XT.Input.MouseEventType.Up, ConvertAvaloniaModifiers(press.Keys));
            if (!string.IsNullOrEmpty(sequence))
                await SendToPtyAsync(sequence, session: press.Session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error finishing mouse report: {ex.Message}");
        }
    }

    private int SelectionClickCount(PointerPressedEventArgs e, Point point)
    {
        var interval = PointerOptions.ClickRepeatInterval;
        if (interval == TimeSpan.Zero)
            return e.ClickCount;

        // Keep the platform's spatial tolerance. Only the allowed time between presses changes.
        var size = this.GetPlatformSettings()?.GetDoubleTapSize(e.Pointer.Type) ?? default;
        var area = new Rect(point, default(Size)).Inflate(new Thickness(size.Width / 2, size.Height / 2));
        int count = 1;
        if (_lastClick is { } last && last.PointerId == e.Pointer.Id && last.Keys == e.KeyModifiers &&
            last.Area.Contains(point) && e.Timestamp >= last.Time && e.Timestamp - last.Time <= interval.TotalMilliseconds)
            count = last.Count + 1;

        _lastClick = (e.Pointer.Id, e.Timestamp, area, e.KeyModifiers, count);
        return count;
    }

    private double WheelMultiplier(PointerWheelEventArgs e)
    {
        var options = PointerOptions;
        try
        {
            if (options.ScrollMultiplierSelector?.Invoke(e) is { } value && double.IsFinite(value) && value >= 0)
                return value;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Scroll multiplier selector threw: {ex.Message}");
        }
        return options.MouseScrollMultiplier;
    }
}
