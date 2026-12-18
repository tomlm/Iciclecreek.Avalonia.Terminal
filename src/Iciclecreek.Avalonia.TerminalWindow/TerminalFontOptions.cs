using System.Collections.Immutable;
using Avalonia.Media;

namespace Iciclecreek.Terminal
{
    /// <summary>Overrides for one terminal rendition. Unspecified attributes follow the cell's SGR.</summary>
    /// <param name="Family">A family or fallback chain. Defaults to the view's FontFamily.</param>
    /// <param name="Name">An optional face name within the family, such as "SemiBold".</param>
    /// <param name="Weight">Weight to request when no named face matches.</param>
    /// <param name="Style">Slant to request when no named face matches.</param>
    /// <param name="Stretch">Width to request when no named face matches.</param>
    /// <param name="AllowSynthetic">Allow Avalonia to simulate a missing bold or italic face.</param>
    /// <param name="Disabled">Draw this rendition with the regular face, preserving non-font attributes.</param>
    public sealed record TerminalFontFace(
        FontFamily? Family = null, string? Name = null, FontWeight? Weight = null,
        FontStyle? Style = null, FontStretch Stretch = FontStretch.Normal,
        bool AllowSynthetic = true, bool Disabled = false);

    /// <summary>An inclusive Unicode codepoint range to draw in a preferred family.</summary>
    public readonly record struct TerminalFontRange(int First, int Last, FontFamily Family);

    /// <summary>Optional cell text overrides. The view's FontFamily still determines grid metrics.</summary>
    public sealed record TerminalFontOptions
    {
        public TerminalFontFace? Regular { get; init; }
        public TerminalFontFace? Bold { get; init; }
        public TerminalFontFace? Italic { get; init; }
        public TerminalFontFace? BoldItalic { get; init; }

        internal TerminalFontFace? FaceFor(FontStyle style, FontWeight weight)
            => (style == FontStyle.Italic, weight == FontWeight.Bold) switch
            {
                (true, true) => BoldItalic,
                (true, false) => Italic,
                (false, true) => Bold,
                _ => Regular
            };

        /// <summary>The first matching range wins. A cluster follows its base codepoint.</summary>
        public ImmutableArray<TerminalFontRange> CodepointMap { get; init; } = [];

        /// <summary>Shape the cell under the visible caret separately, even during blink-off.</summary>
        public bool BreakAtCursor { get; init; }

        /// <summary>Outline glyphs with their foreground brush.</summary>
        public bool Thicken { get; init; }

        /// <summary>Full outline pen width in device-independent pixels, before row transforms.</summary>
        public double StrokeWidth { get; init; } = 0.5;
    }
}
