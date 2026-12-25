using Avalonia;
using Avalonia.Input;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Iciclecreek.Terminal;

/// <summary>A host can change the logical key, modifiers and symbol using a with expression.</summary>
public readonly record struct TerminalKey
{
    internal TerminalKey(KeyEventArgs e)
    {
        Key = e.Key;
        KeyModifiers = e.KeyModifiers;
        KeySymbol = e.KeySymbol;
        PhysicalKey = e.PhysicalKey;
        IsKeyUp = e.RoutedEvent == InputElement.KeyUpEvent;
    }

    /// <summary>The logical key used for shortcuts and terminal encoding.</summary>
    public Key Key { get; init; }

    /// <summary>The effective modifiers for this event.</summary>
    public KeyModifiers KeyModifiers { get; init; }

    /// <summary>The layout symbol, or null to use the encoder's normal fallback.</summary>
    public string? KeySymbol { get; init; }

    /// <summary>The original physical key, unchanged by preprocessing.</summary>
    public PhysicalKey PhysicalKey { get; }

    /// <summary>True for the original release event. The host cannot change its direction.</summary>
    public bool IsKeyUp { get; }
}

public partial class TerminalView
{
    /// <summary>
    /// Optionally transform focused key events before terminal shortcuts and encoding.
    /// Return the key unchanged for normal handling or null on press to leave the stroke
    /// unhandled for native text input. Key.ImeProcessed returned unchanged is left to native
    /// input too. Committed text never passes through this callback.
    /// </summary>
    /// <remarks>
    /// The press decides who owns repeats and release. Replacing the callback while a key
    /// is held affects new strokes only. Physical identity always comes from Avalonia.
    /// </remarks>
    public static readonly StyledProperty<Func<TerminalKey, TerminalKey?>?> KeyPreprocessorProperty =
        AvaloniaProperty.Register<TerminalView, Func<TerminalKey, TerminalKey?>?>(nameof(KeyPreprocessor));

    /// <inheritdoc cref="KeyPreprocessorProperty"/>
    public Func<TerminalKey, TerminalKey?>? KeyPreprocessor
    {
        get => GetValue(KeyPreprocessorProperty);
        set => SetValue(KeyPreprocessorProperty, value);
    }

    private readonly record struct Stroke(Func<TerminalKey, TerminalKey?>? Handler, TerminalKey? Press);
    private Dictionary<(PhysicalKey, Key), Stroke>? _strokes;
    // A host may install a preprocessor between an ordinary legacy press and its repeats.
    private readonly HashSet<(PhysicalKey, Key)> _unprocessedKeys = new();
    // A held key cannot start a new stroke just because the session changed.
    private readonly HashSet<(PhysicalKey, Key)> _retiredKeys = new();
    private (string? Symbol, bool Deferred, bool SuppressEcho) _strokeText;

    private static (PhysicalKey, Key) StrokeId(KeyEventArgs e) =>
        (e.PhysicalKey, e.PhysicalKey == PhysicalKey.None ? e.Key : Key.None);

    // When no physical key is available, keep distinct keys that map to the same logical key apart.
    private static (PhysicalKey, Key) HeldKey(KeyEventArgs original, KeyEventArgs effective) =>
        (original.PhysicalKey, original.PhysicalKey == PhysicalKey.None ? original.Key : effective.Key);

