// Optional source for an Avalonia 12.2.2 host. Include explicitly in the host project.
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace Iciclecreek.Terminal;

internal sealed class AvaloniaFontVariations : ITerminalFontVariationProvider
{
    public static AvaloniaFontVariations Instance { get; } = new();

    private AvaloniaFontVariations() { }

    // Avalonia retains each requested instance for the source face's lifetime.
    // Bound admission across views, without keeping the source itself alive.
    private static readonly ConditionalWeakTable<GlyphTypeface, HashSet<FontVariationSettings>> Instances = new();
    private const int InstanceLimit = 128;

    public Typeface? Select(Typeface requested, ImmutableArray<TerminalFontAxis> axes)
    {
        try
        {
            var source = requested.GlyphTypeface;
            if (source.VariationAxes.Count == 0)
                return null;

            // Ignore unknown tags and count an out-of-range value only once at the limit.
            var coordinates = new List<FontVariation>();
            foreach (var coordinate in axes)
            {
                var tag = OpenTypeTag.Parse(coordinate.Tag);
                foreach (var axis in source.VariationAxes)
                {
                    if (axis.Tag != tag)
                        continue;
                    coordinates.Add(new FontVariation(tag, Math.Clamp(coordinate.Value, axis.MinimumValue, axis.MaximumValue)));
                    break;
                }
            }
            if (coordinates.Count == 0)
                return null;
            var settings = new FontVariationSettings(coordinates);

            var instances = Instances.GetValue(source, static _ => new());
            lock (instances)
            {
                if (instances.Count == 0)
                {
                    if (!source.PlatformTypeface.TryGetTable(OpenTypeTag.Parse("gvar"), out _) ||
                        source.PlatformTypeface.TryGetTable(OpenTypeTag.Parse("COLR"), out _) ||
                        source.PlatformTypeface.TryGetTable(OpenTypeTag.Parse("SVG "), out _))
                        return null;

                    // Some backends have a shaper but no stream geometry builder.
                    _ = source.GetGlyphOutline(0);
                }
                if (instances.Count >= InstanceLimit && !instances.Contains(settings))
                    return null;
                instances.Add(settings);
            }

            var varied = source.WithVariations(settings);
            // A shaper without variation support (including missing native exports)
            // reuses the source shaper. In that case keep both halves unvaried.
            if (ReferenceEquals(varied, source) ||
                ReferenceEquals(varied.TextShaperTypeface, source.TextShaperTypeface))
                return null;

            return new Typeface(requested.FontFamily, requested.Style, requested.Weight, requested.Stretch, settings);
        }
        catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }

    public IGeometryImpl? GetGlyphOutline(GlyphTypeface face, ushort glyph)
        => face.GetGlyphOutline(glyph);
}
