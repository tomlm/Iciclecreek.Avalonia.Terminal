using System;
using System.Globalization;

namespace Iciclecreek.Terminal
{
    /// <summary>
    /// A change to one dimension of the character cell the font gives: a number of layout pixels
    /// added (<c>-1</c>), or a percentage of the font's own cell (<c>-3%</c>). The default changes
    /// nothing. See <see cref="TerminalView.CellWidthAdjustmentProperty"/> and
    /// <see cref="TerminalView.CellHeightAdjustmentProperty"/>.
    /// </summary>
    /// <remarks>
    /// The same two forms as Ghostty's <c>adjust-cell-width</c> and <c>adjust-cell-height</c>: the value
    /// is the amount to CHANGE the cell by, so <c>1</c> makes it one pixel bigger and does not set it to
    /// one pixel. Pixels here are Avalonia's device-independent pixels, the unit every other length in
    /// the control is in.
    /// </remarks>
    /// <param name="Amount">Pixels to add, or the percentage to add when <paramref name="IsPercent"/>; negative shrinks.</param>
    /// <param name="IsPercent">Whether <paramref name="Amount"/> is a percentage of the font's cell.</param>
    public readonly record struct CellSizeAdjustment(double Amount, bool IsPercent)
    {
        /// <summary>The smallest a cell is made, however large a negative adjustment is.</summary>
        public const double MinimumCellSize = 1.0;

        /// <summary>No change: the cell the font gives.</summary>
        public static CellSizeAdjustment None => default;

        /// <summary><paramref name="pixels"/> added to the font's cell.</summary>
        public static CellSizeAdjustment Pixels(double pixels) => new(pixels, false);

        /// <summary><paramref name="percent"/> percent of the font's cell added to it.</summary>
        public static CellSizeAdjustment Percent(double percent) => new(percent, true);

        /// <summary>Whether this changes nothing.</summary>
        public bool IsNone => Amount == 0 || !double.IsFinite(Amount);

        /// <summary>
        /// The cell <paramref name="fontCell"/> becomes, never under <see cref="MinimumCellSize"/>. A
        /// font that measured nothing (zero) stays nothing, so callers' "no metrics yet" checks still hold.
        /// </summary>
        public double Apply(double fontCell)
        {
            if (fontCell <= 0 || IsNone)
                return fontCell;

            var adjusted = IsPercent ? fontCell * (1 + Amount / 100) : fontCell + Amount;
            return double.IsFinite(adjusted) ? Math.Max(MinimumCellSize, adjusted) : fontCell;
        }

        /// <summary>
        /// Reads <c>-1</c>, <c>2.5</c>, <c>20%</c> or <c>-3.5%</c> (invariant culture, surrounding space
        /// allowed). An empty string is <see cref="None"/>.
        /// </summary>
        public static bool TryParse(string? text, out CellSizeAdjustment value)
        {
            value = None;
            if (text is null)
                return false;

            var s = text.Trim();
            if (s.Length == 0)
                return true;

            var percent = s.EndsWith('%');
            if (percent)
                s = s[..^1].TrimEnd();

            if (!double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                                 CultureInfo.InvariantCulture, out var amount) || !double.IsFinite(amount))
                return false;

            value = new CellSizeAdjustment(amount, percent);
            return true;
        }

        /// <summary>
        /// <see cref="TryParse"/>, throwing <see cref="FormatException"/> on text it cannot read. Avalonia's
        /// XAML compiler finds this by name, so <c>CellWidthAdjustment="-3%"</c> works in markup.
        /// </summary>
        public static CellSizeAdjustment Parse(string text) =>
            TryParse(text, out var value) ? value : throw new FormatException($"'{text}' is not a cell size adjustment such as -1 or -3%.");

        /// <inheritdoc/>
        public override string ToString() =>
            Amount.ToString(CultureInfo.InvariantCulture) + (IsPercent ? "%" : "");
    }
}