    private bool PreprocessKey(ref KeyEventArgs e)
    {
        var handler = KeyPreprocessor;
        var id = StrokeId(e);
        var input = new TerminalKey(e);
        if (!input.IsKeyUp)
            _strokeText.Symbol = e.KeySymbol is { Length: > 0 } symbol ? symbol
                : TryGetPrintableChar(e, out var c) ? c.ToString() : null;
        if (!input.IsKeyUp && _retiredKeys.Contains(id))
        {
            _strokeText.SuppressEcho = true;
            e.Handled = true;
            return false;
        }
        if (input.IsKeyUp ? _unprocessedKeys.Remove(id) : _unprocessedKeys.Contains(id))
            return true;

        Stroke stroke = default;
        var held = _strokes != null && _strokes.TryGetValue(id, out stroke);
        if (held)
        {
            if (input.IsKeyUp)
                _strokes!.Remove(id);
            if (stroke.Press == null)
            {
                _strokeText.Deferred = !input.IsKeyUp;
                return false;
            }
        }
        else
        {
            if (input.IsKeyUp || (IsKeyboardLocked && !IsReadOnly))
                return true;
            if (handler == null && input.Key != Key.ImeProcessed)
            {
                _unprocessedKeys.Add(id);
                return true;
            }
        }

        var permit = _writePermit;
        var session = SessionId;
        TerminalKey? result = stroke.Press ?? input;
        if (handler != null && (!held || handler == stroke.Handler))
        {
            try { result = handler(input); }
            catch (Exception) { Debug.WriteLine("[TerminalView] Key preprocessor failed"); }
            if (session != SessionId || permit != _writePermit || _disposed)
            {
                // A first press is not yet in the held set when the callback replaces the session.
                if (!input.IsKeyUp && IsFocused && !_disposed)
                    _retiredKeys.Add(id);
                e.Handled = true;
                return false;
            }
            if (!IsFocused)
                return false;
        }

        if (!held)
        {
            // The input method owns this key, but macOS leaves its symbol on the event. Encoding
            // that symbol would claim the key before the input method ever sees it.
            if (result?.Key == Key.ImeProcessed)
                result = null;

            // The release names the real key, so only a physical key can pair it with this press.
            // Without one, every key of a composition would look like the same held key.
            if (result != null || input.Key != Key.ImeProcessed || input.PhysicalKey != PhysicalKey.None)
                (_strokes ??= new())[id] = new Stroke(handler, result);
        }
        else if (stroke.Press is { } press)
        {
            // Kitty names a printable key by its symbol. Keep the press identity even
            // when the release supplies the original symbol or changes modifiers.
            // A null release cannot defer a key already sent. Use the physical
            // release modifiers in that case, even if the press added a modifier.
            var modifiers = result?.KeyModifiers ?? (input.IsKeyUp ? input.KeyModifiers : press.KeyModifiers);
            result = press with { KeyModifiers = modifiers };
        }

        if (result is not { } effective)
        {
            _strokeText.Deferred = true;
            return false;
        }
        if (effective != input)
            e = new KeyEventArgs
            {
                RoutedEvent = e.RoutedEvent, PhysicalKey = e.PhysicalKey,
                Key = effective.Key, KeyModifiers = effective.KeyModifiers, KeySymbol = effective.KeySymbol
            };
        return true;
    }

    // Mark the actual routed event before any await. TextInput has no key identity,
    // so only suppress a matching echo of this physical stroke, never the next commit blindly.
    private void ClaimKey(KeyEventArgs original)
    {
        original.Handled = true;
        if (KeyPreprocessor != null || _strokes?.ContainsKey(StrokeId(original)) == true)
            _strokeText.SuppressEcho = true;
    }

    private void ClearPreprocessedKeys(bool sessionEnded = false)
    {
        if (sessionEnded)
        {
            _retiredKeys.UnionWith(_unprocessedKeys);
            if (_strokes != null)
                _retiredKeys.UnionWith(_strokes.Keys);
        }
        else
        {
            // Focus loss can send the release to a different control.
            _retiredKeys.Clear();
        }
        _unprocessedKeys.Clear();
        _strokes?.Clear();
        // A commit can still arrive after a session switch, even for a deferred press.
        // Only the first matching text before the next key event belongs to that press.
        _strokeText = sessionEnded ? (_strokeText.Symbol, false, true) : default;
        _keysHeld.Clear();
        _win32KeysDown.Clear();
        _win32RecordSentForThisStroke = false;
        _pendingReplaceKeys = string.Empty;
    }
}
