# Choosing fonts for terminal cells

Set `FontOptions` on `TerminalControl`, `TerminalWindow` or `TerminalView`. Keep using
`FontFamily` and `FontSize` for the grid, and `Ligatures` and `FontFeatures` for OpenType shaping.
Choose faces with compatible advances, especially for shaped runs.

```csharp
using Avalonia.Media;
using Iciclecreek.Terminal;

var control = new TerminalControl
{
    FontFamily = new FontFamily("Cascadia Code,Consolas,monospace"),
    Ligatures = true,
    FontOptions = new TerminalFontOptions
    {
        Regular = new(Name: "Regular"),
        Bold = new(new FontFamily("Cascadia Code"), Weight: FontWeight.SemiBold),
        Italic = new(Disabled: true),
        BoldItalic = new(AllowSynthetic: false),
        CodepointMap = [new(0xE000, 0xF8FF, new FontFamily("Symbols Nerd Font Mono"))],
        BreakAtCursor = true,
        Thicken = true,
        StrokeWidth = 0.35
    }
};
```

Replace the immutable options to update existing text. Assign `null` (the default) to restore
the usual rendering. Cell dimensions, cursor painting and IME overlays do not change.

- Each rendition is independent. An unspecified face uses the grid family and the cell's normal SGR weight and slant.
  `Disabled` uses the regular face while preserving the cell's colors and other attributes.
- `Name` matches a localized face name exposed by Avalonia, ignoring case. A match selects its
  weight, style and stretch. If no match is enumerable, the requested `Weight`, `Style` and
  `Stretch` apply. For a named face, prefer a single family. Arbitrary variable-font axes and
  named instances without a distinct Avalonia typeface are unavailable.
- Avalonia can simulate missing faces by default. `AllowSynthetic = false` drops the simulated
  attributes reported for that rendition. The platform controls fallback inside complex shaped text.
- The first inclusive range containing a cell's base codepoint takes precedence over its usual
  family and face name, including for block characters. Missing families fall back to the cell's
  usual font. Keep the map empty to use ordinary font fallback.
- `BreakAtCursor` isolates the visible caret cell during shaping, including between blinks.
  Moving the caret lets ligatures form again. This is off by default.
- `Thicken` adds an outline in the text brush. It defaults to off. `StrokeWidth` is the full
  pen width in DIPs before scaling (default 0.5). Nonpositive or nonfinite widths add no stroke.
  Bitmap glyphs and backends without outlines keep the normal fill.
