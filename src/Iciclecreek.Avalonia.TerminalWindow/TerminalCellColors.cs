using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Iciclecreek.Terminal;

/// <summary>A literal colour or one of the cell's colours after inverse and reverse video.</summary>
public readonly record struct CellColor
{
    private readonly Color? _color;
    private readonly bool _background;

    public CellColor(Color color) => _color = color;
    private CellColor(bool background) => _background = background;

    public static CellColor Foreground => default;
    public static CellColor Background => new(true);
    public static implicit operator CellColor(Color color) => new(color);

    internal IBrush Resolve(IBrush foreground, IBrush background) =>
        _color is Color color ? new ImmutableSolidColorBrush(color) : _background ? background : foreground;
}

/// <summary>Omit the foreground to keep the cell ink, or the background to use the host's highlight brush.</summary>
public readonly record struct CellHighlight(CellColor? Foreground = null, CellColor? Background = null);

/// <summary>Extend edge backgrounds to the host's padding without changing the grid.</summary>
/// <param name="InnerClip">Original content clip in view-local coordinates.</param>
/// <param name="OuterBounds">Post-translation paint bounds, excluding the scrollbar. Set the view's Clip to this rectangle.</param>
/// <param name="ExtendAlways">Also extend primary-screen rows with defaults, prompt marks or Powerline glyphs vertically.</param>
public sealed record TerminalPaddingFill(Rect InnerClip, Rect OuterBounds, bool ExtendAlways = false);

/// <summary>Optional cell paint overrides. Replace the record to update a live terminal.</summary>
public sealed record TerminalCellColors
{
    /// <summary>Optional padding geometry. Null leaves the host's padding untouched.</summary>
    public TerminalPaddingFill? PaddingFill { get; init; }

    public CellHighlight Selection { get; init; }
    public CellHighlight Search { get; init; }
    public CellHighlight SearchCurrent { get; init; }

    /// <summary>Cursor fill or outline RGB at the displayed caret. CursorColor supplies alpha, or the whole colour when unset.</summary>
    public CellColor? Cursor { get; init; }

    /// <summary>Text under the filled block cursor. Defaults to the theme's CursorAccent, then the cell background.</summary>
    public CellColor? CursorText { get; init; }

    /// <summary>Apply the configured or derived opacity to explicit cell backgrounds.</summary>
    public bool ApplyBackgroundOpacityToCells { get; init; }

    /// <summary>
    /// With <see cref="ApplyBackgroundOpacityToCells"/> enabled, override explicit fill opacity
    /// without changing the surface. Finite values are clamped to [0, 1]. Null or non-finite
    /// values use the solid background's effective opacity, or 1 for other brushes.
    /// </summary>
    public double? CellBackgroundOpacity { get; init; }
}
