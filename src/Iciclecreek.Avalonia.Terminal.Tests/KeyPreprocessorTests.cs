using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class KeyPreprocessorTests
{
    // Keep ESC out of test names so all cases survive discovery and XML reporting.
    public enum Protocol { Legacy, Kitty, Win32 }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty, "original")]
    [TestCase(Protocol.Win32, "original")]
    [TestCase(Protocol.Kitty, "alt")]
    [TestCase(Protocol.Win32, "alt")]
    [TestCase(Protocol.Kitty, "null")]
    [TestCase(Protocol.Win32, "null")]
    [TestCase(Protocol.Kitty, "null-alt")]
    [TestCase(Protocol.Win32, "null-alt")]
    public void Press_only_remap_keeps_identity_and_uses_release_modifiers(Protocol protocol, string release)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = key => !key.IsKeyUp
            ? key with { Key = Key.Z, KeySymbol = "z", KeyModifiers = KeyModifiers.Control }
            : release switch
            {
                "null" or "null-alt" => null,
                "alt" => key with { KeyModifiers = KeyModifiers.Alt },
                _ => key
            };
        s.A();
        var down = s.Sent;
        var physical = release == "null-alt" ? KeyModifiers.Alt : KeyModifiers.None;
        Assert.That(Send(s.View, Key.A, "a", PhysicalKey.A, physical, up: true).Handled, Is.True);
        var mapped = s.Sent;
        Assert.That(mapped.Length, Is.GreaterThan(down.Length));

        // Compare with the bytes for the same physical key reporting Z directly.
        s.View.KeyPreprocessor = null;
        Send(s.View, Key.Z, "z", PhysicalKey.A, KeyModifiers.Control);
        Send(s.View, Key.Z, "z", PhysicalKey.A,
            release == "alt" ? KeyModifiers.Alt : physical, up: true);
        Assert.That(mapped, Is.EqualTo(s.Sent[mapped.Length..]));
    }

    [AvaloniaTest]
    public void InputSent_cannot_redirect_a_remapped_key()
    {
        using var s = new Session(Protocol.Legacy);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = Remap;
            s.View.InputSent += Replace;
            void Replace(object? sender, string text)
            {
                s.View.InputSent -= Replace;
                s.View.AttachConnection(next);
            }

            s.A();
            Assert.That(s.Sent, Is.EqualTo("z"));
            Assert.That(next.WriterStream.Length, Is.Zero);
            s.A(up: true);
            s.A();
            Assert.That(((MemoryStream)next.WriterStream).ToArray(), Is.EqualTo("z"u8.ToArray()));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    [TestCase(Protocol.Legacy)]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void A_held_stroke_cannot_repeat_into_a_replacement(Protocol protocol)
    {
        using var s = new Session(protocol);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = Remap;
            s.A();
            var first = s.Sent;
            Assert.That(first, Is.Not.Empty);
            s.View.AttachConnection(next);
            s.A();
            s.Text("a");
            s.A(up: true);
            Assert.That(s.Sent, Is.EqualTo(first));
            Assert.That(next.WriterStream.Length, Is.Zero);
            s.A();
            Assert.That(s.Sent, Is.EqualTo(first + first));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    [TestCase(Protocol.Legacy)]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void An_unlock_shortcut_cannot_type_its_own_stroke(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.IsReadOnly = true;
        s.View.KeyPreprocessor = key =>
        {
            s.View.IsReadOnly = false;
            return Remap(key);
        };
        s.A();
        Assert.That(s.View.IsReadOnly, Is.False);
        s.Text("a");
        s.A();
        s.A(up: true);
        Assert.That(s.Sent, Is.Empty);
        s.A();
        Assert.That(s.Sent, Is.Not.Empty);
    }

    [AvaloniaTest]
    public void A_release_while_detached_allows_the_next_press()
    {
        using var s = new Session(Protocol.Legacy);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = Remap;
            s.A();
            s.View.DetachConnection();
            s.A(up: true);
            s.View.AttachConnection(next);
            s.A();
            Assert.That(s.Sent, Is.EqualTo("zz"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void A_self_removing_callback_cannot_send_an_orphan_Win32_release()
    {
        using var s = new Session(Protocol.Win32);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = key =>
            {
                s.View.KeyPreprocessor = null;
                s.View.AttachConnection(next);
                return key;
            };
            s.A();
            s.A(up: true);
            Assert.That(next.WriterStream.Length, Is.Zero);
            Assert.That(s.Sent, Is.Empty);
            s.A();
            s.A(up: true);
            Assert.That(s.Sent, Does.Contain("[65;0;97;1;").And.Contain("[65;0;97;0;"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void A_symbol_only_mapping_keeps_the_Kitty_press_identity_until_release()
    {
        using var s = new Session(Protocol.Kitty);
        s.View.KeyPreprocessor = key => key.IsKeyUp ? key : key with { KeySymbol = "z" };
        s.A();
        s.A(up: true);
        var mapped = s.Sent;
        s.View.KeyPreprocessor = null;
        Send(s.View, Key.A, "z", PhysicalKey.A);
        Send(s.View, Key.A, "z", PhysicalKey.A, up: true);
        Assert.That(mapped, Is.Not.Empty);
        Assert.That(s.Sent[mapped.Length..], Is.EqualTo(mapped));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Text_after_a_callback_replaces_the_session_cannot_follow_the_stroke(bool matching)
    {
        using var s = new Session(Protocol.Legacy);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = key =>
            {
                s.View.AttachConnection(next);
                return Remap(key);
            };
            var down = s.A();
            s.Text(matching ? "a" : "é");
            Assert.That(s.Sent, Is.EqualTo(matching ? "" : "é"));
            Assert.That(down.Handled, Is.True);
            s.Text("a");
            Assert.That(s.Sent, Is.EqualTo(matching ? "a" : "éa"));
            s.A(up: true);
            s.Text("a");
            Assert.That(s.Sent, Does.EndWith("aa"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_deferred_stroke_cannot_commit_to_a_replacement(bool echoBeforeRelease)
    {
        using var s = new Session(Protocol.Legacy);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = _ => null;
            Assert.That(s.A().Handled, Is.False);
            s.View.AttachConnection(next);
            if (echoBeforeRelease)
                s.Text("a");
            s.A(up: true);
            s.Text("a");
            Assert.That(s.Sent, Is.EqualTo("a"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void The_window_forwards_a_live_hook_and_leaves_routed_values_intact()
    {
        var window = new TerminalWindow { Process = "", KeyPreprocessor = Remap };
        var connection = new PushConnection();
        try
        {
            window.Realise();
            var control = window.Control();
            var view = control.View();
            view.AttachConnection(connection);
            view.Focus();
            var sent = "";
            view.InputSent += (_, text) => sent += text;
            Assert.That(view.KeyPreprocessor, Is.SameAs(window.KeyPreprocessor));
            var down = Send(view, Key.A, "a", PhysicalKey.A, KeyModifiers.Alt);
            Assert.That(down.Handled, Is.True);
            Assert.That(down.Key, Is.EqualTo(Key.A));
            Assert.That(down.KeySymbol, Is.EqualTo("a"));
            Assert.That(down.KeyModifiers, Is.EqualTo(KeyModifiers.Alt));
            Assert.That(sent, Is.EqualTo("z"));
            window.KeyPreprocessor = null;
            Send(view, Key.A, null, PhysicalKey.A, up: true);
            Send(view, Key.A, "a", PhysicalKey.A);
            Assert.That(sent, Is.EqualTo("za"));
        }
        finally { connection.Done(); window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(Protocol.Legacy)]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void A_native_stroke_leaves_both_events_unhandled_and_commits_text_once(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = _ => null;
        Assert.That(s.A().Handled, Is.False);
        s.View.KeyPreprocessor = Remap;
        Assert.That(s.A().Handled, Is.False, "repeat");
        Assert.That(s.Text("é").Handled, Is.True);
        Assert.That(s.A(up: true).Handled, Is.False);
        Assert.That(s.Sent, Is.EqualTo(protocol == Protocol.Win32
            ? "\x1b[231;0;233;1;0;1_\x1b[231;0;233;0;0;1_" : "é"));
    }

    [AvaloniaTest]
    [TestCase(Protocol.Legacy)]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void Only_the_corresponding_text_is_a_duplicate(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = Remap;
        s.A();
        var encoded = s.Sent;
        Assert.That(encoded, Is.Not.Empty);
        Assert.That(s.Text("a").Handled, Is.True);
        Assert.That(s.Sent, Is.EqualTo(encoded));
        s.A();
        s.Text("漢");
        Assert.That(s.Sent, Does.Contain(protocol == Protocol.Win32 ? "[231;0;28450;1;" : "漢"));
        s.A();
        s.A(up: true);
        var after = s.Sent;
        s.Text("a");
        Assert.That(s.Sent[after.Length..], Does.Contain(protocol == Protocol.Win32 ? "[231;0;97;1;" : "a"));
    }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void A_changed_policy_cannot_split_press_repeat_and_release(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = Remap;
        Assert.That(s.A().Handled, Is.True);
        s.View.KeyPreprocessor = _ => null;
        Assert.That(s.A().Handled, Is.True);
        Assert.That(s.A(up: true).Handled, Is.True);
        var mapped = s.Sent;

        s.View.KeyPreprocessor = null;
        Send(s.View, Key.Z, "z", PhysicalKey.A);
        Send(s.View, Key.Z, "z", PhysicalKey.A);
        Send(s.View, Key.Z, "z", PhysicalKey.A, up: true);
        Assert.That(mapped, Is.Not.Empty);
        Assert.That(s.Sent[mapped.Length..], Is.EqualTo(mapped));
    }

    [AvaloniaTest]
    public void The_host_sees_physical_identity_and_can_change_release_modifiers()
    {
        using var s = new Session(Protocol.Win32);
        var seen = new List<TerminalKey>();
        s.View.KeyPreprocessor = key =>
        {
            seen.Add(key);
            return key with { Key = Key.Z, KeySymbol = "z",
                KeyModifiers = key.IsKeyUp ? KeyModifiers.None : KeyModifiers.Control };
        };
        s.A();
        s.A(up: true);
        Assert.That(seen.Select(k => k.PhysicalKey), Is.EqualTo(new[] { PhysicalKey.A, PhysicalKey.A }));
        Assert.That(seen.Select(k => k.IsKeyUp), Is.EqualTo(new[] { false, true }));
        Assert.That(s.Sent, Is.EqualTo("\x1b[90;0;26;1;8;1_\x1b[90;0;122;0;0;1_"));
    }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void Focus_loss_discards_the_mapping_and_late_release(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = Remap;
        s.A();
        var first = s.Sent;
        s.Other.Focus();
        Assert.That(s.View.IsFocused, Is.False);
        s.View.KeyPreprocessor = null;
        Assert.That(s.A().Handled, Is.False);
        s.View.Focus();
        s.A(up: true);
        Assert.That(s.Sent, Is.EqualTo(first));
        s.View.KeyPreprocessor = Remap;
        s.A();
        Assert.That(s.Sent, Is.EqualTo(first + first));
    }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void A_lock_allows_only_the_release_of_an_existing_press(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.Terminal.Options.KeyboardActionModeAllowed = true;
        s.View.KeyPreprocessor = Remap;
        s.A();
        var first = s.Sent;
        s.View.Terminal.Write("\x1b[2h");
        Assert.That(s.A(up: true).Handled, Is.True);
        var finished = s.Sent;
        Assert.That(finished.Length, Is.GreaterThan(first.Length));
        Assert.That(s.A().Handled, Is.True);
        s.Text("x");
        s.View.Terminal.Write("\x1b[2l");
        s.A(up: true);
        Assert.That(s.Sent, Is.EqualTo(finished));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Selection_replacement_waits_for_the_key_or_the_native_commit(bool native)
    {
        using var s = new Session(Protocol.Legacy);
        s.View.Terminal.Write("hello");
        s.View.KeyPreprocessor = key => key.Key == Key.F2
            ? key with { Key = Key.Left, KeyModifiers = KeyModifiers.Shift }
            : native ? null : Remap(key);
        Send(s.View, Key.F2, null, PhysicalKey.F2);
        Assert.That(s.View.Terminal.Selection.GetSelectionText(), Is.EqualTo("o"));
        Assert.That(s.A().Handled, Is.EqualTo(!native));
        if (native)
        {
            Assert.That(s.View.Terminal.Selection.HasSelection, Is.True);
            Assert.That(s.Sent, Is.Empty);
            s.Text("z");
        }
        Assert.That(s.View.Terminal.Selection.HasSelection, Is.False);
        Assert.That(s.Sent, Is.EqualTo("\u007fz").Or.EqualTo("\bz"));
    }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    public void Handled_reaches_the_original_before_the_writer_can_complete(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.View.KeyPreprocessor = Remap;
        var writer = (SemaphoreSlim)typeof(TerminalView)
            .GetField("_semaphore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(s.View)!;
        Assert.That(writer.Wait(0), Is.True);
        try
        {
            Assert.That(s.A().Handled, Is.True);
            Assert.That(s.A(up: true).Handled, Is.True);
        }
        finally { writer.Release(); }
    }

    [AvaloniaTest]
    [TestCase(Protocol.Kitty)]
    [TestCase(Protocol.Win32)]
    [TestCase(Protocol.Legacy)]
    public void Installing_a_hook_during_a_held_key_does_not_remap_a_repeat(Protocol protocol)
    {
        using var s = new Session(protocol);
        s.A();
        s.View.KeyPreprocessor = Remap;
        s.A();
        s.A(up: true);
        var during = s.Sent;
        s.View.KeyPreprocessor = null;
        s.A();
        s.A();
        s.A(up: true);
        Assert.That(s.Sent[during.Length..], Is.EqualTo(during));
        s.View.KeyPreprocessor = Remap;
        var before = s.Sent;
        s.A();
        Assert.That(s.Sent[before.Length..], Does.StartWith(protocol == Protocol.Legacy ? "z" : "\x1b["));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_callback_cannot_redirect_input_when_it_changes_focus_or_session(bool replace)
    {
        using var s = new Session(Protocol.Legacy);
        var next = new PushConnection();
        try
        {
            s.View.KeyPreprocessor = key =>
            {
                if (replace) s.View.AttachConnection(next);
                else s.Other.Focus();
                return Remap(key);
            };
            s.A();
            Assert.That(s.Sent, Is.Empty);
            s.View.Focus();
            s.View.KeyPreprocessor = null;
            s.A(up: true); // The next down is a fresh stroke, not an auto-repeat.
            s.A();
            Assert.That(s.Sent, Is.EqualTo("a"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void An_identity_hook_leaves_standalone_Win32_commits_alone()
    {
        using var s = new Session(Protocol.Win32);
        s.View.Terminal.Write("hello");
        s.View.KeyPreprocessor = key => key;
        Send(s.View, Key.Left, null, PhysicalKey.ArrowLeft, KeyModifiers.Shift);
        Assert.That(s.View.Terminal.Selection.HasSelection, Is.True);
        s.Text("é");
        Assert.That(s.View.Terminal.Selection.HasSelection, Is.True);
        Assert.That(s.Sent, Does.StartWith("\x1b[231;0;233;1;"));
    }

    [AvaloniaTest]
    public void Deferred_Win32_text_replaces_selection_with_packet_records()
    {
        using var s = new Session(Protocol.Win32);
        s.View.Terminal.Write("hello");
        s.View.KeyPreprocessor = key => key.Key == Key.Left ? key : null;
        Send(s.View, Key.Left, null, PhysicalKey.ArrowLeft, KeyModifiers.Shift);
        Assert.That(s.View.Terminal.Selection.HasSelection, Is.True);
        s.A();
        s.Text("é");
        Assert.That(s.View.Terminal.Selection.HasSelection, Is.False);
        Assert.That(s.Sent, Does.StartWith("\x1b[8;").And.Contain("[231;0;233;1;"));
    }

    [AvaloniaTest]
    public void A_missing_release_symbol_still_finishes_the_Kitty_key()
    {
        using var s = new Session(Protocol.Kitty);
        s.View.KeyPreprocessor = key => key;
        s.A();
        var press = s.Sent;
        Send(s.View, Key.A, null, PhysicalKey.A, up: true);
        Assert.That(s.Sent.Length, Is.GreaterThan(press.Length));
        var before = s.Sent;
        s.A();
        Assert.That(s.Sent, Is.EqualTo(before + press));
    }

    [AvaloniaTest]
    public void A_key_the_input_method_owns_is_left_to_it(
        [Values] Protocol protocol, [Values] bool identityHook)
    {
        using var s = new Session(protocol);
        if (identityHook)
            s.View.KeyPreprocessor = key => key;

        // As macOS sends it: the press is masked but keeps its symbol, the release is not masked.
        Assert.That(Send(s.View, Key.ImeProcessed, "a", PhysicalKey.A).Handled, Is.False, "press");
        Assert.That(Send(s.View, Key.ImeProcessed, "a", PhysicalKey.A).Handled, Is.False, "repeat");
        Assert.That(s.A(up: true).Handled, Is.False, "release");
        Assert.That(s.Sent, Is.Empty);

        s.Text("漢");
        Assert.That(s.Sent, Does.Contain(protocol == Protocol.Win32 ? "[231;0;28450;1;" : "漢"));

        // The key is not left held: typed without the input method it goes to the program.
        var before = s.Sent;
        Assert.That(s.A().Handled, Is.True);
        Assert.That(s.Sent.Length, Is.GreaterThan(before.Length));
    }

    [AvaloniaTest]
    public void Input_method_keys_without_a_physical_key_do_not_hold_each_other()
    {
        using var s = new Session(Protocol.Legacy);
        Send(s.View, Key.ImeProcessed, "a", PhysicalKey.None);
        s.View.KeyPreprocessor = Remap;
        Assert.That(Send(s.View, Key.ImeProcessed, "b", PhysicalKey.None).Handled, Is.True);
        Assert.That(s.Sent, Is.EqualTo("z"));
    }

    private static TerminalKey? Remap(TerminalKey key) =>
        key with { Key = Key.Z, KeySymbol = "z", KeyModifiers = KeyModifiers.None };

    private static KeyEventArgs Send(TerminalView view, Key key, string? symbol, PhysicalKey physical,
        KeyModifiers modifiers = KeyModifiers.None, bool up = false)
    {
        var e = new KeyEventArgs
        {
            RoutedEvent = up ? InputElement.KeyUpEvent : InputElement.KeyDownEvent,
            Key = key, KeySymbol = symbol, KeyModifiers = modifiers, PhysicalKey = physical
        };
        view.RaiseEvent(e);
        return e;
    }

    private sealed class Session : IDisposable
    {
        private readonly Window _window;
        private readonly PushConnection _connection = new();
        public TerminalView View { get; } = new() { Process = "" };
        public Button Other { get; } = new();
        public string Sent { get; private set; } = "";

        public Session(Protocol protocol)
        {
            _window = TerminalHost.Show(new DockPanel { Children = { Other, View } });
            View.AttachConnection(_connection);
            View.Focus();
            View.Terminal.Write(protocol switch
            {
                Protocol.Legacy => "",
                Protocol.Kitty => "\x1b[>15u",
                Protocol.Win32 => "\x1b[?9001h",
                _ => throw new ArgumentOutOfRangeException(nameof(protocol))
            });
            Dispatcher.UIThread.RunJobs();
            View.InputSent += (_, text) => Sent += text;
        }

        public KeyEventArgs A(bool up = false) => Send(View, Key.A, "a", PhysicalKey.A, up: up);

        public TextInputEventArgs Text(string value)
        {
            var e = new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = value };
            View.RaiseEvent(e);
            return e;
        }

        public void Dispose()
        {
            _connection.Done();
            _window.Close();
        }
    }
}
