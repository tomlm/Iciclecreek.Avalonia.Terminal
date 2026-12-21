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
    private readonly Dictionary<(int PointerId, XT.Input.MouseButton Button), ReportedPress> _reportedPresses = new();
    private (int PointerId, ulong Time, Rect Area, KeyModifiers Keys, int Count)? _lastClick;

    private bool ShouldReportMouse(KeyModifiers keys, bool hover = false)
    {
        if (IsReadOnly || _terminal.MouseTrackingMode == XT.Input.MouseTrackingMode.None || !PointerOptions.MouseReporting || !IsLive)
            return false;

        // Historically Shift overrides presses and wheel events, but free motion still carries Shift.
        return !keys.HasFlag(KeyModifiers.Shift) || (PointerOptions.MouseShiftCapture ?? (hover || _terminal.ShiftEscape));
    }

    private void ResetPointerHistory()
    {
        _lastClick = null;
        _lastReportedMotion = null;
        _wheelResidual = _wheelResidualApp = _wheelResidualKeys = _wheelResidualX = _wheelResidualAppX = 0;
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
        if (!PointerOptions.MouseReporting)
            FinishReportedPresses();
    }

    private void RefreshReportedPresses(PointerEventArgs e, Point point)
    {
        if (_reportedPresses.Count == 0)
            return;

        // A drag reports one button, but a later capture loss must release every
        // button held by this pointer at its most recent position.
        var session = SessionId;
        foreach (var (key, press) in _reportedPresses)
            if (key.PointerId == e.Pointer.Id && press.Session == session)
                _reportedPresses[key] = press with { Point = point, Keys = e.KeyModifiers };
    }

    private void FinishReportedPresses(int? pointerId = null)
    {
        if (_reportedPresses.Count == 0)
            return;

        // Remove the whole batch before InputSent can re-enter the view.
        var presses = _reportedPresses.Where(pair => pointerId == null || pair.Key.PointerId == pointerId).ToArray();
        foreach (var pair in presses)
            _reportedPresses.Remove(pair.Key);
        var permit = _writePermit;
        foreach (var pair in presses)
        {
            if (permit != _writePermit)
                break;
            FinishReportedPress(pair.Value);
        }
    }

    private static XT.Input.MouseButton PressedButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed => XT.Input.MouseButton.Left,
        PointerUpdateKind.MiddleButtonPressed => XT.Input.MouseButton.Middle,
        PointerUpdateKind.RightButtonPressed => XT.Input.MouseButton.Right,
        _ => XT.Input.MouseButton.None
    };

    private static XT.Input.MouseButton ReleasedButton(PointerEventArgs e, PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonReleased => XT.Input.MouseButton.Left,
        PointerUpdateKind.MiddleButtonReleased => XT.Input.MouseButton.Middle,
        PointerUpdateKind.RightButtonReleased => XT.Input.MouseButton.Right,
        PointerUpdateKind.Other when e is PointerReleasedEventArgs release => release.InitialPressMouseButton switch
        {
            MouseButton.Left => XT.Input.MouseButton.Left,
            MouseButton.Middle => XT.Input.MouseButton.Middle,
            MouseButton.Right => XT.Input.MouseButton.Right,
            _ => XT.Input.MouseButton.None
        },
        _ => XT.Input.MouseButton.None
    };

    // Avalonia routes intermediate button transitions as moves. A tunnel handler
    // consuming either form of release also owns the decision not to report it.
    private void ObserveHandledRelease(object? sender, PointerEventArgs e)
    {
        if (!e.Handled)
            return;

        var button = ReleasedButton(e, e.GetCurrentPoint(this).Properties.PointerUpdateKind);
        if (button == XT.Input.MouseButton.None)
            return;

        if (button == XT.Input.MouseButton.Left)
            _pendingUrlClicks.Remove(e.Pointer.Id);
        EndPointerSelection(e.Pointer.Id, button);
        RefreshReportedPresses(e, e.GetPosition(this));
        if (_reportedPresses.Remove((e.Pointer.Id, button)))
            _lastReportedMotion = null;
    }

    private bool ReleaseReportedButton(PointerEventArgs e, XT.Input.MouseButton button)
    {
        if (!_reportedPresses.Remove((e.Pointer.Id, button), out var press))
            return false;

        FinishReportedPress(press with { Point = e.GetPosition(this), Keys = e.KeyModifiers });
        return true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        FinishReportedPresses(e.Pointer.Id);
        _pendingUrlClicks.Remove(e.Pointer.Id);
        if (EndPointerSelection(e.Pointer.Id, _selectingButton))
            _lastClick = null;
    }

    private XT.Input.MouseButton _selectingButton;

    private bool EndPointerSelection(int pointerId, XT.Input.MouseButton button)
    {
        if (_selectingPointerId != pointerId || _selectingButton != button)
            return false;

        if (!_pendingSelectionStart.HasValue)
            _terminal.Selection.EndSelection();
        _pendingSelectionStart = null;
        _selectingPointerId = null;
        return true;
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

    private int SelectionClickCount(PointerEventArgs e, Point point)
    {
        var interval = PointerOptions.ClickRepeatInterval;
        if (interval == TimeSpan.Zero)
            return (e as PointerPressedEventArgs)?.ClickCount ?? 1;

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
