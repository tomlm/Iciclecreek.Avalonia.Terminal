using Avalonia.Input;
using System;

namespace Iciclecreek.Terminal;

/// <summary>Mouse reporting, scrolling and selection settings for a terminal.</summary>
/// <remarks>
/// The local and application wheel paths keep separate fractions, and so do the two axes.
/// Reversing direction drops that path's remainder. Changing options clears every remainder and
/// the custom click count. Application reports retain the limit of twelve per event, horizontal
/// ones (buttons 66 and 67) included. Press-only tracking scrolls locally.
/// On the alternate screen with no mouse tracking, the wheel sends cursor keys, up and down for
/// the vertical wheel and left and right for the horizontal one (alternate scroll, DECSET 1007),
/// unless the application turned that off; set <see cref="XTerm.Terminal.AlternateScrollDefault"/>
/// on the view's terminal to change the default. A horizontal wheel that neither of those takes is
/// left unhandled, for a scroller around the terminal.
/// </remarks>
/// <example>
/// <code>
/// control.PointerOptions = control.PointerOptions with
/// {
///     MouseShiftCapture = false,
///     MouseScrollMultiplier = 1.5,
///     ClickRepeatInterval = TimeSpan.FromMilliseconds(400)
/// };
/// </code>
/// </example>
public sealed record TerminalPointerOptions
{
    /// <summary>
    /// Allow a connected application to request mouse reports. Set to false to keep selection,
    /// clipboard gestures and scrolling local. A reported press still gets its matching release.
    /// </summary>
    public bool MouseReporting { get; init; } = true;

    /// <summary>
    /// Null follows XTSHIFTESCAPE for clicks and scrolling and preserves ordinary hover reports.
    /// False reserves Shift for the host. True passes Shift to an application tracking the mouse.
    /// A drag belongs to the recipient of its press, even when Shift changes.
    /// </summary>
    /// <remarks>
    /// XTerm exposes the same ShiftEscape value initially and after CSI &gt; 0 s.
    /// There is no separate setting for starting with application capture until the first override.
    /// </remarks>
    public bool? MouseShiftCapture { get; init; }

    /// <summary>
    /// Scale wheel deltas, on both axes, before accumulating fractional steps. One notch normally
    /// scrolls three local lines, sends one application report, or sends cursor keys on the
    /// alternate screen (one on Windows, as Windows Terminal does; three elsewhere, as Ghostty
    /// does). Zero consumes the wheel silently.
    /// </summary>
    public double MouseScrollMultiplier
    {
        get;
        init => field = double.IsFinite(value) && value >= 0
            ? value : throw new ArgumentOutOfRangeException(nameof(MouseScrollMultiplier));
    } = 1;

    /// <summary>
    /// Optionally choose a multiplier per event, for example when the host has device-specific
    /// precision information. Avalonia supplies a delta but no precision flag. Return null to use
    /// <see cref="MouseScrollMultiplier"/>. Invalid results also use that default.
    /// </summary>
    public Func<PointerWheelEventArgs, double?>? ScrollMultiplierSelector { get; init; }

    /// <summary>
    /// Maximum time between local left presses for word and line selection.
    /// Zero uses Avalonia's click count and platform timing.
    /// </summary>
    public TimeSpan ClickRepeatInterval
    {
        get;
        init => field = value >= TimeSpan.Zero
            ? value : throw new ArgumentOutOfRangeException(nameof(ClickRepeatInterval));
    }
}
