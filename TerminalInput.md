# Terminal input, scrollback and process launch

`TerminalView`, `TerminalControl` and `TerminalWindow` expose the same input settings.
This example keeps Shift available for selection and lets a user type while reading earlier output.
The view resumes following when the user scrolls back to the bottom.

```csharp
using Iciclecreek.Terminal;

control.ScrollToBottomTriggers = ScrollToBottomTriggers.None;
control.PointerOptions = control.PointerOptions with
{
    MouseShiftCapture = false,
    MouseScrollMultiplier = 1.5,
    ClickRepeatInterval = TimeSpan.FromMilliseconds(400)
};
```

## Read-only mode

Set `control.IsReadOnly = true` on the UI thread to lock one pane. Set it to `false`
(the default) to allow fresh input. The setting survives template changes, process launches
and attaching a new connection. It is independent of the application's Keyboard Action
Mode (KAM). Unlocking the pane leaves KAM unchanged.

The lock drops all PTY input from this view, including `SendInputAsync`, startup bytes,
paste announcements, keyboard and IME input, mouse and focus reports, and automatic
replies to terminal queries. A program waiting for a reply may pause. `CutAsync` and
`SelectInputAsync` return false because they require sending keystrokes. Output, PTY
resizing, drag and Shift+arrow selection, copy, search, scrolling and host shortcuts
remain available. Other writers with direct access to the connection are outside this lock.

Locking discards queued input and pending startup bytes, even if you unlock immediately.
A paste awaiting confirmation expires. Held strokes and button reports do not resume
on unlock. A write that passed the final check immediately before `Stream.WriteAsync`
is in flight and can finish and flush after locking. The UI does not wait for it.
`InputSent` reports an attempt before queueing. A handler can still prevent delivery
by locking the pane, and attempts made while locked raise no event.

## Returning to live output

With `AutoScrollToBottom` enabled (the default), the view follows new output when already at the bottom.
`ScrollToBottomTriggers` decides when to jump back **from scrollback**.

| Flags | Return on typing | Return on output |
| --- | --- | --- |
| `None` | No | No |
| `Keystroke` (default) | Yes | No |
| `Output` | No | Yes |
| `Keystroke \| Output` | Yes | Yes |

Output includes process echo, chunks without newlines and messages written by the view.
Direct `control.Terminal.Write(...)` calls bypass this policy. Full-screen programs control the alternate screen.

`FollowTail()` resumes following regardless of the flags. Setting `AutoScrollToBottom` to false disables
following, both automatic jumps and `FollowTail()`. An explicit `ScrollToBottom()` still moves the viewport.

## Pointer options

Replace the immutable `TerminalPointerOptions` record to change a live control.

- `MouseReporting` defaults to true. A connected application must request tracking. False keeps selection, clipboard gestures and scrolling local.
- `MouseShiftCapture` defaults to null. Shift overrides tracked clicks and scrolling unless the application claims Shift with XTSHIFTESCAPE. Ordinary hover reports still carry Shift. False reserves Shift for the host and true passes it to the tracking application. A drag follows the recipient of its press.
- `MouseScrollMultiplier` defaults to 1 and scales both wheel axes. One vertical notch normally scrolls three local lines, sends one report, or, on the alternate screen with no mouse tracking, sends cursor keys (alternate scroll, DECSET 1007): one per notch on Windows, as Windows Terminal sends, and three elsewhere, as Ghostty sends. The horizontal wheel sends reports as buttons 66 (left) and 67 (right), or Left/Right keys on the alternate screen; anything else leaves it unhandled for a scroller around the terminal. Each path and each axis accumulates fractions independently, alternate-scroll fractions are dropped when the screen switches, reversing direction clears that path's fraction, and changing options clears them all. Reports are capped at twelve per event. An application can turn alternate scroll off with `CSI ? 1007 l`, and a host can change its default with `Terminal.AlternateScrollDefault`. Avalonia supplies no precision flag, so hosts with device information can supply a `ScrollMultiplierSelector` and return null to use the configured multiplier.
- `ClickRepeatInterval` defaults to zero for platform click timing. A positive interval controls local double-click word selection and triple-click line selection.

## Final PTY options

Set `ConfigurePtyOptions` on the view, control or window before showing it (including
`LaunchBeforeLoaded`), or before calling `LaunchProcess`. The default is null.

```csharp
control.ConfigurePtyOptions = options =>
{
    options.Environment["APP_MODE"] = "interactive";
};
```

The callback runs synchronously on the UI thread once per local launch, after Terminal
builds the arguments, environment and other options. Edit this launch's options in place.
Do not retain them or use an async callback. The view continues to resize the PTY to
its grid after spawn. Designer previews and attached connections skip the callback.

Throwing or starting a recursive launch aborts the attempt. Configured launch failures
show a generic error to avoid disclosing option values. Correct the settings and call
`LaunchProcess` explicitly to retry. Supply new one-shot input if required.

## First input for a local process

On the UI thread, call `SetNextLaunchInput` on any of the three hosts before showing it
(including when `LaunchBeforeLoaded` is enabled). For a delayed start, keep `Process` empty
until ready and call it before the explicit launch.

```csharp
control.SetNextLaunchInput(initialBytes);
await control.LaunchProcess(workingDirectory, executable);
```

The method copies a `ReadOnlySpan<byte>`. Another call replaces the copy and an empty span
clears it. By default there is no initial write. The next launch attempt consumes the copy,
even if spawning fails or is superseded. Attaching an external connection, detaching,
beginning a reparent or disposing clears pending input.

The reader starts without waiting for output or for the write to finish. The new process gets
one raw write ahead of subsequent keystrokes, without encoding, an added newline, logging
the payload or raising `InputSent`. Delivery is best effort. `LaunchProcess` does not confirm
delivery and the PTY or child may echo or transform input. Cancellation cannot recall bytes
already accepted. A blocked write can delay later input on the same connection, including
after reattachment, but a different connection has its own writer.

## Keyboard preprocessing

Set `KeyPreprocessor` on any of the three hosts. It defaults to null. The callback runs
synchronously for focused, live key events before terminal shortcuts and encoding.
Return the input unchanged for ordinary handling, use `with` to supply effective values,
or return null on press to leave the stroke unhandled for native text input.

```csharp
control.KeyPreprocessor = key => key.Key switch
{
    Key.F2 => key with { Key = Key.Home, KeyModifiers = KeyModifiers.None, KeySymbol = null },
    Key.OemQuotes => null,
    _ => key
};
```

`PhysicalKey` and `IsKeyUp` describe the original event. Repeats and release remain with
the press, even if the callback is replaced. The same callback can update modifiers on
release. Focus loss clears held keys. Keyboard lock still blocks input.

Committed text bypasses the callback. Use native deferral for dead keys, IME composition
and multi-character text. Avalonia does not identify the key behind a text event, so the
control only filters a matching echo of a handled press before another key event.
