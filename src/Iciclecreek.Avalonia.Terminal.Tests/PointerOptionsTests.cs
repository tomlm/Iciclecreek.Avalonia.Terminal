using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

[TestFixture]
public class PointerOptionsTests
{
    private const string Track = "\x1b[?1003h\x1b[?1006h";
    private const KeyModifiers Shift = KeyModifiers.Shift;
    private const KeyModifiers All = Shift | KeyModifiers.Alt | KeyModifiers.Control;

    [AvaloniaTest]
    [TestCase("normal")]
    [TestCase("consume-down")]
    [TestCase("consume-up")]
    public void Chord_link_click_obeys_local_and_host_ownership(string handling)
    {
        using var mouse = new Mouse();
        mouse.Write("https://example.com \x1b[?1000h\x1b[?1006h");
        var clicks = 0;
        mouse.View.UrlClicked += (_, _) => clicks++;
        mouse.Window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            var kind = e.GetCurrentPoint(mouse.View).Properties.PointerUpdateKind;
            if ((handling == "consume-down" && kind == PointerUpdateKind.LeftButtonPressed) ||
                (handling == "consume-up" && kind == PointerUpdateKind.LeftButtonReleased))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);

        mouse.Button(MouseButton.Right, true, false);
        mouse.Chord(PointerUpdateKind.LeftButtonPressed, KeyModifiers.Control);
        mouse.Chord(PointerUpdateKind.LeftButtonReleased, KeyModifiers.Control, leftHeld: false);
        Assert.That(clicks, Is.EqualTo(handling == "normal" ? 1 : 0));
        mouse.Release(); // No stale link should survive a host-consumed release.
        mouse.Button(MouseButton.Right, false, false);
        Assert.That(clicks, Is.EqualTo(handling == "normal" ? 1 : 0));
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<2;1;1M\x1b[<2;1;1m"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Read_only_keeps_mouse_selection_and_scroll_local_and_retires_reports(bool trackingSuspended)
    {
        using var mouse = new Mouse();
        var pty = new RecordingConnection();
        mouse.View.AttachConnection(pty);
        var bottom = mouse.FillScrollback();
        mouse.Write(Track);
        mouse.Press();
        mouse.Chord(PointerUpdateKind.RightButtonPressed, KeyModifiers.None);
        var downs = pty.Written;
        Assert.That(downs, Is.EqualTo("\x1b[<0;1;1M\x1b[<2;1;1M"));
        if (trackingSuspended)
            mouse.Write("\x1b[?1003l");
        mouse.View.IsReadOnly = true;
        mouse.Move(drag: true);
        mouse.Wheel(1);
        Assert.That(mouse.View.ViewportY, Is.LessThan(bottom));
        mouse.View.IsReadOnly = false;
        if (trackingSuspended)
            mouse.Write(Track);
        mouse.LoseCapture();
        mouse.Release();
        mouse.Button(MouseButton.Right, false, false);
        Assert.That(pty.Written, Is.EqualTo(downs));

        mouse.View.IsReadOnly = true;
        mouse.Move();
        mouse.Press();
        mouse.Chord(PointerUpdateKind.RightButtonPressed, KeyModifiers.None);
        mouse.Move(drag: true, x: 50);
        mouse.Release();
        Assert.That(mouse.Selected, Is.Not.Empty);
        mouse.Write("\x1b[?1049h" + Track);
        mouse.Move();
        mouse.Wheel(-1);
        mouse.Press();
        mouse.View.IsReadOnly = false;
        mouse.Release();
        Assert.That(pty.Written, Is.EqualTo(downs));
        mouse.Move();
        Assert.That(pty.Written[downs.Length..], Does.StartWith("\x1b[<35;"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Read_only_drops_both_wheel_axes_and_their_fractions(bool tracking)
    {
        using var mouse = new Mouse(connected: false);
        var pty = new RecordingConnection();
        mouse.View.AttachConnection(pty);
        mouse.View.AlternateScrollKeysPerNotch = 1;
        mouse.Write(AltScreen + (tracking ? Track : "\x1b[?1007h"));

        mouse.WheelXY(.75, .75);
        mouse.View.IsReadOnly = true;
        Assert.That(mouse.WheelXY(1, 0).Handled, Is.False);
        mouse.WheelXY(1.75, 1.75);
        Assert.That(pty.Written, Is.Empty);

        mouse.View.IsReadOnly = false;
        mouse.WheelXY(.25, .25);
        Assert.That(pty.Written, Is.Empty);
        mouse.WheelXY(.75, .75);
        Assert.That(pty.Written, Is.EqualTo(tracking
            ? "\x1b[<64;1;1M\x1b[<66;1;1M" : "\x1b[A\x1b[D"));
    }

    [AvaloniaTest]
    public void A_wheel_callback_cannot_forward_the_event_that_unlocked_the_view()
    {
        using var mouse = new Mouse();
        mouse.Write(Track);
        mouse.View.IsReadOnly = true;
        mouse.View.PointerOptions = new()
        {
            ScrollMultiplierSelector = _ =>
            {
                mouse.View.IsReadOnly = false;
                return 1;
            }
        };
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.Empty);
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Does.StartWith("\x1b[<64;"));
    }

    [AvaloniaTest]
    [TestCase("left-first")]
    [TestCase("right-first")]
    [TestCase("consume-up")]
    public void Chord_selection_ends_when_left_is_released(string handling)
    {
        using var mouse = new Mouse();
        mouse.Write("select this text\x1b[?1000h\x1b[?1006h");
        if (handling == "right-first")
        {
            mouse.Button(MouseButton.Right, true, false);
            mouse.Chord(PointerUpdateKind.LeftButtonPressed, Shift);
        }
        else
        {
            mouse.Press(Shift);
            mouse.Chord(PointerUpdateKind.RightButtonPressed, KeyModifiers.None);
        }
        mouse.Chord(PointerUpdateKind.Other, Shift, 3);
        var selected = mouse.Selected;
        Assert.That(selected, Is.Not.Empty);
        if (handling == "consume-up")
            mouse.Window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
            {
                if (e.GetCurrentPoint(mouse.View).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased)
                    e.Handled = true;
            }, RoutingStrategies.Tunnel);
        mouse.Chord(PointerUpdateKind.LeftButtonReleased, Shift, 3, leftHeld: false);
        mouse.Chord(PointerUpdateKind.Other, KeyModifiers.None, 9, leftHeld: false);
        mouse.Button(MouseButton.Right, false, false);
        Assert.That(mouse.Selected, Is.EqualTo(selected));
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<2;1;1M\x1b[<2;1;1m"));
    }

    [AvaloniaTest]
    [TestCase(PointerUpdateKind.RightButtonPressed, RawInputModifiers.RightMouseButton)]
    [TestCase(PointerUpdateKind.MiddleButtonPressed, RawInputModifiers.MiddleMouseButton)]
    public void A_second_local_button_cannot_take_over_a_left_drag(PointerUpdateKind press, RawInputModifiers other)
    {
        using var mouse = new Mouse();
        mouse.Write("select this text");
        mouse.Press();
        mouse.Move(drag: true, x: 26);
        var selected = mouse.Selected;
        Assert.That(selected, Is.Not.Empty);

        mouse.Chord(press, KeyModifiers.None, 3, other: other);
        Dispatcher.UIThread.RunJobs();
        Assert.That(mouse.Selected, Is.EqualTo(selected));
        mouse.Chord(PointerUpdateKind.LeftButtonReleased, KeyModifiers.None, 3, leftHeld: false, other: other);
        mouse.Chord(PointerUpdateKind.Other, KeyModifiers.None, 9, leftHeld: false, other: other);
        Assert.That(mouse.Selected, Is.EqualTo(selected));
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase("capture")]
    [TestCase("disable")]
    [TestCase("replace")]
    public void Chord_reports_finish_with_the_latest_state_of_each_pointer(string ending)
    {
        using var mouse = new Mouse();
        mouse.Write("\x1b[?1000h\x1b[?1006h");
        var other = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);
        mouse.Button(MouseButton.Right, true, false);
        mouse.Chord(PointerUpdateKind.LeftButtonPressed, KeyModifiers.None);
        mouse.Press(KeyModifiers.Alt, pointer: other);
        mouse.Chord(PointerUpdateKind.Other, KeyModifiers.Control, 4);
        const string downs = "\x1b[<2;1;1M\x1b[<0;1;1M\x1b[<8;1;1M";
        Assert.That(mouse.Sent, Is.EqualTo(downs));
        if (ending == "replace")
            mouse.View.AttachConnection(new RecordingConnection());
        if (ending == "disable")
            mouse.View.PointerOptions = new() { MouseReporting = false };
        mouse.LoseCapture();
        mouse.LoseCapture(other);
        var ups = ending == "replace" ? "" : "\x1b[<18;5;1m\x1b[<16;5;1m\x1b[<8;1;1m";
        Assert.That(mouse.Sent, Is.EqualTo(downs + ups));
    }

    [AvaloniaTest]
    [TestCase("normal")]
    [TestCase("left-first")]
    [TestCase("consume")]
    [TestCase("capture")]
    [TestCase("disable")]
    public void One_pointer_pairs_each_reported_button_once(string ending)
    {
        using var mouse = new Mouse();
        mouse.Write("\x1b[?1000h\x1b[?1006h");
        const string right = "\x1b[<2;1;1";
        const string left = "\x1b[<0;1;1";
        var leftFirst = ending == "left-first";
        var first = leftFirst ? MouseButton.Left : MouseButton.Right;
        var second = leftFirst ? MouseButton.Right : MouseButton.Left;
        var down = leftFirst ? left + "M" + right + "M" : right + "M" + left + "M";
        mouse.Button(first, true, false);
        mouse.Button(second, true, true);
        Assert.That(mouse.Sent, Is.EqualTo(down), "update kind identifies the second press");

        if (ending == "consume")
            mouse.Window.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
            {
                if (e.InitialPressMouseButton == MouseButton.Left)
                    e.Handled = true;
            }, RoutingStrategies.Tunnel);
        if (ending == "capture")
            mouse.LoseCapture();
        if (ending == "disable")
            mouse.View.PointerOptions = new() { MouseReporting = false };

        mouse.Button(second, false, true);
        mouse.Button(first, false, false);
        mouse.LoseCapture();
        var releases = ending switch
        {
            "consume" => right + "m",
            "capture" or "disable" => right + "m" + left + "m",
            "left-first" => right + "m" + left + "m",
            _ => left + "m" + right + "m"
        };
        Assert.That(mouse.Sent, Is.EqualTo(down + releases));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Headless_mouse_chord_reports_both_buttons_in_order(bool consume)
    {
        using var mouse = new Mouse();
        mouse.Write("\x1b[?1000h\x1b[?1006h");
        var point = mouse.View.TranslatePoint(new Point(mouse.View.GutterWidth + mouse.View.CharWidth / 2,
            mouse.View.CharHeight / 2), mouse.Window)!.Value;
        if (consume)
            mouse.Window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
            {
                if (e.GetCurrentPoint(mouse.View).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased)
                    e.Handled = true;
            }, RoutingStrategies.Tunnel);
        mouse.Window.MouseDown(point, MouseButton.Right);
        mouse.Window.MouseDown(point, MouseButton.Left, RawInputModifiers.RightMouseButton);
        mouse.Window.MouseUp(point, MouseButton.Left, RawInputModifiers.RightMouseButton);
        mouse.Window.MouseUp(point, MouseButton.Right);
        var leftUp = consume ? "" : "\x1b[<0;1;1m";
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<2;1;1M\x1b[<0;1;1M" + leftUp + "\x1b[<2;1;1m"));
    }

    [AvaloniaTest]
    [TestCase("capture")]
    [TestCase("release")]
    [TestCase("move")]
    public void Only_the_selecting_pointer_can_change_a_local_drag(string action)
    {
        using var mouse = new Mouse();
        mouse.Write("hello world" + Track);
        var other = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);
        mouse.Press(Shift);
        mouse.Move(drag: true, x: 26);
        var start = mouse.Selected;
        Assert.That(start, Is.Not.Empty);
        mouse.Press(pointer: other);
        mouse.View.PointerOptions = new() { MouseReporting = false };
        switch (action)
        {
            case "capture": mouse.LoseCapture(other); break;
            case "release": mouse.Release(pointer: other); break;
            case "move": mouse.Move(drag: true, x: 60, pointer: other); break;
        }
        Assert.That(mouse.Selected, Is.EqualTo(start));
        mouse.Move(drag: true, x: 85);
        mouse.Release();
        Assert.That(mouse.Selected.Length, Is.GreaterThan(start.Length));
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M\x1b[<0;1;1m"));
    }

    [AvaloniaTest]
    public void Another_pointers_capture_loss_cannot_cancel_a_local_link()
    {
        using var mouse = new Mouse();
        mouse.Write("https://example.com " + Track);
        var other = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);
        var clicks = 0;
        mouse.View.UrlClicked += (_, _) => clicks++;
        mouse.Press(KeyModifiers.Control);
        mouse.Press(pointer: other);
        mouse.View.PointerOptions = new() { MouseReporting = false };
        mouse.LoseCapture(other);
        mouse.Release(KeyModifiers.Control);
        Assert.That(clicks, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Two_pointers_finish_their_own_reports_once(bool disable)
    {
        using var mouse = new Mouse();
        mouse.Write("\x1b[?1000h\x1b[?1006h");
        var second = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);
        mouse.Press();
        mouse.Press(KeyModifiers.Control, pointer: second);
        if (disable)
            mouse.View.PointerOptions = new() { MouseReporting = false };
        else
            mouse.LoseCapture();
        mouse.Release();
        mouse.Release(KeyModifiers.Control, pointer: second);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M\x1b[<16;1;1M\x1b[<0;1;1m\x1b[<16;1;1m"));
    }

    [AvaloniaTest]
    public void A_wheel_selector_cannot_forward_the_event_to_a_new_session()
    {
        using var mouse = new Mouse();
        mouse.Write(Track);
        var next = new PushConnection();
        try
        {
            mouse.View.PointerOptions = new()
            {
                ScrollMultiplierSelector = _ => { mouse.View.AttachConnection(next); return 1; }
            };
            mouse.Wheel(1);
            Assert.That(mouse.Sent, Is.Empty);
            Assert.That(next.WriterStream.Length, Is.Zero);
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void Wheel_fractions_and_capture_do_not_transfer_to_a_new_session()
    {
        using var mouse = new Mouse();
        mouse.Write(Track);
        var next = new PushConnection();
        try
        {
            mouse.Wheel(.75);
            mouse.Press();
            mouse.View.AttachConnection(next);
            mouse.LoseCapture();
            mouse.Wheel(.25);
            Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void A_new_session_starts_a_new_click_count()
    {
        using var mouse = new Mouse();
        mouse.View.PointerOptions = new() { ClickRepeatInterval = TimeSpan.FromSeconds(1) };
        mouse.Write("hello");
        var next = new PushConnection();
        try
        {
            mouse.Click(100);
            mouse.View.AttachConnection(next);
            mouse.Click(200);
            Assert.That(mouse.Selected, Is.Empty);
            mouse.Click(300);
            Assert.That(mouse.Selected, Is.EqualTo("hello"));
        }
        finally { next.Done(); }
    }

    [AvaloniaTest]
    public void Window_and_control_forward_the_options_before_and_after_realisation()
    {
        var options = new TerminalPointerOptions { MouseReporting = false };
        var window = new TerminalWindow { Process = "", PointerOptions = options }.Realise();
        try
        {
            var view = window.Control().View();
            Assert.That(view.PointerOptions, Is.SameAs(options));
            window.PointerOptions = options with { MouseShiftCapture = true };
            Assert.That(view.PointerOptions, Is.SameAs(window.PointerOptions));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Disabling_reporting_keeps_selection_hover_and_wheel_local_even_if_the_app_claimed_Shift()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write(Track + "\x1b[>1s");
        mouse.View.PointerOptions = new() { MouseReporting = false, MouseShiftCapture = true };
        mouse.Move(Shift);
        mouse.Press(All);
        mouse.Move(drag: true, x: 80);
        mouse.Release();
        mouse.Wheel(1);

        Assert.That(mouse.View.Terminal.Selection.HasSelection, Is.True);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 3));
        Assert.That(mouse.Sent, Is.Empty);
        mouse.View.PointerOptions = new();
        mouse.Move(Shift);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<39;1;1M"));
    }

    [AvaloniaTest]
    public void Host_override_beats_XTSHIFTESCAPE_and_owns_the_drag_after_Shift_is_released()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write(Track + "\x1b[>1s");
        mouse.View.PointerOptions = new() { MouseShiftCapture = false };
        mouse.Move(Shift);
        mouse.Press(Shift);
        mouse.Move(drag: true, x: 80);
        mouse.Release();
        mouse.Wheel(1, Shift);
        Assert.That(mouse.Sent, Is.Empty);
        Assert.That(mouse.View.Terminal.Selection.HasSelection, Is.True);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 3));

        mouse.Press();
        mouse.Move(Shift, drag: true);
        mouse.Release(Shift);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M\x1b[<36;1;1M\x1b[<4;1;1m"));
    }

    [AvaloniaTest]
    public void Application_capture_keeps_modifiers_on_hover_press_drag_release_and_wheel()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.View.PointerOptions = new() { MouseShiftCapture = true };
        mouse.Write(Track + "\x1b[>0s");
        mouse.Move(All);
        mouse.Press(All);
        mouse.Move(All, drag: true);
        mouse.Release(All);
        mouse.Wheel(-1, All);
        Assert.That(mouse.Sent, Is.EqualTo(
            "\x1b[<63;1;1M\x1b[<28;1;1M\x1b[<60;1;1M\x1b[<28;1;1m\x1b[<93;1;1M"));
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before));
        Assert.That(mouse.View.Terminal.Selection.HasSelection, Is.False);
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None, 0, true)]
    [TestCase(RawInputModifiers.Control, 16, true)]
    [TestCase(RawInputModifiers.None, 0, false)]
    public async Task Capture_loss_after_a_routed_release_respects_the_hosts_decision(
        RawInputModifiers modifiers, int button, bool consume)
    {
        var control = new TerminalControl { Process = "" };
        var window = TerminalHost.Show(control);
        var reader = new PushStream();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var view = control.View();
            var pty = new RecordingConnection(reader);
            control.AttachConnection(pty);
            view.Terminal.Write("echo hello\x1b[?1000h\x1b[?1006h");
            var arrows = string.Concat(Enumerable.Repeat("\x1b[D", 10));
            var lostCapture = false;
            view.PointerCaptureLost += (_, _) => lostCapture = true;
            control.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
            {
                if (!consume) return;
                e.Handled = true;
                _ = control.SendInputAsync(arrows);
            }, RoutingStrategies.Tunnel);

            var point = view.TranslatePoint(new Point(view.GutterWidth + 2.5 * view.CharWidth,
                0.5 * view.CharHeight), window)!.Value;
            window.MouseDown(point, MouseButton.Left, modifiers);
            window.MouseUp(point, MouseButton.Left, modifiers);
            Dispatcher.UIThread.RunJobs();
            await control.SendInputAsync("|").WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(lostCapture, Is.True, "the headless mouse released capture after routing");
            var report = $"\x1b[<{button};3;1";
            Assert.That(pty.Written, Is.EqualTo(report + "M" + (consume ? arrows : report + "m") + "|"));
        }
        finally { window.Close(); reader.Done(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void An_unrelated_handled_release_does_not_cancel_capture_loss_recovery(bool otherPointer)
    {
        using var mouse = new Mouse();
        mouse.Write(Track);
        mouse.Press();
        mouse.UnrelatedRelease(otherPointer);
        mouse.LoseCapture();
        mouse.Release();
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M\x1b[<0;1;1m"));
    }

    [AvaloniaTest]
    public void Turning_off_reporting_or_losing_capture_finishes_each_reported_press_once()
    {
        using var mouse = new Mouse();
        mouse.Write(Track);
        mouse.Press();
        mouse.View.PointerOptions = new() { MouseReporting = false };
        mouse.Move(drag: true);
        mouse.Release();
        mouse.View.PointerOptions = new();
        mouse.Press();
        mouse.LoseCapture();
        mouse.Release();
        mouse.Move();
        const string pair = "\x1b[<0;1;1M\x1b[<0;1;1m";
        Assert.That(mouse.Sent, Is.EqualTo(pair + pair + "\x1b[<35;1;1M"));
    }

    [AvaloniaTest]
    public void A_missing_connection_or_tracking_mode_keeps_Shift_local()
    {
        using var mouse = new Mouse(connected: false);
        var before = mouse.FillScrollback();
        mouse.View.PointerOptions = new() { MouseShiftCapture = true };
        mouse.Write(Track);
        mouse.Press(Shift);
        mouse.Move(drag: true, x: 70);
        mouse.Release(Shift);
        mouse.Wheel(1, Shift);
        Assert.That(mouse.View.Terminal.Selection.HasSelection, Is.True);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 3));
        mouse.View.AttachConnection(new RecordingConnection());
        mouse.Write("\x1b[?1003l");
        mouse.Wheel(1, Shift);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 6));
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    public void Scaled_wheel_fractions_accumulate_separately_for_host_and_application()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write(Track);
        mouse.View.PointerOptions = new() { MouseScrollMultiplier = 2 };
        mouse.Wheel(.25);
        mouse.Wheel(.25, Shift);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 1));
        Assert.That(mouse.Sent, Is.Empty);
        mouse.Wheel(.25);
        mouse.Wheel(.25, Shift);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 3));
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<64;1;1M"));
        mouse.Wheel(.25);
        mouse.Wheel(-.25);
        mouse.Wheel(-.25);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<64;1;1M\x1b[<65;1;1M"));
    }

    [AvaloniaTest]
    public void Huge_wheel_steps_after_near_whole_fractions_cap_reports_and_reach_both_scroll_limits()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write(Track);
        mouse.View.PointerOptions = new()
        {
            ScrollMultiplierSelector = e => Math.Abs(e.Delta.Y) == 1 ? 1e100 : 1
        };

        // This fraction plus int.MaxValue rounds to 2^31 in double precision.
        const double fraction = .99999999;
        mouse.Wheel(fraction);
        mouse.Wheel(1);
        var up = string.Concat(Enumerable.Repeat("\x1b[<64;1;1M", 12));
        Assert.That(mouse.Sent, Is.EqualTo(up));
        mouse.Wheel(-fraction);
        mouse.Wheel(-1);
        var down = string.Concat(Enumerable.Repeat("\x1b[<65;1;1M", 12));
        Assert.That(mouse.Sent, Is.EqualTo(up + down));
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before));

        // Local scrolling accumulates lines, three per notch.
        mouse.Wheel(fraction / 3, Shift);
        mouse.Wheel(1, Shift);
        Assert.That(mouse.View.ViewportY, Is.Zero);
        mouse.Wheel(-fraction / 3, Shift);
        mouse.Wheel(-1, Shift);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(mouse.View.MaxScrollback));
        Assert.That(mouse.Sent, Is.EqualTo(up + down));
    }

    [AvaloniaTest]
    public void Press_only_tracking_falls_back_before_consuming_fractions_and_selector_can_defer()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write("\x1b[?9h");
        mouse.View.PointerOptions = new()
        {
            MouseScrollMultiplier = .5,
            ScrollMultiplierSelector = e => e.KeyModifiers == KeyModifiers.Alt ? 2 : null
        };
        mouse.Wheel(.5, KeyModifiers.Alt);
        mouse.Wheel(1);
        mouse.Wheel(1);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 6));
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    public void Changing_options_clears_both_remainders_and_zero_consumes_the_wheel()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Write(Track);
        mouse.Wheel(.75);
        mouse.Wheel(.25, Shift);
        mouse.View.PointerOptions = new() { MouseScrollMultiplier = 0 };
        mouse.Wheel(1);
        mouse.Wheel(1, Shift);
        mouse.View.PointerOptions = new() { ScrollMultiplierSelector = _ => double.NaN };
        mouse.Wheel(.25);
        mouse.Wheel(.125, Shift);
        Assert.That(mouse.Sent, Is.Empty);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before));
        mouse.Wheel(.75);
        mouse.Wheel(.25, Shift);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<64;1;1M"));
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 1));
    }

    [AvaloniaTest]
    public void A_local_right_click_does_not_leak_a_release_and_reported_buttons_keep_their_identity()
    {
        using var mouse = new Mouse();
        mouse.Write("hello" + Track);
        mouse.View.Terminal.Selection.SelectAll();
        mouse.View.PointerOptions = new() { MouseShiftCapture = false };
        mouse.ButtonClick(MouseButton.Right, Shift);
        Assert.That(mouse.Sent, Is.Empty);
        mouse.ButtonClick(MouseButton.Middle);
        mouse.ButtonClick(MouseButton.Right);
        Assert.That(mouse.Sent, Is.EqualTo(
            "\x1b[<1;1;1M\x1b[<1;1;1m\x1b[<2;1;1M\x1b[<2;1;1m"));
    }

    [AvaloniaTest]
    public void Zero_interval_uses_Avalonia_click_count_and_custom_timing_can_shorten_or_extend_it()
    {
        using var mouse = new Mouse();
        mouse.Write("hello world");
        mouse.Click(10, count: 2);
        Assert.That(mouse.Selected, Is.EqualTo("hello"));
        mouse.View.PointerOptions = new() { ClickRepeatInterval = TimeSpan.FromMilliseconds(750) };
        mouse.Click(100, count: 2);
        Assert.That(mouse.Selected, Is.Empty);
        mouse.Click(850);
        Assert.That(mouse.Selected, Is.EqualTo("hello"));
        mouse.Click(900);
        Assert.That(mouse.Selected, Is.EqualTo("hello world"));
        mouse.Click(1651, count: 2);
        Assert.That(mouse.Selected, Is.Empty);
        mouse.Click(1700, x: 100);
        Assert.That(mouse.Selected, Is.Empty);
    }

    [AvaloniaTest]
    public void Application_presses_do_not_contribute_to_local_multi_clicks()
    {
        using var mouse = new Mouse();
        mouse.Write("hello world" + Track);
        mouse.View.PointerOptions = new() { ClickRepeatInterval = TimeSpan.FromSeconds(1) };
        mouse.Click(100, keys: Shift);
        mouse.Click(200);
        mouse.Click(300, keys: Shift);
        Assert.That(mouse.Selected, Is.Empty);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[<0;1;1M\x1b[<0;1;1m"));
    }

    // ------------------------------------------------------- Alternate scroll (DECSET 1007)

    private const string AltScreen = "\x1b[?1049h";

    [AvaloniaTest]
    public void The_wheel_sends_three_cursor_keys_per_notch_on_the_alternate_screen()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A\x1b[A\x1b[A"));
        mouse.Wheel(-1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A\x1b[A\x1b[A\x1b[B\x1b[B\x1b[B"));
    }

    [AvaloniaTest]
    public void With_one_key_per_notch_the_wheel_sends_one_cursor_key_and_caps_at_twelve()
    {
        using var mouse = new Mouse();
        mouse.View.AlternateScrollKeysPerNotch = 1;   // the Windows default, as Windows Terminal sends
        mouse.Write(AltScreen);
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A"));
        mouse.Wheel(.5);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A"));
        mouse.Wheel(-20);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A" + string.Concat(Enumerable.Repeat("\x1b[B", 12))));
    }

    [AvaloniaTest]
    public void Keys_per_notch_default_to_one_on_Windows_and_three_elsewhere()
    {
        var view = new TerminalView { Process = "" };
        Assert.That(view.AlternateScrollKeysPerNotch, Is.EqualTo(OperatingSystem.IsWindows() ? 1 : 3));
    }

    [AvaloniaTest]
    public void Alternate_scroll_follows_application_cursor_keys()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen + "\x1b[?1h");
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1bOA\x1bOA\x1bOA"));
    }

    [AvaloniaTest]
    public void Wheel_fractions_accumulate_into_whole_cursor_keys()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.Wheel(.25);
        Assert.That(mouse.Sent, Is.Empty);
        mouse.Wheel(.25);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A"));
    }

    [AvaloniaTest]
    public void Mode_1007_reset_by_the_application_or_off_by_host_default_sends_nothing()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen + "\x1b[?1007l");
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.Empty);

        mouse.Write("\u001bc" + AltScreen);     // RIS hands the choice back to the host default
        mouse.View.Terminal.AlternateScrollDefault = false;
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.Empty);

        mouse.View.Terminal.AlternateScrollDefault = true;
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A\x1b[A\x1b[A"));
    }

    [AvaloniaTest]
    public void The_main_screen_still_scrolls_locally()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        mouse.Wheel(1);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before - 3));
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase("tracking")]  // the application gets the wheel as a report
    [TestCase("x10")]       // presses only: no wheel report, and no arrows either
    public void Mouse_tracking_on_the_alternate_screen_never_turns_the_wheel_into_arrows(string mode)
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen + (mode == "x10" ? "\x1b[?9h" : Track));
        mouse.Wheel(1);
        Assert.That(mouse.Sent, Is.EqualTo(mode == "x10" ? "" : "\x1b[<64;1;1M"));
    }

    [AvaloniaTest]
    public void Under_Win32_input_mode_each_arrow_is_a_key_down_and_key_up_record()
    {
        using var mouse = new Mouse();
        mouse.Write("\x1b[?9001h" + AltScreen);
        mouse.Wheel(1);

        // VK_UP is 0x26; each press is a down record (Kd=1) and an up record (Kd=0).
        var records = mouse.Sent.Split('_', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(records, Has.Length.EqualTo(6), mouse.Sent);
        Assert.That(records, Has.All.StartsWith("\x1b[38;0;0;"), mouse.Sent);
        Assert.That(records.Select(r => r.Split(';')[3]), Is.EqualTo(new[] { "1", "0", "1", "0", "1", "0" }));
    }

    [AvaloniaTest]
    [TestCase("legacy")]
    [TestCase("win32")]
    public void A_locked_keyboard_drops_alternate_scroll_keys_in_every_encoding(string encoding)
    {
        using var mouse = new Mouse();
        mouse.View.Terminal.Options.KeyboardActionModeAllowed = true;
        mouse.Write((encoding == "win32" ? "\x1b[?9001h" : "") + AltScreen + "\x1b[2h");   // KAM: lock
        Assert.That(mouse.View.Terminal.KeyboardLocked, Is.True);
        mouse.Wheel(1);
        mouse.Wheel(.25);   // three quarters of a line, which must not be kept for later
        Assert.That(mouse.Sent, Is.Empty);

        // Spun while locked, so not replayed once the keyboard is unlocked: another quarter notch
        // is still short of a whole line.
        mouse.Write("\x1b[2l");
        mouse.Wheel(.25);
        Assert.That(mouse.Sent, Is.Empty);
        mouse.Wheel(.25);
        Assert.That(mouse.Sent, Is.Not.Empty);
    }

    [AvaloniaTest]
    public void Fractions_do_not_pay_from_local_scrolling_or_one_screen_into_alternate_scroll_keys()
    {
        using var mouse = new Mouse();
        mouse.View.AlternateScrollKeysPerNotch = 1;   // keys and lines in different units, as on Windows
        mouse.Wheel(.3);                              // .9 of a local line, kept for local scrolling
        mouse.Write(AltScreen);
        mouse.Wheel(.3);                              // .3 of a key; a shared total made it 1.2, an arrow
        Assert.That(mouse.Sent, Is.Empty);

        // Nor across alternate-screen sessions: one program's remainder is not the next one's key.
        mouse.Wheel(.6);                              // .9 of a key
        mouse.Write("\x1b[?1049l" + AltScreen);
        mouse.Wheel(.3);
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    public void A_screen_switch_drops_alternate_scroll_fractions_before_the_UI_thread_catches_up()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.Wheel(.3);                                     // .9 of a key up
        mouse.WheelXY(.3, 0);                                // and .9 of a key left
        Assert.That(mouse.Sent, Is.Empty);

        // One program leaves the alternate screen and the next enters it, written straight to the
        // terminal so the dispatcher has NOT run the view's posted screen-switch work yet: a wheel
        // event in that window is exactly the one that used to inherit the old remainder.
        mouse.View.Terminal.Write("\x1b[?1049l\x1b[?1049h");
        mouse.Wheel(.1);                                     // .3 here; 1.2 with the old remainder
        mouse.WheelXY(.1, 0);
        Assert.That(mouse.Sent, Is.Empty);
    }

    // ------------------------------------------------------- Horizontal wheel

    [AvaloniaTest]
    [TestCase("tracking")]
    [TestCase("x10")]
    public void The_horizontal_wheel_is_reported_as_buttons_66_and_67_to_a_tracking_application(string mode)
    {
        using var mouse = new Mouse();
        mouse.Write(mode == "x10" ? "\x1b[?9h" : Track);
        mouse.WheelXY(1, 0);
        mouse.WheelXY(-1, 0);
        Assert.That(mouse.Sent, Is.EqualTo(mode == "x10" ? "" : "\x1b[<66;1;1M\x1b[<67;1;1M"));
    }

    [AvaloniaTest]
    public void On_the_alternate_screen_the_horizontal_wheel_sends_left_and_right_keys()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.WheelXY(1, 0);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[D\x1b[D\x1b[D"));
        mouse.WheelXY(-1, 0);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[D\x1b[D\x1b[D\x1b[C\x1b[C\x1b[C"));
    }

    [AvaloniaTest]
    public void A_diagonal_stroke_sends_both_axes()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.WheelXY(-1, 1);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A\x1b[A\x1b[A\x1b[C\x1b[C\x1b[C"));
    }

    [AvaloniaTest]
    public void Each_axis_keeps_its_own_fractions()
    {
        using var mouse = new Mouse();
        mouse.Write(AltScreen);
        mouse.WheelXY(0, .25);   // three quarters of a key up
        mouse.WheelXY(.25, 0);   // and three quarters of a key left, which must not add to it
        Assert.That(mouse.Sent, Is.Empty);
        mouse.WheelXY(0, .25);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A"));
        mouse.WheelXY(.25, 0);
        Assert.That(mouse.Sent, Is.EqualTo("\x1b[A\x1b[D"));
    }

    [AvaloniaTest]
    public void A_locked_keyboard_drops_horizontal_alternate_scroll_keys_too()
    {
        using var mouse = new Mouse();
        mouse.View.Terminal.Options.KeyboardActionModeAllowed = true;
        mouse.Write(AltScreen + "\x1b[2h");
        mouse.WheelXY(1, 0);
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase("tracking")]
    [TestCase("alternate")]
    public void A_zero_multiplier_consumes_a_horizontal_wheel_this_view_would_use(string mode)
    {
        using var mouse = new Mouse();
        mouse.Write(mode == "tracking" ? Track : AltScreen);
        mouse.View.PointerOptions = new() { MouseScrollMultiplier = 0 };
        Assert.That(mouse.WheelXY(1, 0).Handled, Is.True);
        Assert.That(mouse.Sent, Is.Empty);
    }

    [AvaloniaTest]
    public void An_unused_horizontal_wheel_is_left_unhandled_for_an_enclosing_scroller()
    {
        using var mouse = new Mouse();
        var before = mouse.FillScrollback();
        var args = mouse.WheelXY(1, 0);
        Assert.That(args.Handled, Is.False);
        Assert.That(mouse.Sent, Is.Empty);
        Assert.That(mouse.View.ViewportY, Is.EqualTo(before));

        mouse.Write(AltScreen);
        Assert.That(mouse.WheelXY(1, 0).Handled, Is.True);
    }

    private sealed class Mouse : IDisposable
    {
        private readonly Window _window;
        private readonly Pointer _pointer = new(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        public TerminalView View { get; } = new() { Process = "" };
        public string Sent { get; private set; } = "";
        public string Selected => View.Terminal.Selection.GetSelectionText().TrimEnd();

        public Mouse(bool connected = true)
        {
            // Pinned so alternate-scroll expectations hold on every platform; Windows' value of one
            // and the platform default have tests of their own.
            View.AlternateScrollKeysPerNotch = 3;
            _window = TerminalHost.Show(View);
            _window.UpdateLayout();
            if (connected)
                View.AttachConnection(new RecordingConnection());
            View.Focus();
            View.InputSent += (_, text) => Sent += text;
        }

        public void Dispose() => _window.Close();

        public void Write(string text)
        {
            View.Terminal.Write(text);
            Dispatcher.UIThread.RunJobs();
        }

        public int FillScrollback()
        {
            Write(string.Concat(Enumerable.Repeat("hello world\r\n", View.Terminal.Rows + 30)));
            Assert.That(View.ViewportY, Is.GreaterThan(10));
            return View.ViewportY;
        }

        public void Click(ulong time, int count = 1, double x = 1, KeyModifiers keys = default)
        {
            Press(keys, time, count, x);
            Release(keys, x);
        }

        public void Press(KeyModifiers keys = default, ulong time = 0, int count = 1, double x = 1, Pointer? pointer = null) =>
            View.RaiseEvent(new PointerPressedEventArgs(View, pointer ?? _pointer, View, new Point(x, 1), time,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                keys, count));

        public void Release(KeyModifiers keys = default, double x = 1, Pointer? pointer = null) =>
            View.RaiseEvent(new PointerReleasedEventArgs(View, pointer ?? _pointer, View, new Point(x, 1), 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                keys, MouseButton.Left));

        public Window Window => _window;

        // Avalonia routes changes between the first down and last up as moves.
        public void Chord(PointerUpdateKind kind, KeyModifiers keys, double column = 0, bool leftHeld = true,
            RawInputModifiers other = RawInputModifiers.RightMouseButton)
        {
            var state = other;
            if (leftHeld)
                state |= RawInputModifiers.LeftMouseButton;
            var point = new Point(View.GutterWidth + (column + .5) * View.CharWidth, 1);
            View.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, View, _pointer, View,
                point, 0, new PointerPointProperties(state, kind), keys));
        }

        public void Button(MouseButton button, bool down, bool otherHeld)
        {
            var left = button == MouseButton.Left;
            var state = otherHeld
                ? (left ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton)
                : RawInputModifiers.None;
            if (down)
            {
                state |= left ? RawInputModifiers.LeftMouseButton : RawInputModifiers.RightMouseButton;
                var kind = left ? PointerUpdateKind.LeftButtonPressed : PointerUpdateKind.RightButtonPressed;
                View.RaiseEvent(new PointerPressedEventArgs(View, _pointer, View, new Point(1, 1), 0,
                    new PointerPointProperties(state, kind), KeyModifiers.None));
            }
            else
            {
                var kind = left ? PointerUpdateKind.LeftButtonReleased : PointerUpdateKind.RightButtonReleased;
                View.RaiseEvent(new PointerReleasedEventArgs(View, _pointer, View, new Point(1, 1), 0,
                    new PointerPointProperties(state, kind), KeyModifiers.None, button));
            }
        }

        public void ButtonClick(MouseButton button, KeyModifiers keys = default)
        {
            bool right = button == MouseButton.Right;
            var pressed = new PointerPointProperties(
                right ? RawInputModifiers.RightMouseButton : RawInputModifiers.MiddleMouseButton,
                right ? PointerUpdateKind.RightButtonPressed : PointerUpdateKind.MiddleButtonPressed);
            var released = new PointerPointProperties(RawInputModifiers.None,
                right ? PointerUpdateKind.RightButtonReleased : PointerUpdateKind.MiddleButtonReleased);
            View.RaiseEvent(new PointerPressedEventArgs(View, _pointer, View, new Point(1, 1), 0, pressed, keys));
            View.RaiseEvent(new PointerReleasedEventArgs(View, _pointer, View, new Point(1, 1), 0, released, keys, button));
        }

        public void UnrelatedRelease(bool otherPointer)
        {
            var pointer = otherPointer ? new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, false) : _pointer;
            var button = otherPointer ? MouseButton.Left : MouseButton.Right;
            var kind = otherPointer ? PointerUpdateKind.LeftButtonReleased : PointerUpdateKind.RightButtonReleased;
            View.RaiseEvent(new PointerReleasedEventArgs(View, pointer, View, new Point(1, 1), 0,
                new PointerPointProperties(RawInputModifiers.None, kind), KeyModifiers.None, button) { Handled = true });
        }

        public void LoseCapture(Pointer? pointer = null) => View.RaiseEvent(new PointerCaptureLostEventArgs(View, pointer ?? _pointer));

        public void Move(KeyModifiers keys = default, bool drag = false, double x = 1, Pointer? pointer = null) =>
            View.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, View, pointer ?? _pointer, View,
                new Point(x, 1), 0, new PointerPointProperties(drag ? RawInputModifiers.LeftMouseButton :
                    RawInputModifiers.None, PointerUpdateKind.Other), keys));

        public void Wheel(double delta, KeyModifiers keys = default) => WheelXY(0, delta, keys);

        /// <summary>A wheel event on both axes; positive X is a scroll to the left, as Avalonia reports it.</summary>
        public PointerWheelEventArgs WheelXY(double x, double y, KeyModifiers keys = default)
        {
            var args = new PointerWheelEventArgs(View, _pointer, View, new Point(1, 1), 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), keys, new Vector(x, y));
            View.RaiseEvent(args);
            return args;
        }
    }
}
