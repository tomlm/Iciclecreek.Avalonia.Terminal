# Cell colours

`TerminalView`, `TerminalControl` and `TerminalWindow` share the styled property
`CellColors`. Replace the immutable options to repaint an existing terminal.

```csharp
terminal.CellColors = new TerminalCellColors
{
    Selection = new(CellColor.Background, CellColor.Foreground),
    Search = new(Colors.Black, Colors.Gold),
    SearchCurrent = new(Foreground: Colors.White, Background: Colors.DarkBlue),
    Cursor = CellColor.Foreground,
    CursorText = CellColor.Background,
    ApplyBackgroundOpacityToCells = true
};
terminal.CellColors = terminal.CellColors with { Cursor = null, CursorText = null };
```

Each pair takes foreground first, background second. Either can be an Avalonia
`Color`, `CellColor.Foreground` or `CellColor.Background`. Both references read
the original cell after inverse and reverse video, before faint, conceal and blink.

* An unset pair keeps the existing overlay above text and pictures. A configured
  pair paints behind the glyph. Omit its foreground to retain the ink or its
  background to use `SelectionBrush`, `SearchHighlightBrush` or `SearchCurrentBrush`.
  Selection takes precedence over a match. A wide glyph is painted as one cell.
* `Cursor` sets the RGB of the bar, underline, filled block or block outline.
  Use `CellColor.Foreground` or `CellColor.Background` to follow the displayed
  caret, including the moving edge of a keyboard selection. The renderer uses
  the original cell colours from that frame, before highlights. A wide glyph's
  continuation uses its leading cell. Blank cells use their own colours or the
  defaults. A literal `Color` also works. In every case `CursorColor.A` controls
  opacity, independently of the cell, literal and cursor text. Null, a missing
  cell or a non-solid brush falls back to `CursorColor`. The override leaves
  emulator colour reports (OSC 12) unchanged.
* Filled block cursor text uses `CursorText`, then `Terminal.Options.Theme.CursorAccent`,
  then the original background brush. An accent-only change is read
  on the next repaint. For an immediate update, set `CellColors.CursorText` on the host.
* Explicit cell fills stay opaque by default. Opt in to share a solid
  `Background` brush’s combined alpha and opacity. Text, images and highlight
  brushes keep their own opacity. Gradients have no single surface alpha.
* Avalonia’s drawing backend controls compositing. The control cannot select a
  linear colour space or apply glyph coverage correction through `DrawingContext`.

## Cell opacity over a host image

When the host already paints an image and its background, leave the view's
background transparent and supply the intended cell opacity separately.

```csharp
terminal.CellColors = terminal.CellColors with
{
    ApplyBackgroundOpacityToCells = true,
    CellBackgroundOpacity = 0.6
};
```

Only explicit cell fills and their padding extensions use this opacity. The
default surface stays transparent, so the host image shows through. Each fill
composites over the pixels already painted by the host. A 60% fill leaves 40%
of an opaque image visible, including any tint the host already applied.
The renderer cannot remove that tint beneath a cell. Highlights, cursor and
glyphs retain their own opacity.

The override leaves surface painting unchanged. Opaque and non-solid backgrounds
remain underneath the fills. With a translucent solid background and cell opacity
enabled, the renderer leaves gaps under explicit fills to avoid applying the
surface opacity twice.

Finite values are clamped to [0, 1]. Set `CellBackgroundOpacity` to `null` to
resume using the solid background's alpha times its brush opacity (zero for a
transparent brush). Non-finite values use the same fallback. Without a solid
brush the fallback is 1. With `ApplyBackgroundOpacityToCells` off, the default,
the override is ignored.

## Extending backgrounds into padding

`CellColors.PaddingFill` defaults to `null` (background mode). The host owns layout,
including margins, balancing translations and the scrollbar. After layout, supply
two rectangles in **view-local coordinates**. `inner` is the original visible
content clip. `outer` covers the translated view's entire pane up to the scrollbar
and can start at negative coordinates.

```csharp
// view is PART_TerminalView. Set CellColors on the control that owns the binding.
view.Clip = new RectangleGeometry(outer);
terminal.CellColors = terminal.CellColors with
{
    PaddingFill = new TerminalPaddingFill(inner, outer, ExtendAlways: false)
};
```

The host must set the view's **outer Clip** and allow painting beyond the view's
bounds. An ancestor clip or `ClipToBounds` at the inner edge would cut off the
padding. Leave that padding unpainted so a translucent fill composites once.
The view clips content to the inner area and keeps input within the original
bounds and inner clip. Changing the rectangles repaints without resizing the grid.
To disable, set `PaddingFill` to `null` and restore the original host clip.

* **extend** uses the nearest cell background. On the primary screen a top or bottom
  row with any default background, an OSC 133 prompt start, or a Powerline character
  (U+E0A0–E0D7) keeps the surface background in that vertical strip and its corners.
  The sides still extend. Alternate screens always extend.
* **extend-always** sets `ExtendAlways` to `true` to extend both axes on either screen.

The renderer uses the current frame's background fills after inverse and reverse
video, with the same cell opacity policy. Images, selection, search and cursor ink
do not extend. The gutter blocks leftward extension. A visible DEC status line is
the bottom row. Only rectangular clips and translations are covered by this contract.
