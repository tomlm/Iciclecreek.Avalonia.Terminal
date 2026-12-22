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
  `Stretch` apply. For a named face, prefer a single family. A named variable instance without
  a distinct Avalonia typeface must be requested by coordinates.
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

## Optional variable TrueType fonts

The Terminal binary requires Avalonia and Avalonia.Skia 12.1.4 or later. No project changes
are needed for native text. Without a provider, coordinates leave native rendering unchanged,
including on 12.2.2. The package adds no build targets or automatic source files.

Keep Avalonia and Avalonia.Skia on the same version. For a 12.2.2 host, explicitly compile
the packaged adapter in the project that creates your options. This example uses a local
4.3.0 build. Substitute a package version containing the adapter when using a release.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Avalonia" Version="12.2.2" />
    <PackageReference Include="Avalonia.Skia" Version="12.2.2" />
    <PackageReference Include="Iciclecreek.Avalonia.Terminal" Version="4.3.0"
                      GeneratePathProperty="true" />
    <Compile Include="$(PkgIciclecreek_Avalonia_Terminal)/tools/AvaloniaFontVariations.cs"
             Link="AvaloniaFontVariations.cs" />
  </ItemGroup>
</Project>
```

```csharp
using Avalonia.Media;
using Iciclecreek.Terminal;

public static class TerminalFonts
{
    private static TerminalFontFace Face(FontStyle style, int weight) =>
        new(Style: style, Weight: FontWeight.Normal)
        {
            Variations = [new("wght", weight), new("wdth", 90)]
        };

    public static TerminalFontOptions Create() => new()
    {
        VariationProvider = AvaloniaFontVariations.Instance,
        Regular = Face(FontStyle.Normal, 420),
        Bold = Face(FontStyle.Normal, 720),
        Italic = Face(FontStyle.Italic, 420),
        BoldItalic = Face(FontStyle.Italic, 720)
    };
}
```

Set `control.FontOptions = TerminalFonts.Create();` on a control using a variable family
with compatible upright and italic faces. Registration applies only to those options.
The adapter is internal to the including assembly. For a project reference, link the same
`tools/AvaloniaFontVariations.cs` file from the Terminal source tree instead of the package.
When changing options at runtime use `with` to preserve the provider.

- Use the font's design units. Unknown tags are ignored and values clamp to the font's
  range. Use up to 32 distinct nonblank four-character printable ASCII tags with finite values.
  Default or empty coordinates leave the original drawing path in place.
- With a variation-aware shaper such as HarfBuzz, Terminal shapes the selected instance
  and paints its TrueType `glyf`/`gvar` outlines. Grid metrics stay fixed. Choose compatible
  widths for ligatures. Outlines lack native hinting and synthetic slant or weight.
  Simple runs reuse their shaped glyphs. Formatted runs such as ligatures and decorated
  text cost more because they are recorded again on each paint, even with cached outlines.
- Static fonts, CFF2, bitmap-only faces, COLR/SVG fonts, missing clusters and shapers
  without variations keep ordinary font handling. A glyph without a usable contour falls
  back to native drawing. Use native text for color and bitmap glyphs.
- Each view caches up to 1,024 design-unit outlines, cleared on family or options changes.
  Avalonia retains instances for the life of the source face. Across views, Terminal admits
  up to 128 coordinate sets per source face. Further new sets use the ordinary face.
  Prefer a fixed selection of styles over animating axes.

For source builds, the tests and headless smoke project default to 12.1.4. Pass
`-p:TerminalVariableFonts=true` to either project to exercise the 12.2.2 adapter.
This switch applies only to those projects. It does not enable the adapter in apps.
