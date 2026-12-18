# Terminal drawing metrics

`TerminalControl`, `TerminalWindow` and `TerminalView` expose the same two styled properties.
Replace the immutable settings to repaint a live terminal. The grid, reported cell size and font selection stay unchanged.

```csharp
terminal.DrawingMetrics = terminal.DrawingMetrics with
{
    BoxThickness = CellSizeAdjustment.Pixels(1),
    FontBaselineFromBottom = CellSizeAdjustment.Pixels(1),
    IconHeight = CellSizeAdjustment.Percent(-10),
    UnderlineThickness = CellSizeAdjustment.Pixels(1),
};
terminal.CursorStyle = XTerm.Common.CursorStyle.Block;
terminal.HollowBlockCursor = true;
```

Each value adds layout pixels or a percentage of the original metric.
A positive baseline adjustment raises the text. A positive line position adjustment moves the stroke down.
For example, a baseline 4 pixels above the font cell's bottom moves up 2 pixels with `Percent(50)`
and down 2 pixels with `Percent(-50)`.
Adjusted strokes snap to device pixels and stay at least one pixel thick.
Zero and non-finite values leave the metric unchanged. Assign `TerminalDrawingMetrics.Default`
and set `HollowBlockCursor` to `false` to restore the original drawing behaviour.

| Setting | Effect |
| --- | --- |
| `BoxThickness` | Changes the cross-section of built-in box strokes. Font-drawn arcs and diagonals, block fills and Powerline shapes keep their geometry. |
| `CursorHeight` | Changes the font-height cursor box, centred and limited to the row when adjusted. |
| `CursorThickness` | Adjusts the 2-pixel bar or underline and the 1-pixel outline. The focused filled block has no stroke. |
| `FontBaselineFromBottom` | Adjusts the original distance from the bottom of the font cell to the baseline, clamped to the font cell. The cursor box stays put. |
| `IconHeight` | Caps ink height at the adjusted font-cell height. Single private-use glyphs shrink proportionally only when needed. Powerline U+E0A0–E0D7 and multi-codepoint clusters are excluded. |
| `OverlinePosition`, `StrikethroughPosition`, `UnderlinePosition` | Move each stroke's centre relative to its original distance from the row top, limited to the available row. |
| `OverlineThickness`, `StrikethroughThickness`, `UnderlineThickness` | Change the respective font strokes. Double and curly underlines reserve space for the gap or wave. |

`HollowBlockCursor` keeps the block outlined while focused. The emulator still sees
`CursorStyle.Block`. Switching to a bar or underline takes effect normally.
Icon detection uses Unicode ranges, so it cannot distinguish a custom private-use letter from an icon.
When the backend exposes no ink bounds, the cap uses the text or font-cell height.
Overline settings act on cells marked as overlined. XTerm.NET 3.0.3 exposes the
attribute but does not set it from SGR 53. With SGR 53/55 support, the emulator sets
and clears the attribute directly.
