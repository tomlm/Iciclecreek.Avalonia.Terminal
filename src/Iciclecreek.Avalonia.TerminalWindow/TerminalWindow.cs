using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using XTerm;

namespace Iciclecreek.Terminal
{
    /// <summary>
    /// A "native" Window that contains a TerminalControl and automatically handles window events
    /// from the terminal (title changes, window manipulation commands, etc.).
    /// </summary>
    public class TerminalWindow : Window, IDisposable
    {
        private TerminalControl? _terminalControl;
        private bool _restoringFocus;

        public static readonly StyledProperty<IBrush> SelectionBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush>(
                nameof(SelectionBrush),
                defaultValue: new SolidColorBrush(Color.FromArgb(128, 0, 120, 215)));

        /// <inheritdoc cref="TerminalView.CellColorsProperty"/>
        public static readonly StyledProperty<TerminalCellColors> CellColorsProperty =
            TerminalView.CellColorsProperty.AddOwner<TerminalWindow>();

        public static readonly StyledProperty<string> ProcessProperty =
            AvaloniaProperty.Register<TerminalWindow, string>(
                nameof(Process),
                defaultValue: RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "cmd.exe" : "bash");

        public static readonly StyledProperty<IList<string>> ProcessArgsProperty =
            AvaloniaProperty.Register<TerminalWindow, IList<string>>(
                nameof(ProcessArgs),
                defaultValue: Array.Empty<string>());

        public static readonly StyledProperty<string?> StartingDirectoryProperty =
            AvaloniaProperty.Register<TerminalWindow, string?>(
                nameof(StartingDirectory),
                defaultValue: Environment.CurrentDirectory);

        public static readonly DirectProperty<TerminalWindow, string?> CurrentDirectoryProperty =
            AvaloniaProperty.RegisterDirect<TerminalWindow, string?>(
                nameof(CurrentDirectory),
                o => o.CurrentDirectory);

        public static readonly StyledProperty<bool> CloseOnProcessExitProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(CloseOnProcessExit),
                defaultValue: true);

