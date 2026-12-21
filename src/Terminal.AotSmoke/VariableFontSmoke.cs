#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Skia;
using Avalonia.Skia.Helpers;
using SkiaSharp;
using Avalonia.Media;
using Iciclecreek.Terminal;

internal static partial class Program
{
    private static async Task<string> CheckVariableFont()
    {
        var view = new TerminalView
        {
            Process = "", SuppressCursor = true, FontSize = 52,
            FontFamily = new FontFamily("avares://Terminal.AotSmoke/Fonts#Roboto"),
            Ligatures = false
        };
        var window = new Window { Width = 320, Height = 150, Content = view };
        try
        {
            window.Show();
            window.UpdateLayout();
            var simple = await Compare("H");
            var decorated = await Compare("\x1b[4mH");
            return $"red pixels (native/light/heavy) simple {simple}, decorated {decorated}";
        }
        finally { window.Close(); }

        async Task<string> Compare(string text)
        {
            view.Terminal.Write("\x1b[0m\r\x1b[38;2;255;0;0m" + text);
            var native = await Paint(null);
            var light = new TerminalFontFace { Variations = [new("wght", 100), new("wdth", 75)] };
            var heavy = new TerminalFontFace { Variations = [new("wght", 900), new("wdth", 100)] };
            var options = new TerminalFontOptions { Regular = light };
            var unregistered = await Paint(options);
            if (!native.SequenceEqual(unregistered))
                throw new Exception("unregistered coordinates changed native pixels");

#if TERMINAL_VARIABLE_FONTS
            options = options with { VariationProvider = AvaloniaFontVariations.Instance };
#endif
            var before = await Paint(options);
            var bold = await Paint(options with { Regular = heavy });
            var after = await Paint(options);
            var reset = await Paint(null);
            if (Ink(native) == 0 || !before.SequenceEqual(after) || !native.SequenceEqual(reset))
                throw new Exception("missing or unstable glyphs after swapping font options");
#if TERMINAL_VARIABLE_FONTS
            if (Ink(before) == 0 || Ink(bold) <= Ink(before) || native.SequenceEqual(before) || native.SequenceEqual(bold))
                throw new Exception("expected two distinct variations and native rendering");
#else
            if (!native.SequenceEqual(before) || !native.SequenceEqual(bold))
                throw new Exception("native pixels changed without a provider");
#endif
            return $"{Ink(native)}/{Ink(before)}/{Ink(bold)}";
        }

        static int Ink(SKColor[] pixels) => pixels.Count(c => c.Red >= 128 && c.Green < 64 && c.Blue < 64);

        async Task<SKColor[]> Paint(TerminalFontOptions? options)
        {
            view.FontOptions = options;
            using var frame = new SKBitmap((int)view.Bounds.Width, (int)view.Bounds.Height);
            using var canvas = new SKCanvas(frame);
            canvas.Clear(SKColors.Black);
            await DrawingContextHelper.RenderAsync(canvas, view);
            return frame.Pixels;
        }
    }
}
