using Avalonia;
using Avalonia.Fonts.Inter;
using Avalonia.Media;

namespace Iciclecreek.Terminal.Tests;

internal static class RenderingTestHost
{
    internal static readonly FontFamily Inter = new("fonts:Inter#Inter");

    internal static void WithInter(Action<TerminalView> test)
    {
        var collection = new InterFontCollection();
        FontManager.Current.AddFontCollection(collection);
        try
        {
            var view = new TerminalView { Process = "", FontFamily = Inter };
            var window = TerminalHost.Show(view);
            try { test(view); }
            finally { window.Close(); }
        }
        finally { FontManager.Current.RemoveFontCollection(collection.Key); }
    }

    internal static void Select(TerminalView view, int col, int row = 0)
    {
        var selection = view.Terminal.Selection;
        selection.StartSelection(col, row);
        selection.UpdateSelection(col, row);
        selection.EndSelection();
    }

    internal static IEnumerable<(Drawing Item, Matrix Matrix)> Frame(TerminalView view)
    {
        var frame = new DrawingGroup();
        using (var context = frame.Open())
            view.Render(context);
        return Walk(frame, Matrix.Identity);

        static IEnumerable<(Drawing, Matrix)> Walk(DrawingGroup group, Matrix parent)
        {
            var matrix = group.Transform is { } transform ? transform.Value * parent : parent;
            foreach (var child in group.Children)
            {
                if (child is DrawingGroup nested)
                {
                    foreach (var item in Walk(nested, matrix))
                        yield return item;
                }
                else
                    yield return (child, matrix);
            }
        }
    }
}