        public static readonly StyledProperty<bool> UpdateTitleFromTerminalProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(UpdateTitleFromTerminal),
                defaultValue: true);


        public static readonly StyledProperty<XTerm.Options.TerminalOptions?> OptionsProperty =
            AvaloniaProperty.Register<TerminalWindow, XTerm.Options.TerminalOptions?>(
                nameof(Options),
                defaultValue: null);

        public static readonly StyledProperty<int> BufferSizeProperty =
            AvaloniaProperty.Register<TerminalWindow, int>(
                nameof(BufferSize),
                defaultValue: 1000);

        /// <inheritdoc cref="TerminalView.DrawBlockGlyphsProperty"/>
        public static readonly StyledProperty<bool> DrawBlockGlyphsProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(nameof(DrawBlockGlyphs), defaultValue: true);

        /// <inheritdoc cref="TerminalView.CellPixelSizeProperty"/>
        public static readonly StyledProperty<PixelSize?> CellPixelSizeProperty =
            AvaloniaProperty.Register<TerminalWindow, PixelSize?>(nameof(CellPixelSize));

        public static readonly StyledProperty<bool> ShowCaretOnClickProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(ShowCaretOnClick),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.ConfigurePtyOptionsProperty"/>
        public static readonly StyledProperty<Action<Porta.Pty.PtyOptions>?> ConfigurePtyOptionsProperty =
            AvaloniaProperty.Register<TerminalWindow, Action<Porta.Pty.PtyOptions>?>(nameof(ConfigurePtyOptions));

        /// <inheritdoc cref="TerminalView.VerbatimCommandLineProperty"/>
        public static readonly StyledProperty<bool> VerbatimCommandLineProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(VerbatimCommandLine),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.UseAsyncIoProperty"/>
        public static readonly StyledProperty<bool> UseAsyncIoProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(UseAsyncIo),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.LaunchBeforeLoadedProperty"/>
        public static readonly StyledProperty<bool> LaunchBeforeLoadedProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(LaunchBeforeLoaded),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.EnvironmentVariablesProperty"/>
        public static readonly StyledProperty<IDictionary<string, string>?> EnvironmentVariablesProperty =
            AvaloniaProperty.Register<TerminalWindow, IDictionary<string, string>?>(
                nameof(EnvironmentVariables),
                defaultValue: null);

        /// <inheritdoc cref="TerminalView.InheritEnvironmentProperty"/>
        public static readonly StyledProperty<bool> InheritEnvironmentProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(InheritEnvironment),
                defaultValue: true);

        public static readonly StyledProperty<TextDecorationLocation?> TextDecorationsProperty =
            AvaloniaProperty.Register<TerminalWindow, TextDecorationLocation?>(
                nameof(TextDecorations),
                defaultValue: null);

        /// <inheritdoc cref="TerminalView.FontOptionsProperty"/>
        public static readonly StyledProperty<TerminalFontOptions?> FontOptionsProperty =
            TerminalView.FontOptionsProperty.AddOwner<TerminalWindow>();

        /// <inheritdoc cref="TerminalView.LigaturesProperty"/>
        public static readonly StyledProperty<bool> LigaturesProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(Ligatures),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.CellWidthAdjustmentProperty"/>
        public static readonly StyledProperty<CellSizeAdjustment> CellWidthAdjustmentProperty =
            AvaloniaProperty.Register<TerminalWindow, CellSizeAdjustment>(
                nameof(CellWidthAdjustment),
                defaultValue: CellSizeAdjustment.None);

        /// <inheritdoc cref="TerminalView.CellHeightAdjustmentProperty"/>
        public static readonly StyledProperty<CellSizeAdjustment> CellHeightAdjustmentProperty =
            AvaloniaProperty.Register<TerminalWindow, CellSizeAdjustment>(
                nameof(CellHeightAdjustment),
                defaultValue: CellSizeAdjustment.None);

        /// <inheritdoc cref="TerminalView.DrawingMetricsProperty"/>
        public static readonly StyledProperty<TerminalDrawingMetrics> DrawingMetricsProperty =
            TerminalView.DrawingMetricsProperty.AddOwner<TerminalWindow>();

        /// <inheritdoc cref="TerminalView.HollowBlockCursorProperty"/>
        public static readonly StyledProperty<bool> HollowBlockCursorProperty =
            TerminalView.HollowBlockCursorProperty.AddOwner<TerminalWindow>();

        /// <inheritdoc cref="TerminalView.FaintOpacityProperty"/>
        public static readonly StyledProperty<double> FaintOpacityProperty =
            AvaloniaProperty.Register<TerminalWindow, double>(
                nameof(FaintOpacity),
                defaultValue: global::Iciclecreek.Avalonia.Terminal.BufferCellExtensions.DefaultFaintOpacity,
                coerce: (_, value) => global::Iciclecreek.Avalonia.Terminal.BufferCellExtensions.CoerceFaintOpacity(value));

        /// <inheritdoc cref="TerminalView.ConvertEolProperty"/>
        public static readonly StyledProperty<bool> ConvertEolProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(ConvertEol),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.AllowWindowOpsProperty"/>
        public static readonly StyledProperty<bool> AllowWindowOpsProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(AllowWindowOps),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.UseSkiaRendererProperty"/>
        public static readonly StyledProperty<bool> UseSkiaRendererProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                "UseSkiaRenderer",
                defaultValue: false);

        public static readonly StyledProperty<Color> CursorColorProperty =
            AvaloniaProperty.Register<TerminalWindow, Color>(
                nameof(CursorColor),
                defaultValue: Colors.White);

        /// <inheritdoc cref="TerminalView.BoldColorProperty"/>
        public static readonly StyledProperty<Color?> BoldColorProperty =
            AvaloniaProperty.Register<TerminalWindow, Color?>(
                nameof(BoldColor),
                defaultValue: null);

        public static readonly StyledProperty<XTerm.Common.CursorStyle> CursorStyleProperty =
            AvaloniaProperty.Register<TerminalWindow, XTerm.Common.CursorStyle>(
                nameof(CursorStyle),
                defaultValue: XTerm.Common.CursorStyle.Bar);

        public static readonly StyledProperty<bool> CursorBlinkProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(CursorBlink),
                defaultValue: true);

        public static readonly StyledProperty<int> CursorBlinkRateProperty =
            AvaloniaProperty.Register<TerminalWindow, int>(
                nameof(CursorBlinkRate),
                defaultValue: 530);

        /// <inheritdoc cref="TerminalView.ShellReady"/>
        public event EventHandler? ShellReady;

        public event EventHandler<ProcessExitedEventArgs>? ProcessExited;

        /// <inheritdoc cref="TerminalView.WritingMessage"/>
        public event EventHandler<TerminalMessageEventArgs>? WritingMessage;

        /// <inheritdoc cref="TerminalView.OutputReceived"/>
        public event EventHandler<OutputReceivedEventArgs>? OutputReceived;

        /// <inheritdoc cref="TerminalView.InputSent"/>
        public event EventHandler<string>? InputSent
        {
            add { EnsureTerminalControl(); if (_terminalControl != null) _terminalControl.InputSent += value; }
            remove { if (_terminalControl != null) _terminalControl.InputSent -= value; }
        }

        /// <inheritdoc cref="TerminalView.UrlClicked"/>
        public event EventHandler<UrlClickedEventArgs>? UrlClicked;

        /// <inheritdoc cref="TerminalView.HoveredLinkChanged"/>
        public event EventHandler<HoveredLinkChangedEventArgs>? HoveredLinkChanged;

        /// <inheritdoc cref="TerminalView.PasteRequested"/>
        public event EventHandler<PasteRequestedEventArgs>? PasteRequested;

        /// <inheritdoc cref="TerminalView.ClipboardFailed"/>
        public event EventHandler<ClipboardFailedEventArgs>? ClipboardFailed;

        /// <inheritdoc cref="TerminalView.NotificationRequested"/>
        public event EventHandler<TerminalNotificationEventArgs> NotificationRequested
        {
            add => AddHandler(TerminalView.NotificationRequestedEvent, value);
            remove => RemoveHandler(TerminalView.NotificationRequestedEvent, value);
        }

        /// <inheritdoc cref="TerminalView.AttentionRequested"/>
        public event EventHandler<TerminalAttentionEventArgs> AttentionRequested
        {
            add => AddHandler(TerminalView.AttentionRequestedEvent, value);
            remove => RemoveHandler(TerminalView.AttentionRequestedEvent, value);
        }



        /// <summary>
        /// Gets or sets the selection brush for the terminal.
        /// </summary>
        public IBrush SelectionBrush
        {
            get => GetValue(SelectionBrushProperty);
            set => SetValue(SelectionBrushProperty, value);
        }

        /// <inheritdoc cref="CellColorsProperty"/>
        public TerminalCellColors CellColors
        {
            get => GetValue(CellColorsProperty);
            set => SetValue(CellColorsProperty, value);
        }

        /// <summary>
        /// Gets or sets the process to launch in the terminal.
        /// </summary>
        public string Process
        {
            get => GetValue(ProcessProperty);
            set => SetValue(ProcessProperty, value);
        }

        /// <summary>
        /// Gets or sets the arguments for the process.
        /// </summary>
        public IList<string> ProcessArgs
        {
            get => GetValue(ProcessArgsProperty);
            set => SetValue(ProcessArgsProperty, value);
        }

        /// <summary>
        /// Gets or sets the initial working directory for the terminal process.
        /// </summary>
        public string? StartingDirectory
        {
            get => GetValue(StartingDirectoryProperty);
            set => SetValue(StartingDirectoryProperty, value);
        }

        /// <summary>
        /// Gets the current working directory reported by the terminal session.
        /// </summary>
        public string? CurrentDirectory => _terminalControl?.CurrentDirectory;

        /// <summary>
        /// Gets or sets the terminal scrollback buffer size in lines.
        /// </summary>
        public int BufferSize
        {
            get => GetValue(BufferSizeProperty);
            set => SetValue(BufferSizeProperty, value);
        }

        /// <inheritdoc cref="TerminalView.DrawBlockGlyphsProperty"/>
        public bool DrawBlockGlyphs
        {
            get => GetValue(DrawBlockGlyphsProperty);
            set => SetValue(DrawBlockGlyphsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CellPixelSizeProperty"/>
        public PixelSize? CellPixelSize
        {
            get => GetValue(CellPixelSizeProperty);
            set => SetValue(CellPixelSizeProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ShowCaretOnClickProperty"/>
        public bool ShowCaretOnClick
        {
            get => GetValue(ShowCaretOnClickProperty);
            set => SetValue(ShowCaretOnClickProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ShortcutModeProperty"/>
        public static readonly StyledProperty<ShortcutMode> ShortcutModeProperty =
            AvaloniaProperty.Register<TerminalWindow, ShortcutMode>(
                nameof(ShortcutMode),
                defaultValue: ShortcutMode.Terminal);

        /// <inheritdoc cref="ShortcutModeProperty"/>
        public ShortcutMode ShortcutMode
        {
            get => GetValue(ShortcutModeProperty);
            set => SetValue(ShortcutModeProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ClearSelectionOnTypingProperty"/>
        public static readonly StyledProperty<bool> ClearSelectionOnTypingProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(ClearSelectionOnTyping),
                defaultValue: true);

        /// <inheritdoc cref="TerminalView.ClearSelectionOnTypingProperty"/>
        public bool ClearSelectionOnTyping
        {
            get => GetValue(ClearSelectionOnTypingProperty);
            set => SetValue(ClearSelectionOnTypingProperty, value);
        }

        /// <inheritdoc cref="TerminalView.IsReadOnlyProperty"/>
        public static readonly StyledProperty<bool> IsReadOnlyProperty =
            TerminalView.IsReadOnlyProperty.AddOwner<TerminalWindow>();

        /// <inheritdoc cref="IsReadOnlyProperty"/>
        public bool IsReadOnly
        {
            get => GetValue(IsReadOnlyProperty);
            set => SetValue(IsReadOnlyProperty, value);
        }

        /// <inheritdoc cref="TerminalView.KeyPreprocessorProperty"/>
        public static readonly StyledProperty<Func<TerminalKey, TerminalKey?>?> KeyPreprocessorProperty =
            AvaloniaProperty.Register<TerminalWindow, Func<TerminalKey, TerminalKey?>?>(nameof(KeyPreprocessor));

        /// <inheritdoc cref="KeyPreprocessorProperty"/>
        public Func<TerminalKey, TerminalKey?>? KeyPreprocessor
        {
            get => GetValue(KeyPreprocessorProperty);
            set => SetValue(KeyPreprocessorProperty, value);
        }

        /// <inheritdoc cref="TerminalView.PointerOptionsProperty"/>
        public static readonly StyledProperty<TerminalPointerOptions> PointerOptionsProperty =
            AvaloniaProperty.Register<TerminalWindow, TerminalPointerOptions>(
                nameof(PointerOptions), new TerminalPointerOptions(), validate: value => value != null);

        /// <inheritdoc cref="TerminalView.PointerOptionsProperty"/>
        public TerminalPointerOptions PointerOptions
        {
            get => GetValue(PointerOptionsProperty);
            set => SetValue(PointerOptionsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.LinkClickModifiersProperty"/>
        public static readonly StyledProperty<KeyModifiers> LinkClickModifiersProperty =
            AvaloniaProperty.Register<TerminalWindow, KeyModifiers>(
                nameof(LinkClickModifiers),
                defaultValue: KeyModifiers.Control);

        /// <inheritdoc cref="TerminalView.LinkClickModifiersProperty"/>
        public KeyModifiers LinkClickModifiers
        {
            get => GetValue(LinkClickModifiersProperty);
            set => SetValue(LinkClickModifiersProperty, value);
        }

        /// <inheritdoc cref="TerminalView.LinkHighlightRequiresModifierProperty"/>
        public static readonly StyledProperty<bool> LinkHighlightRequiresModifierProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(LinkHighlightRequiresModifier),
                defaultValue: false);

        /// <inheritdoc cref="TerminalView.LinkHighlightRequiresModifierProperty"/>
        public bool LinkHighlightRequiresModifier
        {
            get => GetValue(LinkHighlightRequiresModifierProperty);
            set => SetValue(LinkHighlightRequiresModifierProperty, value);
        }

        /// <inheritdoc cref="TerminalView.DetectUrlsProperty"/>
        public static readonly StyledProperty<bool> DetectUrlsProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(DetectUrls),
                defaultValue: true);

        /// <inheritdoc cref="TerminalView.DetectUrlsProperty"/>
        public bool DetectUrls
        {
            get => GetValue(DetectUrlsProperty);
            set => SetValue(DetectUrlsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.DetectDeclaredLinksProperty"/>
        public static readonly StyledProperty<bool> DetectDeclaredLinksProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(DetectDeclaredLinks),
                defaultValue: true);

        /// <inheritdoc cref="TerminalView.DetectDeclaredLinksProperty"/>
        public bool DetectDeclaredLinks
        {
            get => GetValue(DetectDeclaredLinksProperty);
            set => SetValue(DetectDeclaredLinksProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CutAsync"/>
        public Task<bool> CutAsync() => _terminalControl?.CutAsync() ?? Task.FromResult(false);

        /// <inheritdoc cref="TerminalView.SuppressCursorProperty"/>
        /// <remarks>
        /// Styled and template-bound to the inner TerminalControl rather than forwarded onto the inner view: a
        /// forwarder drops any value assigned before the template runs, which is the normal timing for XAML
        /// attributes and object initialisers.
        /// </remarks>
        public static readonly StyledProperty<bool> SuppressCursorProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(SuppressCursor),
                defaultValue: false);

        /// <inheritdoc cref="SuppressCursorProperty"/>
        public bool SuppressCursor
        {
            get => GetValue(SuppressCursorProperty);
            set => SetValue(SuppressCursorProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CharWidth"/>
        public double CharWidth => _terminalControl?.CharWidth ?? 0;

        /// <inheritdoc cref="TerminalView.CharHeight"/>
        public double CharHeight => _terminalControl?.CharHeight ?? 0;

        /// <inheritdoc cref="TerminalView.CurrentLineText"/>
        public string CurrentLineText => _terminalControl?.CurrentLineText ?? string.Empty;

        /// <inheritdoc cref="TerminalView.ClearScreen"/>
        public void ClearScreen() => _terminalControl?.ClearScreen();

        /// <inheritdoc cref="TerminalView.ClearAboveCursor"/>
        public void ClearAboveCursor() => _terminalControl?.ClearAboveCursor();

        /// <inheritdoc cref="TerminalView.ResetEmulator"/>
        public void ResetEmulator() => _terminalControl?.ResetEmulator();

        /// <inheritdoc cref="TerminalView.CaptureSnapshot"/>
        public TerminalSnapshot? CaptureSnapshot(TerminalSnapshotScope scope = TerminalSnapshotScope.Viewport)
            => _terminalControl?.CaptureSnapshot(scope);

        /// <inheritdoc cref="TerminalView.TryReadTerminal"/>
        public bool TryReadTerminal<T>(Func<XTerm.Terminal, T> read, [MaybeNullWhen(false)] out T result)
        {
            VerifyAccess();
            if (_terminalControl is { } control)
                return control.TryReadTerminal(read, out result);
            ArgumentNullException.ThrowIfNull(read);
            result = default;
            return false;
        }

        // ---- shell integration, forwarded so a host never has to reach for the inner view ------

        /// <inheritdoc cref="TerminalView.GutterWidthProperty"/>
        public static readonly StyledProperty<double> GutterWidthProperty =
            AvaloniaProperty.Register<TerminalWindow, double>(nameof(GutterWidth), 0.0);

        /// <inheritdoc cref="TerminalView.GutterWidth"/>
        public double GutterWidth
        {
            get => GetValue(GutterWidthProperty);
            set => SetValue(GutterWidthProperty, value);
        }

        /// <inheritdoc cref="TerminalView.GutterPromptBrushProperty"/>
        public static readonly StyledProperty<IBrush?> GutterPromptBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush?>(nameof(GutterPromptBrush));

        /// <inheritdoc cref="TerminalView.GutterPromptBrush"/>
        public IBrush? GutterPromptBrush
        {
            get => GetValue(GutterPromptBrushProperty);
            set => SetValue(GutterPromptBrushProperty, value);
        }

        /// <inheritdoc cref="TerminalView.GutterSuccessBrushProperty"/>
        public static readonly StyledProperty<IBrush?> GutterSuccessBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush?>(nameof(GutterSuccessBrush));

        /// <inheritdoc cref="TerminalView.GutterSuccessBrush"/>
        public IBrush? GutterSuccessBrush
        {
            get => GetValue(GutterSuccessBrushProperty);
            set => SetValue(GutterSuccessBrushProperty, value);
        }

        /// <inheritdoc cref="TerminalView.GutterFailureBrushProperty"/>
        public static readonly StyledProperty<IBrush?> GutterFailureBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush?>(nameof(GutterFailureBrush));

        /// <inheritdoc cref="TerminalView.GutterFailureBrush"/>
        public IBrush? GutterFailureBrush
        {
            get => GetValue(GutterFailureBrushProperty);
            set => SetValue(GutterFailureBrushProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ScrollToPreviousPrompt"/>
        public bool ScrollToPreviousPrompt() => _terminalControl?.ScrollToPreviousPrompt() ?? false;

        /// <inheritdoc cref="TerminalView.ScrollToNextPrompt"/>
        public bool ScrollToNextPrompt() => _terminalControl?.ScrollToNextPrompt() ?? false;

        /// <inheritdoc cref="TerminalView.SelectCommandOutput"/>
        public bool SelectCommandOutput(int bufferRow) => _terminalControl?.SelectCommandOutput(bufferRow) ?? false;

        /// <inheritdoc cref="TerminalView.VisibleMarks"/>
        public IReadOnlyList<TerminalView.VisibleMark> VisibleMarks
            => _terminalControl?.VisibleMarks ?? Array.Empty<TerminalView.VisibleMark>();

        // ---- scrollback search, forwarded so a host never reaches for the inner view -----------

        /// <inheritdoc cref="TerminalView.SearchHighlightBrushProperty"/>
        public static readonly StyledProperty<IBrush> SearchHighlightBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush>(
                nameof(SearchHighlightBrush),
                defaultValue: new SolidColorBrush(Color.FromArgb(90, 240, 180, 41)));

        /// <inheritdoc cref="TerminalView.SearchHighlightBrush"/>
        public IBrush SearchHighlightBrush
        {
            get => GetValue(SearchHighlightBrushProperty);
            set => SetValue(SearchHighlightBrushProperty, value);
        }

        /// <inheritdoc cref="TerminalView.SearchCurrentBrushProperty"/>
        public static readonly StyledProperty<IBrush> SearchCurrentBrushProperty =
            AvaloniaProperty.Register<TerminalWindow, IBrush>(
                nameof(SearchCurrentBrush),
                defaultValue: new SolidColorBrush(Color.FromArgb(160, 240, 180, 41)));

        /// <inheritdoc cref="TerminalView.SearchCurrentBrush"/>
        public IBrush SearchCurrentBrush
        {
            get => GetValue(SearchCurrentBrushProperty);
            set => SetValue(SearchCurrentBrushProperty, value);
        }

        /// <inheritdoc cref="TerminalView.FindInBuffer"/>
        public int FindInBuffer(string needle, XTerm.Search.SearchOptions options = default)
            => _terminalControl?.FindInBuffer(needle, options) ?? 0;

        /// <inheritdoc cref="TerminalView.FindInBufferAsync"/>
        public Task<int> FindInBufferAsync(string needle, XTerm.Search.SearchOptions options = default,
                                           CancellationToken cancellationToken = default)
            => _terminalControl?.FindInBufferAsync(needle, options, cancellationToken) ?? Task.FromResult(0);

        /// <inheritdoc cref="TerminalView.FindNext"/>
        public bool FindNext() => _terminalControl?.FindNext() ?? false;

        /// <inheritdoc cref="TerminalView.FindPrevious"/>
        public bool FindPrevious() => _terminalControl?.FindPrevious() ?? false;

        /// <inheritdoc cref="TerminalView.ClearSearch"/>
        public void ClearSearch() => _terminalControl?.ClearSearch();

        /// <inheritdoc cref="TerminalView.SearchHitCount"/>
        public int SearchHitCount => _terminalControl?.SearchHitCount ?? 0;

        /// <inheritdoc cref="TerminalView.SearchCurrentIndex"/>
        public int SearchCurrentIndex => _terminalControl?.SearchCurrentIndex ?? -1;

        /// <inheritdoc cref="TerminalView.SearchTruncated"/>
        public bool SearchTruncated => _terminalControl?.SearchTruncated ?? false;


        /// <inheritdoc cref="TerminalView.Refresh"/>
        public void Refresh() => _terminalControl?.Refresh();

        /// <inheritdoc cref="TerminalView.OutputReceivedOnReadTaskProperty"/>
        public static readonly StyledProperty<bool> OutputReceivedOnReadTaskProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(OutputReceivedOnReadTask),
                defaultValue: false);

        /// <inheritdoc cref="OutputReceivedOnReadTaskProperty"/>
        public bool OutputReceivedOnReadTask
        {
            get => GetValue(OutputReceivedOnReadTaskProperty);
            set => SetValue(OutputReceivedOnReadTaskProperty, value);
        }

        /// <inheritdoc cref="TerminalView.AutoScrollToBottomProperty"/>
        public static readonly StyledProperty<bool> AutoScrollToBottomProperty =
            AvaloniaProperty.Register<TerminalWindow, bool>(
                nameof(AutoScrollToBottom),
                defaultValue: true);

        /// <inheritdoc cref="AutoScrollToBottomProperty"/>
        public bool AutoScrollToBottom
        {
            get => GetValue(AutoScrollToBottomProperty);
            set => SetValue(AutoScrollToBottomProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ScrollToBottomTriggersProperty"/>
        public static readonly StyledProperty<ScrollToBottomTriggers> ScrollToBottomTriggersProperty =
            AvaloniaProperty.Register<TerminalWindow, ScrollToBottomTriggers>(
                nameof(ScrollToBottomTriggers), defaultValue: ScrollToBottomTriggers.Keystroke);

        /// <inheritdoc cref="ScrollToBottomTriggersProperty"/>
        public ScrollToBottomTriggers ScrollToBottomTriggers
        {
            get => GetValue(ScrollToBottomTriggersProperty);
            set => SetValue(ScrollToBottomTriggersProperty, value);
        }

        /// <inheritdoc cref="TerminalView.IsFollowingTail"/>
        public bool IsFollowingTail => _terminalControl?.IsFollowingTail ?? true;

        /// <inheritdoc cref="TerminalView.FollowTail"/>
        public void FollowTail() => _terminalControl?.FollowTail();

        /// <inheritdoc cref="TerminalView.ConfigurePtyOptionsProperty"/>
        public Action<Porta.Pty.PtyOptions>? ConfigurePtyOptions
        {
            get => GetValue(ConfigurePtyOptionsProperty);
            set => SetValue(ConfigurePtyOptionsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.VerbatimCommandLineProperty"/>
        public bool VerbatimCommandLine
        {
            get => GetValue(VerbatimCommandLineProperty);
            set => SetValue(VerbatimCommandLineProperty, value);
        }

        /// <inheritdoc cref="TerminalView.UseAsyncIoProperty"/>
        public bool UseAsyncIo
        {
            get => GetValue(UseAsyncIoProperty);
            set => SetValue(UseAsyncIoProperty, value);
        }

        /// <inheritdoc cref="TerminalView.LaunchBeforeLoadedProperty"/>
        public bool LaunchBeforeLoaded
        {
            get => GetValue(LaunchBeforeLoadedProperty);
            set => SetValue(LaunchBeforeLoadedProperty, value);
        }

        /// <inheritdoc cref="TerminalView.EnvironmentVariablesProperty"/>
        public IDictionary<string, string>? EnvironmentVariables
        {
            get => GetValue(EnvironmentVariablesProperty);
            set => SetValue(EnvironmentVariablesProperty, value);
        }

        /// <inheritdoc cref="TerminalView.InheritEnvironmentProperty"/>
        public bool InheritEnvironment
        {
            get => GetValue(InheritEnvironmentProperty);
            set => SetValue(InheritEnvironmentProperty, value);
        }

        /// <summary>
        /// Gets the underlying <see cref="XTerm.Terminal"/> instance.
        /// </summary>
        public XTerm.Terminal Terminal => _terminalControl!.Terminal;

        /// <summary>
        /// Waits for the terminal process to exit, with a timeout in milliseconds.
        /// </summary>
        /// <param name="ms">The maximum amount of time to wait, in milliseconds.</param>
        public void WaitForExit(int ms) => _terminalControl!.WaitForExit(ms);

        /// <summary>
        /// Terminates the running terminal process.
        /// </summary>
        public void Kill() => _terminalControl!.Kill();

        /// <inheritdoc cref="TerminalView.SendInputAsync"/>
        public Task SendInputAsync(string text, CancellationToken cancellationToken = default)
            => _terminalControl?.SendInputAsync(text, cancellationToken) ?? Task.CompletedTask;

        /// <inheritdoc cref="TerminalControl.TextDecorations"/>
        public TextDecorationLocation? TextDecorations
        {
            get => GetValue(TextDecorationsProperty);
            set => SetValue(TextDecorationsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CursorColorProperty"/>
        public Color CursorColor
        {
            get => GetValue(CursorColorProperty);
            set => SetValue(CursorColorProperty, value);
        }

        /// <inheritdoc cref="TerminalView.BoldColorProperty"/>
        public Color? BoldColor
        {
            get => GetValue(BoldColorProperty);
            set => SetValue(BoldColorProperty, value);
        }

        /// <inheritdoc cref="TerminalView.FontOptionsProperty"/>
        public TerminalFontOptions? FontOptions
        {
            get => GetValue(FontOptionsProperty);
            set => SetValue(FontOptionsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.LigaturesProperty"/>
        public bool Ligatures
        {
            get => GetValue(LigaturesProperty);
            set => SetValue(LigaturesProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CellWidthAdjustmentProperty"/>
        public CellSizeAdjustment CellWidthAdjustment
        {
            get => GetValue(CellWidthAdjustmentProperty);
            set => SetValue(CellWidthAdjustmentProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CellHeightAdjustmentProperty"/>
        public CellSizeAdjustment CellHeightAdjustment
        {
            get => GetValue(CellHeightAdjustmentProperty);
            set => SetValue(CellHeightAdjustmentProperty, value);
        }

        /// <inheritdoc cref="TerminalView.DrawingMetricsProperty"/>
        public TerminalDrawingMetrics DrawingMetrics
        {
            get => GetValue(DrawingMetricsProperty);
            set => SetValue(DrawingMetricsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.HollowBlockCursorProperty"/>
        public bool HollowBlockCursor
        {
            get => GetValue(HollowBlockCursorProperty);
            set => SetValue(HollowBlockCursorProperty, value);
        }

        /// <inheritdoc cref="TerminalView.FaintOpacityProperty"/>
        public double FaintOpacity
        {
            get => GetValue(FaintOpacityProperty);
            set => SetValue(FaintOpacityProperty, value);
        }

        /// <inheritdoc cref="TerminalView.ConvertEolProperty"/>
        public bool ConvertEol
        {
            get => GetValue(ConvertEolProperty);
            set => SetValue(ConvertEolProperty, value);
        }

        /// <inheritdoc cref="TerminalView.AllowWindowOpsProperty"/>
        public bool AllowWindowOps
        {
            get => GetValue(AllowWindowOpsProperty);
            set => SetValue(AllowWindowOpsProperty, value);
        }

        /// <inheritdoc cref="TerminalView.UseSkiaRendererProperty"/>
        [Obsolete("Has no effect. Text is drawn by the classic path and pictures by a Skia picture layer wherever Skia is available.")]
        public bool UseSkiaRenderer
        {
            get => GetValue(UseSkiaRendererProperty);
            set => SetValue(UseSkiaRendererProperty, value);
        }

        public XTerm.Common.CursorStyle CursorStyle
        {
            get => GetValue(CursorStyleProperty);
            set => SetValue(CursorStyleProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CursorBlinkProperty"/>
        public bool CursorBlink
        {
            get => GetValue(CursorBlinkProperty);
            set => SetValue(CursorBlinkProperty, value);
        }

        /// <inheritdoc cref="TerminalView.CursorBlinkRateProperty"/>
        public int CursorBlinkRate
        {
            get => GetValue(CursorBlinkRateProperty);
            set => SetValue(CursorBlinkRateProperty, value);
        }

        /// <inheritdoc cref="TerminalControl.ViewportY"/>
        public int ViewportY
        {
            get => _terminalControl?.ViewportY ?? 0;
            set { if (_terminalControl != null) _terminalControl.ViewportY = value; }
        }

        /// <inheritdoc cref="TerminalView.MaxScrollback"/>
        public int MaxScrollback => _terminalControl?.MaxScrollback ?? 0;

        /// <inheritdoc cref="TerminalView.ScrollPageUp"/>
        public void ScrollPageUp() => _terminalControl?.ScrollPageUp();

        /// <inheritdoc cref="TerminalView.ScrollPageDown"/>
        public void ScrollPageDown() => _terminalControl?.ScrollPageDown();

        /// <inheritdoc cref="TerminalView.ScrollToTop"/>
        public void ScrollToTop() => _terminalControl?.ScrollToTop();

        /// <inheritdoc cref="TerminalView.ScrollToBottom"/>
        public void ScrollToBottom() => _terminalControl?.ScrollToBottom();

        /// <inheritdoc cref="TerminalControl.Zoom"/>
        public double Zoom
        {
            get => _terminalControl?.Zoom ?? 1.0;
            set { if (_terminalControl != null) _terminalControl.Zoom = value; }
        }

        /// <inheritdoc cref="TerminalView.ZoomIn"/>
        public void ZoomIn() => _terminalControl?.ZoomIn();

        /// <inheritdoc cref="TerminalView.ZoomOut"/>
        public void ZoomOut() => _terminalControl?.ZoomOut();

        /// <inheritdoc cref="TerminalView.ResetZoom"/>
        public void ResetZoom() => _terminalControl?.ResetZoom();

        /// <inheritdoc cref="TerminalView.SelectInputAsync"/>
        public Task<bool> SelectInputAsync() => _terminalControl?.SelectInputAsync() ?? Task.FromResult(false);

        /// <inheritdoc cref="TerminalControl.ViewportLines"/>
        public int ViewportLines => _terminalControl?.ViewportLines ?? 0;

        /// <inheritdoc cref="TerminalControl.IsAlternateBuffer"/>
        public bool IsAlternateBuffer => _terminalControl?.IsAlternateBuffer ?? false;

        /// <inheritdoc cref="TerminalControl.CopyAsync"/>
        public Task<bool> CopyAsync() => _terminalControl?.CopyAsync() ?? Task.FromResult(false);

        /// <inheritdoc cref="TerminalControl.PasteAsync"/>
        public Task PasteAsync() => _terminalControl?.PasteAsync() ?? Task.CompletedTask;

        /// <inheritdoc cref="TerminalView.SetNextLaunchInput"/>
        public void SetNextLaunchInput(ReadOnlySpan<byte> bytes) => EnsureTerminalControl().SetNextLaunchInput(bytes);

        /// <inheritdoc cref="TerminalView.AttachConnection"/>
        public void AttachConnection(Porta.Pty.IPtyConnection connection)
        {
            EnsureTerminalControl();
            _terminalControl!.AttachConnection(connection);
        }

        /// <inheritdoc cref="TerminalView.DetachConnection"/>
        public Porta.Pty.IPtyConnection? DetachConnection() => _terminalControl?.DetachConnection();

        /// <inheritdoc cref="TerminalView.IsLive"/>
        public bool IsLive => _terminalControl?.IsLive ?? false;

        /// <inheritdoc cref="TerminalView.HoveredLink"/>
        public TerminalLink? HoveredLink => _terminalControl?.HoveredLink;

        /// <inheritdoc cref="TerminalView.SessionId"/>
        public long SessionId => _terminalControl?.SessionId ?? 0;

        /// <inheritdoc cref="TerminalControl.BeginReparent"/>
        public void BeginReparent() => _terminalControl?.BeginReparent();

        /// <inheritdoc cref="TerminalControl.EndReparent"/>
        public void EndReparent() => _terminalControl?.EndReparent();

        /// <summary>
        /// Gets the exit code of the launched process after it has terminated.
        /// </summary>
        public int ExitCode => _terminalControl!.ExitCode;

        /// <summary>
        /// Gets the operating system process identifier of the launched terminal process.
        /// </summary>
        public int Pid => _terminalControl!.Pid;


        /// <summary>
        /// Gets or sets whether the window should close when the process exits.
        /// </summary>
        public bool CloseOnProcessExit
        {
            get => GetValue(CloseOnProcessExitProperty);
            set => SetValue(CloseOnProcessExitProperty, value);
        }

        /// <summary>
        /// Gets or sets whether the window title should be updated from terminal escape sequences.
        /// </summary>
        public bool UpdateTitleFromTerminal
        {
            get => GetValue(UpdateTitleFromTerminalProperty);
            set => SetValue(UpdateTitleFromTerminalProperty, value);
        }


        /// <summary>
        /// Gets or sets the terminal options.
        /// </summary>
        public XTerm.Options.TerminalOptions? Options
        {
            get => GetValue(OptionsProperty);
            set => SetValue(OptionsProperty, value);
        }

        static TerminalWindow()
        {
            BackgroundProperty.OverrideDefaultValue<TerminalWindow>(Brushes.Black);
            ForegroundProperty.OverrideDefaultValue<TerminalWindow>(Brushes.White);

            // Without this a bare TerminalWindow renders the shell in the proportional system UI font. The
            // demo only looked right because its App.axaml styles ManagedTerminalWindow specifically —
            // TerminalWindow matched no selector and fell through to the UI font.
            FontFamilyProperty.OverrideDefaultValue<TerminalWindow>(TerminalView.DefaultFontFamily);
        }

        public TerminalWindow()
        {
            // Content is built here rather than in OnInitialized. A control assigned to Content during
            // OnInitialized never gets styled: its Template stays null, so TerminalControl's template is
            // never applied, PART_TerminalView is never created, and the window shows nothing at all.
            // Building it in the constructor puts it in place before initialisation, which is the same
            // position it would occupy had a caller assigned Content themselves.
            EnsureTerminalControl();

            // Set focus to terminal when window opens or is activated
            Opened += OnOpened;
            Activated += OnActivated;
            Deactivated += OnDeactivated;
        }

        /// <summary>
        /// Turn on the terminal capabilities whose commands this window handles.
        /// </summary>
        /// <remarks>
        /// Without these flags the emulator never emits the sequences at all, so the eleven handlers wired in
        /// <see cref="EnsureTerminalControl"/> are unreachable and every window-manipulation command silently
        /// does nothing.
        ///
        /// <para>Applied to whatever <see cref="Options"/> currently is, every time it changes, rather than
        /// once during construction. A caller's object initializer runs after this constructor, so a
        /// one-shot configuration would be applied to an object the caller then replaces — which is precisely
        /// how the flags came to be lost before.</para>
        /// </remarks>
        private static void EnableWindowCommands(XTerm.Options.TerminalOptions options)
        {
            var windowOptions = options.WindowOptions;
            windowOptions.GetWinPosition = true;
            windowOptions.GetWinSizePixels = true;
            windowOptions.GetWinSizeChars = true;
            windowOptions.GetScreenSizePixels = true;
            windowOptions.GetCellSizePixels = true;
            windowOptions.GetIconTitle = true;
            windowOptions.GetWinTitle = true;
            windowOptions.GetWinState = true;
            windowOptions.SetWinPosition = true;
            windowOptions.SetWinSizePixels = true;
            windowOptions.SetWinSizeChars = true;
            windowOptions.RaiseWin = true;
            windowOptions.LowerWin = true;
            windowOptions.RefreshWin = true;
            windowOptions.RestoreWin = true;
            windowOptions.MaximizeWin = true;
            windowOptions.MinimizeWin = true;
            windowOptions.FullscreenWin = true;
        }

        /// <returns>
        /// The control, so a caller can use it without re-reading the field. The name promises it exists on
        /// exit; handing it back is what lets the compiler agree, rather than every call site either testing
        /// for a null that cannot happen or dereferencing one it cannot rule out.
        /// </returns>
        private TerminalControl EnsureTerminalControl()
        {
            if (_terminalControl != null)
                return _terminalControl;

            _terminalControl = new TerminalControl();

            // Set as a LOCAL value, not a default. A default loses to inheritance, and the application theme
            // puts a proportional font (FluentTheme uses Inter) on every window — which then flows down into
            // the terminal and breaks the cell grid. A local value outranks that. A host assigning FontFamily
            // themselves still wins, because their assignment happens after this constructor. The trade is
            // that a Style targeting TerminalWindow will NOT win, since a local value outranks a style
            // setter — set the property directly to choose a different font.
            FontFamily = TerminalView.DefaultFontFamily;

            // Keep the window-command flags on whatever Options ends up being. Setting Content below attaches
            // this window and triggers initialisation DURING construction, which is earlier than a caller's
            // object initializer — so configuring once here would decorate an object they are about to
            // replace. Observing the property instead means the flags follow the value.
            Options ??= new XTerm.Options.TerminalOptions();
            this.GetObservable(OptionsProperty).Subscribe(
                new global::Avalonia.Reactive.AnonymousObserver<XTerm.Options.TerminalOptions?>(options =>
                {
                    if (options != null)
                        EnableWindowCommands(options);
                }));

            // Clicking the native title bar/chrome can steal keyboard focus away from the content
            // (especially on Linux). Restore focus on any pointer press within the window.
            // Use Bubble so we don't interfere with the system caption buttons (close/maximize/minimize).
            AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Bubble);

            // Subscribe to terminal events.
            _terminalControl.ProcessExited += OnTerminalControlProcessExited;
            _terminalControl.WritingMessage += OnTerminalControlWritingMessage;
            _terminalControl.ShellReady += OnTerminalControlShellReady;
            _terminalControl.OutputReceived += OnTerminalControlOutputReceived;
            _terminalControl.UrlClicked += OnTerminalControlUrlClicked;
            _terminalControl.HoveredLinkChanged += OnTerminalControlHoveredLinkChanged;
            _terminalControl.PasteRequested += OnTerminalControlPasteRequested;
            _terminalControl.ClipboardFailed += OnTerminalControlClipboardFailed;
            TerminalView.AddTitleChangedHandler(_terminalControl, OnTerminalTitleChanged);
            TerminalView.AddWindowMovedHandler(_terminalControl, OnTerminalWindowMoved);
            TerminalView.AddWindowResizedHandler(_terminalControl, OnTerminalWindowResized);
            TerminalView.AddWindowMinimizedHandler(_terminalControl, OnTerminalWindowMinimized);
            TerminalView.AddWindowMaximizedHandler(_terminalControl, OnTerminalWindowMaximized);
            TerminalView.AddWindowRestoredHandler(_terminalControl, OnTerminalWindowRestored);
            TerminalView.AddWindowRaisedHandler(_terminalControl, OnTerminalWindowRaised);
            TerminalView.AddWindowLoweredHandler(_terminalControl, OnTerminalWindowLowered);
            TerminalView.AddWindowFullscreenedHandler(_terminalControl, OnTerminalWindowFullscreened);
            TerminalView.AddBellRangHandler(_terminalControl, OnTerminalBellRang);
            TerminalView.AddWindowInfoRequestedHandler(_terminalControl, OnTerminalWindowInfoRequested);
            _terminalControl.PropertyChanged += OnTerminalControlPropertyChanged;

            // Bind properties from Window to TerminalControl
            _terminalControl.Bind(TerminalControl.FontFamilyProperty, this.GetObservable(FontFamilyProperty));
            _terminalControl.Bind(TerminalControl.FontSizeProperty, this.GetObservable(FontSizeProperty));
            _terminalControl.Bind(TerminalControl.FontStyleProperty, this.GetObservable(FontStyleProperty));
            _terminalControl.Bind(TerminalControl.FontWeightProperty, this.GetObservable(FontWeightProperty));
            _terminalControl.Bind(TerminalControl.CellWidthAdjustmentProperty, this.GetObservable(CellWidthAdjustmentProperty));
            _terminalControl.Bind(TerminalControl.CellHeightAdjustmentProperty, this.GetObservable(CellHeightAdjustmentProperty));
            _terminalControl.Bind(TerminalControl.DrawingMetricsProperty, this.GetObservable(DrawingMetricsProperty));
            _terminalControl.Bind(TerminalControl.HollowBlockCursorProperty, this.GetObservable(HollowBlockCursorProperty));
            _terminalControl.Bind(TemplatedControl.ForegroundProperty, this.GetObservable(ForegroundProperty));
            _terminalControl.Bind(TemplatedControl.BackgroundProperty, this.GetObservable(BackgroundProperty));
            _terminalControl.Bind(TerminalControl.SelectionBrushProperty, this.GetObservable(SelectionBrushProperty));
            _terminalControl.Bind(TerminalControl.CellColorsProperty, this.GetObservable(CellColorsProperty));
            _terminalControl.Bind(TerminalControl.GutterWidthProperty, this.GetObservable(GutterWidthProperty));
            _terminalControl.Bind(TerminalControl.GutterPromptBrushProperty, this.GetObservable(GutterPromptBrushProperty));
            _terminalControl.Bind(TerminalControl.GutterSuccessBrushProperty, this.GetObservable(GutterSuccessBrushProperty));
            _terminalControl.Bind(TerminalControl.GutterFailureBrushProperty, this.GetObservable(GutterFailureBrushProperty));
            _terminalControl.Bind(TerminalControl.SearchHighlightBrushProperty, this.GetObservable(SearchHighlightBrushProperty));
            _terminalControl.Bind(TerminalControl.SearchCurrentBrushProperty, this.GetObservable(SearchCurrentBrushProperty));
            _terminalControl.Bind(TerminalControl.ProcessProperty, this.GetObservable(ProcessProperty));
            _terminalControl.Bind(TerminalControl.StartingDirectoryProperty, this.GetObservable(StartingDirectoryProperty));
            _terminalControl.Bind(TerminalControl.ProcessArgsProperty, this.GetObservable(ProcessArgsProperty));
            _terminalControl.Bind(TerminalControl.OptionsProperty, this.GetObservable(OptionsProperty));
            _terminalControl.Bind(TerminalControl.BufferSizeProperty, this.GetObservable(BufferSizeProperty));
            _terminalControl.Bind(TerminalControl.ShowCaretOnClickProperty, this.GetObservable(ShowCaretOnClickProperty));
            _terminalControl.Bind(TerminalControl.CellPixelSizeProperty, this.GetObservable(CellPixelSizeProperty));
            _terminalControl.Bind(TerminalControl.DrawBlockGlyphsProperty, this.GetObservable(DrawBlockGlyphsProperty));
            _terminalControl.Bind(TerminalControl.ShortcutModeProperty, this.GetObservable(ShortcutModeProperty));
            _terminalControl.Bind(TerminalControl.ClearSelectionOnTypingProperty, this.GetObservable(ClearSelectionOnTypingProperty));
            _terminalControl.Bind(TerminalControl.IsReadOnlyProperty, this.GetObservable(IsReadOnlyProperty));
            _terminalControl.Bind(TerminalControl.KeyPreprocessorProperty, this.GetObservable(KeyPreprocessorProperty));
            _terminalControl.Bind(TerminalControl.PointerOptionsProperty, this.GetObservable(PointerOptionsProperty));
            _terminalControl.Bind(TerminalControl.LinkClickModifiersProperty, this.GetObservable(LinkClickModifiersProperty));
            _terminalControl.Bind(TerminalControl.LinkHighlightRequiresModifierProperty, this.GetObservable(LinkHighlightRequiresModifierProperty));
            _terminalControl.Bind(TerminalControl.DetectUrlsProperty, this.GetObservable(DetectUrlsProperty));
            _terminalControl.Bind(TerminalControl.DetectDeclaredLinksProperty, this.GetObservable(DetectDeclaredLinksProperty));
            _terminalControl.Bind(TerminalControl.SuppressCursorProperty, this.GetObservable(SuppressCursorProperty));
            _terminalControl.Bind(TerminalControl.OutputReceivedOnReadTaskProperty, this.GetObservable(OutputReceivedOnReadTaskProperty));
            _terminalControl.Bind(TerminalControl.AutoScrollToBottomProperty, this.GetObservable(AutoScrollToBottomProperty));
            _terminalControl.Bind(TerminalControl.ScrollToBottomTriggersProperty, this.GetObservable(ScrollToBottomTriggersProperty));
            _terminalControl.Bind(TerminalControl.ConfigurePtyOptionsProperty, this.GetObservable(ConfigurePtyOptionsProperty));
            _terminalControl.Bind(TerminalControl.VerbatimCommandLineProperty, this.GetObservable(VerbatimCommandLineProperty));
            _terminalControl.Bind(TerminalControl.UseAsyncIoProperty, this.GetObservable(UseAsyncIoProperty));
            _terminalControl.Bind(TerminalControl.LaunchBeforeLoadedProperty, this.GetObservable(LaunchBeforeLoadedProperty));
            _terminalControl.Bind(TerminalControl.EnvironmentVariablesProperty, this.GetObservable(EnvironmentVariablesProperty));
            _terminalControl.Bind(TerminalControl.InheritEnvironmentProperty, this.GetObservable(InheritEnvironmentProperty));
            _terminalControl.Bind(TerminalControl.TextDecorationsProperty, this.GetObservable(TextDecorationsProperty));
            _terminalControl.Bind(TerminalControl.CursorColorProperty, this.GetObservable(CursorColorProperty));
            _terminalControl.Bind(TerminalControl.BoldColorProperty, this.GetObservable(BoldColorProperty));
            _terminalControl.Bind(TerminalControl.FontOptionsProperty, this.GetObservable(FontOptionsProperty));
            _terminalControl.Bind(TerminalControl.LigaturesProperty, this.GetObservable(LigaturesProperty));
            _terminalControl.Bind(TemplatedControl.FontFeaturesProperty, this.GetObservable(FontFeaturesProperty));
            _terminalControl.Bind(TerminalControl.FaintOpacityProperty, this.GetObservable(FaintOpacityProperty));
            _terminalControl.Bind(TerminalControl.ConvertEolProperty, this.GetObservable(ConvertEolProperty));
            _terminalControl.Bind(TerminalControl.AllowWindowOpsProperty, this.GetObservable(AllowWindowOpsProperty));
            _terminalControl.Bind(TerminalControl.CursorStyleProperty, this.GetObservable(CursorStyleProperty));
            _terminalControl.Bind(TerminalControl.CursorBlinkProperty, this.GetObservable(CursorBlinkProperty));
            _terminalControl.Bind(TerminalControl.CursorBlinkRateProperty, this.GetObservable(CursorBlinkRateProperty));

            Content = _terminalControl;

            // Setting Content attaches the control and runs its initialisation right here, so the
            // redirect onto the emulator's own options may ALREADY have happened -- and it happened
            // while the bridge above was watching, but before this window had a value of its own to
            // be corrected. Seeding closes that gap; the bridge keeps the two in step afterwards.
            if (_terminalControl.Options != null)
                SetCurrentValue(OptionsProperty, _terminalControl.Options);

            return _terminalControl;
        }

        /// <summary>
        /// Launch the terminal process with the current Process, ProcessArgs, and StartingDirectory properties. If the process is already running, it will be
        /// terminated and replaced with a new instance using the updated properties. 
        /// </summary>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException"></exception>
        public virtual async Task LaunchProcess()
        {
            await EnsureTerminalControl().LaunchProcess();

            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible)
                {
                    Activate();
                }

                RestoreTerminalFocus();
            }, DispatcherPriority.Input);
        }

        /// <summary>
        /// Launch the terminal process with the specified parameters, updating the Process, ProcessArgs, and StartingDirectory properties. 
        /// If the process is already running, it will be terminated and replaced with a new instance using the updated properties.
        /// </summary>
        /// <param name="startingDirectory"></param>
        /// <param name="process"></param>
        /// <param name="args"></param>
        /// <returns></returns>
        public virtual async Task LaunchProcess(string? startingDirectory, string process, params string[] args)
        {
            StartingDirectory = startingDirectory;
            Process = process;
            ProcessArgs = args ?? Array.Empty<string>();
            await LaunchProcess();
        }


        private void OnOpened(object? sender, EventArgs e)
        {
            RestoreTerminalFocus();
        }

        private void OnActivated(object? sender, EventArgs e)
        {
            RestoreTerminalFocus();
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            // Focus contract: for TerminalWindow we always want terminal focused.
            // We don't need to "remember" any other element.
        }

        private void RestoreTerminalFocus()
        {
            if (_terminalControl == null)
                return;

            if (_restoringFocus)
                return;

            _restoringFocus = true;
            try
            {
                if (!IsActive)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsActive || _terminalControl == null)
                        return;

                    if (!_terminalControl.IsKeyboardFocusWithin)
                    {
                        _terminalControl.Focus();
                    }
                }, DispatcherPriority.Input);
            }
            finally
            {
                _restoringFocus = false;
            }
        }

        /// <summary>
        /// Releases the terminal behind this window, and the process with it.
        /// </summary>
        /// <remarks>
        /// Forwards to the control, which forwards to the view. Present because the wrappers owe the
        /// view's surface -- a host holding a TerminalWindow should not have to reach through two
        /// layers to release what it created -- and because closing is not the only way a window's
        /// life can end.
        ///
        /// Idempotent, so calling it and then closing, or closing twice, costs nothing.
        /// </remarks>
        public void Dispose()
        {
            _terminalControl?.Dispose();
            GC.SuppressFinalize(this);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            // A closed window is finished, and that is the one lifecycle event in this repository
            // which unambiguously means teardown. Detaching from the logical tree does not: it is
            // how a view gets MOVED between panels, which is why disposal is explicit everywhere
            // else. A window owns the control it built, so this is where the emulator behind it is
            // released rather than left holding its parser subscriptions.
            Dispose();
        }

        protected override void OnUnloaded(RoutedEventArgs e)
        {
            base.OnUnloaded(e);

            Opened -= OnOpened;
            Activated -= OnActivated;
            Deactivated -= OnDeactivated;

            RemoveHandler(PointerPressedEvent, OnAnyPointerPressed);

            if (_terminalControl != null)
            {
                _terminalControl.PropertyChanged -= OnTerminalControlPropertyChanged;
                _terminalControl.ProcessExited -= OnTerminalControlProcessExited;
                _terminalControl.WritingMessage -= OnTerminalControlWritingMessage;
                _terminalControl.ShellReady -= OnTerminalControlShellReady;
                _terminalControl.OutputReceived -= OnTerminalControlOutputReceived;
                _terminalControl.UrlClicked -= OnTerminalControlUrlClicked;
                _terminalControl.HoveredLinkChanged -= OnTerminalControlHoveredLinkChanged;
                _terminalControl.PasteRequested -= OnTerminalControlPasteRequested;
                _terminalControl.ClipboardFailed -= OnTerminalControlClipboardFailed;
                TerminalView.RemoveTitleChangedHandler(_terminalControl, OnTerminalTitleChanged);
                TerminalView.RemoveWindowMovedHandler(_terminalControl, OnTerminalWindowMoved);
                TerminalView.RemoveWindowResizedHandler(_terminalControl, OnTerminalWindowResized);
                TerminalView.RemoveWindowMinimizedHandler(_terminalControl, OnTerminalWindowMinimized);
                TerminalView.RemoveWindowMaximizedHandler(_terminalControl, OnTerminalWindowMaximized);
                TerminalView.RemoveWindowRestoredHandler(_terminalControl, OnTerminalWindowRestored);
                TerminalView.RemoveWindowRaisedHandler(_terminalControl, OnTerminalWindowRaised);
                TerminalView.RemoveWindowLoweredHandler(_terminalControl, OnTerminalWindowLowered);
                TerminalView.RemoveWindowFullscreenedHandler(_terminalControl, OnTerminalWindowFullscreened);
                TerminalView.RemoveBellRangHandler(_terminalControl, OnTerminalBellRang);
                TerminalView.RemoveWindowInfoRequestedHandler(_terminalControl, OnTerminalWindowInfoRequested);
            }
        }

        private void OnTerminalControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TerminalControl.CurrentDirectoryProperty)
            {
                RaisePropertyChanged(CurrentDirectoryProperty, e.OldValue as string, e.NewValue as string);
            }

            // The third link in the same chain the view and the control already form. XTerm.NET
            // snapshots the options it is constructed with, so the object handed downwards stops
            // being the one the emulator reads the moment the terminal exists; the view redirects to
            // the emulator's own instance and the control follows it. Without this the window did
            // not, and TerminalWindow.Options -- the property a host is most likely to hold, since
            // most hosts hold the window -- went on accepting writes into an abandoned copy.
            //
            // Silently: no exception, nothing in the log, the setting simply stops working. The
            // binding below runs the other way (window to control), so it could never have carried
            // this back on its own.
            //
            // SetCurrentValue, as in the two below it: this is a redirect rather than a claim of
            // ownership, and a host that bound Options keeps its binding.
            if (e.Property == TerminalControl.OptionsProperty)
            {
                SetCurrentValue(OptionsProperty, e.NewValue as XTerm.Options.TerminalOptions);
            }
        }

        private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            // Capture focus *after* the click is processed by the target.
            // This avoids breaking the window chrome buttons while still reliably restoring
            // focus after clicking the title bar/background.
            Dispatcher.UIThread.Post(RestoreTerminalFocus, DispatcherPriority.Input);
        }

        private void OnTerminalControlShellReady(object? sender, EventArgs e)
        {
            ShellReady?.Invoke(this, e);
        }

        private void OnTerminalControlOutputReceived(object? sender, OutputReceivedEventArgs e)
        {
            OutputReceived?.Invoke(this, e);
        }

        private void OnTerminalControlUrlClicked(object? sender, UrlClickedEventArgs e)
        {
            UrlClicked?.Invoke(this, e);
        }

        private void OnTerminalControlHoveredLinkChanged(object? sender, HoveredLinkChangedEventArgs e)
        {
            HoveredLinkChanged?.Invoke(this, e);
        }

        private void OnTerminalControlPasteRequested(object? sender, PasteRequestedEventArgs e)
        {
            PasteRequested?.Invoke(this, e);
        }

        private void OnTerminalControlClipboardFailed(object? sender, ClipboardFailedEventArgs e)
        {
            ClipboardFailed?.Invoke(this, e);
        }

        private void OnTerminalControlWritingMessage(object? sender, TerminalMessageEventArgs e)
        {
            WritingMessage?.Invoke(this, e);
        }

        private void OnTerminalControlProcessExited(object? sender, ProcessExitedEventArgs e)
        {
            ProcessExited?.Invoke(this, e);

            if (CloseOnProcessExit)
            {
                Close();
            }
        }

        private void OnTerminalTitleChanged(object? sender, TitleChangedEventArgs e)
        {
            // UpdateTitleFromTerminal was registered but never read, so a host that turned it off to protect
            // its own title bar had the title rewritten anyway, with nothing to indicate the setting was
            // ignored. The event is left unhandled when opted out, so a host handler can still act on it.
            if (!UpdateTitleFromTerminal)
                return;

            if (!e.Handled)
            {
                Title = e.Title;
                e.Handled = true;
            }
        }

        private void OnTerminalWindowMoved(object? sender, WindowMovedEventArgs e)
        {
            if (!e.Handled)
            {
                Position = new PixelPoint(e.X, e.Y);
                e.Handled = true;
            }
        }

        private void OnTerminalWindowResized(object? sender, WindowResizedEventArgs e)
        {
            if (!e.Handled)
            {
                Width = e.Width;
                Height = e.Height;
                e.Handled = true;
            }
        }

        private void OnTerminalWindowMinimized(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                WindowState = WindowState.Minimized;
                e.Handled = true;
            }
        }

        private void OnTerminalWindowMaximized(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                WindowState = WindowState.Maximized;
                e.Handled = true;
            }
        }

        private void OnTerminalWindowRestored(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                WindowState = WindowState.Normal;
                e.Handled = true;
            }
        }

        private void OnTerminalWindowRaised(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                this.Activate();
                e.Handled = true;
            }
        }

        private void OnTerminalWindowLowered(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
                if (lifetime != null)
                {
                    lifetime.Windows.FirstOrDefault(win => win != this)?.Activate();
                    e.Handled = true;
                }
            }

        }

        private void OnTerminalWindowFullscreened(object? sender, RoutedEventArgs e)
        {
            if (!e.Handled)
            {
                WindowState = WindowState.FullScreen;
                e.Handled = true;
            }
        }

        private void OnTerminalBellRang(object? sender, RoutedEventArgs e)
        {
            // default bell behavior: no-op
        }

        private void OnTerminalWindowInfoRequested(object? sender, WindowInfoRequestedEventArgs e)
        {
            if (!e.Handled)
            {
                switch (e.Request)
                {
                    case XTerm.Common.WindowInfoRequest.State:
                        e.IsIconified = WindowState == WindowState.Minimized;
                        e.Handled = true;
                        break;

                    case XTerm.Common.WindowInfoRequest.Position:
                        e.X = Position.X;
                        e.Y = Position.Y;
                        e.Handled = true;
                        break;

                    case XTerm.Common.WindowInfoRequest.SizePixels:
                        // The text area, and specifically the GRID: columns times the cell width by rows times
                        // the cell height, which is what xterm reports and the only answer that is consistent
                        // with the cell size reported below.
                        //
                        // Measuring the control instead over-reports twice over. It includes the scrollbar, and
                        // it includes the strip below the last row -- the grid is a truncated division, so up to
                        // one row of the control's height belongs to no row at all. A program that sizes a
                        // picture by dividing this by the cell size then believes it has more rows than exist:
                        // at 549px with a 15.26px row pitch reported as 15, 549/15 says 36 rows where there are
                        // 35. The image comes back a row and a half too tall, runs off the bottom, and scrolls
                        // whatever was above it off the top.
                        if (_terminalControl is not null && Terminal is { } sizeTerminal)
                        {
                            e.WidthPixels = sizeTerminal.Cols * sizeTerminal.Options.CellWidthPixels;
                            e.HeightPixels = sizeTerminal.Rows * sizeTerminal.Options.CellHeightPixels;
                            e.Handled = true;
                        }
                        break;

                    case XTerm.Common.WindowInfoRequest.ScreenSizePixels:
                        var screen = Screens.ScreenFromWindow(this);
                        if (screen != null)
                        {
                            e.WidthPixels = (int)screen.Bounds.Width;
                            e.HeightPixels = (int)screen.Bounds.Height;
                            e.Handled = true;
                        }
                        break;

                    case XTerm.Common.WindowInfoRequest.CellSizePixels:
                        // Measured, not guessed, and taken from the emulator rather than re-derived here so it
                        // is the same number images are laid out against. This used to answer FontSize * 0.6 by
                        // FontSize * 1.2 -- 7x14 at the default font size -- while the cell actually drawn is
                        // whatever the typeface measures.
                        if (_terminalControl is not null && Terminal is { } cellTerminal)
                        {
                            e.CellWidth = cellTerminal.Options.CellWidthPixels;
                            e.CellHeight = cellTerminal.Options.CellHeightPixels;
                            e.Handled = true;
                        }
                        break;

                    case XTerm.Common.WindowInfoRequest.Title:
                    case XTerm.Common.WindowInfoRequest.IconTitle:
                        e.Title = Title;
                        e.Handled = true;
                        break;
                }
            }
        }

        /// <inheritdoc cref="TerminalView.ShellStateChanged"/>
        public event EventHandler<ShellStateChangedEventArgs> ShellStateChanged
        {
            add => AddHandler(TerminalView.ShellStateChangedEvent, value);
            remove => RemoveHandler(TerminalView.ShellStateChangedEvent, value);
        }

        /// <inheritdoc cref="TerminalControl.ShellState"/>
        public XTerm.Common.ShellState ShellState => _terminalControl?.ShellState ?? XTerm.Common.ShellState.Unknown;
    }
}
