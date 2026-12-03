using Avalonia.Markup.Xaml;

namespace Iciclecreek.Terminal
{
    /// <summary>The dictionary holding <see cref="TerminalControl"/>'s default <c>ControlTheme</c>.</summary>
    internal class TerminalControlTheme : global::Avalonia.Controls.ResourceDictionary
    {
        public TerminalControlTheme() => AvaloniaXamlLoader.Load(this);
    }
}
