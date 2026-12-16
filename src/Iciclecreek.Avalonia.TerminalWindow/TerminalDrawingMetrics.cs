namespace Iciclecreek.Terminal
{
    /// <summary>
    /// Changes to drawing metrics, in layout pixels or percentages of each original metric.
    /// Positive baseline adjustments raise the text. Positive line positions move down.
    /// No adjustment changes the grid or the font selection.
    /// </summary>
    public sealed record TerminalDrawingMetrics
    {
        /// <summary>Use the renderer's original metrics.</summary>
        public static TerminalDrawingMetrics Default { get; } = new();

        /// <summary>Stroke width of the built-in box-drawing lines.</summary>
        public CellSizeAdjustment BoxThickness { get; init; }

        /// <summary>Height of the cursor box, centred on the font cell.</summary>
        public CellSizeAdjustment CursorHeight { get; init; }

        /// <summary>Width of a bar, height of an underline or stroke of a hollow block.</summary>
        public CellSizeAdjustment CursorThickness { get; init; }

        /// <summary>Distance from the bottom of the font cell to the baseline. Positive adjustments raise the text.</summary>
        public CellSizeAdjustment FontBaselineFromBottom { get; init; }

        /// <summary>Maximum height of private-use icons, relative to the font cell height.</summary>
        public CellSizeAdjustment IconHeight { get; init; }

        public CellSizeAdjustment OverlinePosition { get; init; }
        public CellSizeAdjustment OverlineThickness { get; init; }
        public CellSizeAdjustment StrikethroughPosition { get; init; }
        public CellSizeAdjustment StrikethroughThickness { get; init; }
        public CellSizeAdjustment UnderlinePosition { get; init; }
        public CellSizeAdjustment UnderlineThickness { get; init; }
    }
}
