using System;
using System.Collections.Immutable;
using Avalonia.Media;
using Avalonia.Platform;

namespace Iciclecreek.Terminal
{
    /// <summary>One four-character OpenType axis tag and a finite coordinate in design units.</summary>
    public readonly record struct TerminalFontAxis(string Tag, double Value);

    /// <summary>Supplies matching font instances for shaping and drawing on supporting hosts.</summary>
    public interface ITerminalFontVariationProvider
    {
        /// <summary>Return a distinct shapeable instance, or null to keep the original face.</summary>
        Typeface? Select(Typeface source, ImmutableArray<TerminalFontAxis> axes);

        /// <summary>Return the selected glyph's Y-up design-unit outline, or null for native drawing.</summary>
        IGeometryImpl? GetGlyphOutline(GlyphTypeface face, ushort glyph);
    }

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
        bool AllowSynthetic = true, bool Disabled = false)
    {
        // ImmutableArray itself compares storage identity. Face records compare axis values.
        private readonly record struct AxisSet(ImmutableArray<TerminalFontAxis> Items)
        {
            public bool Equals(AxisSet other) => Items.AsSpan().SequenceEqual(other.Items.AsSpan());

            public override int GetHashCode()
            {
                var hash = new HashCode();
                foreach (var axis in Items.AsSpan())
                    hash.Add(axis);
                return hash.ToHashCode();
            }
        }

        private readonly AxisSet _variations = new([]);

        /// <summary>Design coordinates in the font's own units, sorted by tag. Requires a variation provider.</summary>
        public ImmutableArray<TerminalFontAxis> Variations
        {
            get => _variations.Items;
            init
            {
                if (value.IsDefaultOrEmpty)
                {
                    _variations = new([]);
                    return;
                }
                if (value.Length > 32)
                    throw new ArgumentException("Specify at most 32 font axes.", nameof(Variations));

                var sorted = value.Sort(static (a, b) => string.CompareOrdinal(a.Tag, b.Tag));
                string? previous = null;
                foreach (var (tag, coordinate) in sorted)
                {
                    if (tag is not { Length: 4 } || tag == "    " || !double.IsFinite(coordinate))
                        throw new ArgumentException("Specify a four-character tag and a finite coordinate.", nameof(Variations));
                    foreach (char c in tag)
                        if (c is < ' ' or > '~')
                            throw new ArgumentException("Axis tags must contain printable ASCII.", nameof(Variations));
                    if (previous == tag)
                        throw new ArgumentException("Axis tags must be unique.", nameof(Variations));
                    previous = tag;
                }
                _variations = new(sorted);
            }
        }
    }

    /// <summary>An inclusive Unicode codepoint range to draw in a preferred family.</summary>
    public readonly record struct TerminalFontRange(int First, int Last, FontFamily Family);

    /// <summary>Optional cell text overrides. The view's FontFamily still determines grid metrics.</summary>
    public sealed record TerminalFontOptions
    {
        /// <summary>Optional support for face variations. Null keeps native rendering for every face.</summary>
        public ITerminalFontVariationProvider? VariationProvider { get; init; }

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
