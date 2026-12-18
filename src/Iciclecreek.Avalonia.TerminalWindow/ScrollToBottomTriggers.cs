using System;

namespace Iciclecreek.Terminal
{
    /// <summary>Events that return a terminal from scrollback to live output.</summary>
    [Flags]
    public enum ScrollToBottomTriggers
    {
        /// <summary>Stay in scrollback until the user or host returns to the bottom.</summary>
        None = 0,

        /// <summary>Return on typing, including text committed without a key-down event.</summary>
        Keystroke = 1,

        /// <summary>Return on process output or a message written by the view.</summary>
        Output = 2
    }
}
