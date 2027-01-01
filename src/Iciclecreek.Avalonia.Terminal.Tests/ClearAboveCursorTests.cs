using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using NUnit.Framework;
using XTerm.Buffer;

namespace Iciclecreek.Terminal.Tests;

/// <summary>
/// <see cref="TerminalView.ClearAboveCursor"/>: the clear a host offers while a program is still running,
/// which drops the old output but keeps the row the program is on.
/// </summary>
/// <remarks>
/// Output is written straight into the emulator, with no process attached, so every row is placed exactly
/// and nothing else writes while a test looks.
/// </remarks>
[TestFixture]
public class ClearAboveCursorTests
{
    private const string Esc = "\u001b";
    private const string St = Esc + "\\";
    private const int CellPixelWidth = 2;
    private const int CellPixelHeight = 3;

    private static (TerminalControl control, TerminalView view, Window window) Realised()
    {
        var control = new TerminalControl { Process = "" };
        var window = TerminalHost.Show(control);
        window.UpdateLayout();
        return (control, control.View(), window);
    }

    /// <summary>
    /// Fills the scrollback with <paramref name="history"/> lines, blanks the screen (the scrollback stays),
    /// writes each of <paramref name="rows"/> on its own screen row, and parks the cursor.
    /// </summary>
    private static void Lay(TerminalView view, int history, string?[] rows, int cursorRow, int cursorCol)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < history; i++)
            sb.Append($"history {i}\r\n");
        sb.Append($"{Esc}[H{Esc}[2J");
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i] != null)
                sb.Append($"{Esc}[{i + 1};1H{rows[i]}");
        }
        sb.Append($"{Esc}[{cursorRow + 1};{cursorCol + 1}H");
        view.Terminal.Write(sb.ToString());
    }

    private static string ScreenRow(TerminalView view, int row)
    {
        var buffer = view.Terminal.Buffer;
        return LineText(buffer.GetLine(buffer.YBase + row));
    }

    private static string LineText(BufferLine? line)
    {
        if (line == null)
            return string.Empty;
        var sb = new StringBuilder(line.Length);
        for (int x = 0; x < line.Length; x++)
            sb.Append(string.IsNullOrEmpty(line[x].Content) ? " " : line[x].Content);
        return sb.ToString().TrimEnd();
    }

    private static string AllText(TerminalView view)
    {
        var buffer = view.Terminal.Buffer;
        var sb = new StringBuilder();
        for (int y = 0; y < buffer.Length; y++)
            sb.Append(LineText(buffer.GetLine(y))).Append('\n');
        return sb.ToString();
    }

    [AvaloniaTest]
    public void Scrollback_and_rows_above_the_cursor_go_and_the_rest_moves_up_in_order()
    {
        var (control, view, window) = Realised();
        try
        {
            Lay(view, 80, ["above 0", "above 1", "above 2", "cursor row", "below 1", null, "below 3"], 3, 5);
            Assert.That(view.MaxScrollback, Is.GreaterThan(0), "sanity: there is scrollback to erase");

            control.ClearAboveCursor();   // through the forwarder a host calls

            var buffer = view.Terminal.Buffer;
            Assert.That(view.MaxScrollback, Is.Zero);
            Assert.That(buffer.YBase, Is.Zero);
            Assert.That(ScreenRow(view, 0), Is.EqualTo("cursor row"));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("below 1"));
            Assert.That(ScreenRow(view, 2), Is.Empty);
            Assert.That(ScreenRow(view, 3), Is.EqualTo("below 3"));
            for (int row = 4; row < view.Terminal.Rows; row++)
                Assert.That(ScreenRow(view, row), Is.Empty, $"row {row}");
            Assert.That((buffer.X, buffer.Y), Is.EqualTo((5, 0)), "the cursor keeps its column on the first row");
            Assert.That(AllText(view), Does.Not.Contain("history").And.Not.Contain("above"));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// A row just filled to its last column leaves the next character due on the row below. The clear
    /// keeps that: cancelling it would have the next character overwrite the last column instead.
    /// </summary>
    [AvaloniaTest]
    public void A_pending_wrap_survives_so_the_next_character_starts_the_next_row()
    {
        var (_, view, window) = Realised();
        try
        {
            var cols = view.Terminal.Cols;
            Lay(view, 0, ["a", "b"], 2, 0);
            view.Terminal.Write(new string('C', cols));
            Assert.That(view.Terminal.Buffer.PendingWrap, Is.True, "sanity: a wrap is pending");

            view.ClearAboveCursor();
            view.Terminal.Write("Z");

            Assert.That(ScreenRow(view, 0), Is.EqualTo(new string('C', cols)));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("Z"));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Where the shell's input begins is remembered as an absolute row, so it moves with its row, and is
    /// forgotten when its row was deleted.
    /// </summary>
    [AvaloniaTest]
    public void The_remembered_input_start_moves_with_its_row()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 20, ["a", "b", "c"], 3, 0);
            view.Terminal.Write($"$ {Esc}]133;B{St}");
            Assert.That(view.InputStart, Is.EqualTo((view.Terminal.Buffer.YBase + 3, 2)), "sanity");

            view.ClearAboveCursor();

            Assert.That(view.InputStart, Is.EqualTo((0, 2)));

            Lay(view, 0, ["a", $"$ {Esc}]133;B{St}", "output"], 3, 0);
            view.ClearAboveCursor();
            Assert.That(view.InputStart.Row, Is.EqualTo(-1), "its row was deleted");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Output_written_afterwards_continues_on_the_cursor_row()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 50, ["a", "b", "prompt> ", "tail"], 2, 8);

            view.ClearAboveCursor();
            view.Terminal.Write($"typed\r\n{Esc}[2Knext");

            Assert.That(ScreenRow(view, 0), Is.EqualTo("prompt> typed"));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("next"), "a line feed still lands on the row below");
            Assert.That(view.Terminal.Buffer.Y, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The rows below keep their attributes, and the rows added at the bottom are blank in the default
    /// colours even though the program has a background colour set: a scroll would have used it.
    /// </summary>
    [AvaloniaTest]
    public void Rows_below_keep_their_colours_and_new_rows_are_blank_in_default_colours()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 0, ["x", "y", "z", "cursor", $"{Esc}[31mred{Esc}[0m"], 3, 0);
            var red = view.Terminal.Buffer.GetLine(4)![0].Attributes;
            Assert.That(red == AttributeData.Default, Is.False, "sanity: the row below is coloured");
            view.Terminal.Write($"{Esc}[44m");   // left set, as a program drawing a blue band would

            view.ClearAboveCursor();

            var buffer = view.Terminal.Buffer;
            Assert.That(ScreenRow(view, 1), Is.EqualTo("red"));
            Assert.That(buffer.GetLine(1)![0].Attributes == red, Is.True, "the red moved with its row");
            var rows = view.Terminal.Rows;
            for (int row = rows - 3; row < rows; row++)
            {
                var line = buffer.GetLine(row)!;
                for (int x = 0; x < line.Length; x++)
                    Assert.That(line[x].Attributes == AttributeData.Default, Is.True, $"row {row} col {x}");
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Nothing_changes_on_the_alternate_screen()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 60, ["normal"], 0, 6);
            var normalMax = view.Terminal.Buffer.YBase;
            view.Terminal.Write($"{Esc}[?1049h{Esc}[1;1Halt 0{Esc}[2;1Halt 1{Esc}[3;1Halt cursor{Esc}[3;4H");
            view.Terminal.Selection.StartSelection(0, 0);
            view.Terminal.Selection.UpdateSelection(3, 1);
            var before = AllText(view);

            view.ClearAboveCursor();

            Assert.That(AllText(view), Is.EqualTo(before));
            Assert.That((view.Terminal.Buffer.X, view.Terminal.Buffer.Y), Is.EqualTo((3, 2)));
            Assert.That(view.Terminal.Selection.HasSelection, Is.True, "the selection too");

            view.Terminal.Write($"{Esc}[?1049l");
            Assert.That(view.Terminal.Buffer.YBase, Is.EqualTo(normalMax), "the normal screen's scrollback too");
            Assert.That(AllText(view), Does.Contain("history 0"));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The rows above the cursor go even when the program has a region set, and the region, the margins and
    /// origin mode are exactly as the program left them. Text outside the margins moves too: whole rows
    /// are deleted, not a box inside the margins.
    /// </summary>
    [AvaloniaTest]
    public void The_scroll_region_margins_and_origin_mode_are_kept()
    {
        var (_, view, window) = Realised();
        try
        {
            var rows = new string?[10];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = $"L{i} row {i}";
            Lay(view, 40, rows, 0, 0);
            view.Terminal.Write($"{Esc}[5;20r{Esc}[?69h{Esc}[3;40s{Esc}[?6h{Esc}[4;3H");
            var buffer = view.Terminal.Buffer;
            int y0 = buffer.Y, x0 = buffer.X;
            Assert.That(y0, Is.GreaterThan(4), "sanity: the cursor is inside the region, below its top");
            var cursorRowText = ScreenRow(view, y0);

            view.ClearAboveCursor();

            Assert.That(ScreenRow(view, 0), Is.EqualTo(cursorRowText));
            Assert.That(ScreenRow(view, 1), Is.EqualTo($"L{y0 + 1} row {y0 + 1}"));
            Assert.That((buffer.X, buffer.Y), Is.EqualTo((x0, 0)));
            Assert.That((buffer.ScrollTop, buffer.ScrollBottom), Is.EqualTo((4, 19)));
            Assert.That((buffer.ScrollLeft, buffer.ScrollRight), Is.EqualTo((2, 39)));
            Assert.That(view.Terminal.OriginMode, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_saved_cursor_moves_up_with_its_row_and_stays_on_the_screen()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 0, ["r0"], 10, 3);
            view.Terminal.Write($"{Esc}7{Esc}[5;1H");   // saved at row 10, cursor now on row 4

            view.ClearAboveCursor();

            Assert.That(view.Terminal.Buffer.SavedCursorState.Y, Is.EqualTo(6));
            view.Terminal.Write($"{Esc}8");
            Assert.That((view.Terminal.Buffer.X, view.Terminal.Buffer.Y), Is.EqualTo((3, 6)));

            // Saved on a row that is deleted: onto the first row rather than off the top.
            Lay(view, 0, ["r0"], 2, 1);
            view.Terminal.Write($"{Esc}7{Esc}[5;1H");
            view.ClearAboveCursor();
            Assert.That(view.Terminal.Buffer.SavedCursorState.Y, Is.Zero);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// A cursor row that continued a wrapped line loses its wrap flag, because the row it continued is
    /// gone; a reflow afterwards then treats it as the start of a line.
    /// </summary>
    [AvaloniaTest]
    public void A_wrapped_cursor_row_no_longer_continues_the_deleted_row()
    {
        var (_, view, window) = Realised();
        try
        {
            var cols = view.Terminal.Cols;
            Lay(view, 0, [null, null, new string('A', cols) + "BBBBB"], 3, 5);
            var buffer = view.Terminal.Buffer;
            Assert.That(buffer.GetLine(3)!.IsWrapped, Is.True, "sanity: the cursor row is a continuation");

            view.ClearAboveCursor();

            Assert.That(ScreenRow(view, 0), Is.EqualTo("BBBBB"));
            Assert.That(buffer.GetLine(0)!.IsWrapped, Is.False);

            view.Terminal.Resize(cols + 10, view.Terminal.Rows);
            Assert.That(ScreenRow(view, 0), Is.EqualTo("BBBBB"), "wider");
            view.Terminal.Resize(cols - 10, view.Terminal.Rows);
            Assert.That(ScreenRow(view, 0), Is.EqualTo("BBBBB"), "narrower");
            Assert.That(AllText(view), Does.Not.Contain("A"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Prompt_marks_and_links_below_the_cursor_move_with_their_rows()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 20, ["x", "cursor", null, $"{Esc}]133;A{St}mark$",
                           $"{Esc}]8;;https://example.com{St}click{Esc}]8;;{St}"], 1, 0);
            var buffer = view.Terminal.Buffer;
            Assert.That(buffer.GetLine(buffer.YBase + 3)!.HasMarks, Is.True, "sanity: the row has a mark");
            Assert.That(buffer.GetLine(buffer.YBase + 4)!.HasLinks, Is.True, "sanity: the row has a link");

            view.ClearAboveCursor();

            Assert.That(ScreenRow(view, 2), Is.EqualTo("mark$"));
            Assert.That(buffer.GetLine(2)!.HasMarks, Is.True);
            Assert.That(ScreenRow(view, 3), Is.EqualTo("click"));
            Assert.That(buffer.GetLine(3)!.TryGetLinkAt(0, out var link), Is.True);
            Assert.That(link.Url, Is.EqualTo("https://example.com"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_cursor_already_on_the_first_row_still_erases_the_scrollback()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 60, ["first", "second"], 0, 3);
            Assert.That(view.MaxScrollback, Is.GreaterThan(0));

            view.ClearAboveCursor();

            Assert.That(view.MaxScrollback, Is.Zero);
            Assert.That(ScreenRow(view, 0), Is.EqualTo("first"));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("second"));
            Assert.That((view.Terminal.Buffer.X, view.Terminal.Buffer.Y), Is.EqualTo((3, 0)));
            Assert.That(AllText(view), Does.Not.Contain("history"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Without_scrollback_the_cursor_on_the_first_row_changes_nothing()
    {
        var (_, view, window) = Realised();
        try
        {
            view.BufferSize = 0;
            Lay(view, 0, ["first", "second"], 0, 2);
            var before = AllText(view);

            view.ClearAboveCursor();

            Assert.That(AllText(view), Is.EqualTo(before));
            Assert.That((view.Terminal.Buffer.X, view.Terminal.Buffer.Y), Is.EqualTo((2, 0)));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// With no scrollback at all the rows above still go, are counted as trimmed like any other clear
    /// (so row-keyed state follows), and the buffer is left with no scrollback.
    /// </summary>
    [AvaloniaTest]
    public void Without_scrollback_the_rows_above_are_deleted_and_counted()
    {
        var (_, view, window) = Realised();
        try
        {
            view.BufferSize = 0;
            Lay(view, 50, ["a", "b", "c", "d", "cursor", "after"], 4, 1);
            var buffer = view.Terminal.Buffer;
            Assert.That(buffer.YBase, Is.Zero, "sanity: no scrollback");
            var trimmed = buffer.TrimmedLines;

            view.ClearAboveCursor();

            Assert.That(ScreenRow(view, 0), Is.EqualTo("cursor"));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("after"));
            Assert.That(buffer.TrimmedLines - trimmed, Is.EqualTo(4));
            Assert.That(buffer.Lines.MaxLength, Is.EqualTo(view.Terminal.Rows), "still no scrollback");
            Assert.That(buffer.YBase, Is.Zero);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_view_scrolled_up_ends_at_the_bottom_following_output()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 200, ["a", "cursor"], 1, 0);
            view.ViewportY = 0;
            Assert.That(view.IsFollowingTail, Is.False, "sanity: scrolled up");

            view.ClearAboveCursor();

            Assert.That(view.ViewportY, Is.EqualTo(view.MaxScrollback));
            Assert.That(view.IsFollowingTail, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_selection_is_cleared()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 30, ["a", "b", "c", "cursor", "below"], 3, 0);
            view.Terminal.Selection.StartSelection(0, 3);
            view.Terminal.Selection.UpdateSelection(4, 4);
            Assert.That(view.Terminal.Selection.HasSelection, Is.True);

            view.ClearAboveCursor();

            Assert.That(view.Terminal.Selection.HasSelection, Is.False);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Hits on deleted rows go; hits on the rows that are left point at where those rows are now, and
    /// stepping through them still works.
    /// </summary>
    [AvaloniaTest]
    public void Search_results_follow_their_rows()
    {
        var (_, view, window) = Realised();
        try
        {
            view.Terminal.Write("needle in history\r\n");
            Lay(view, 80, ["x", "needle above", "y", "z", "needle cursor", "w", "needle below"], 4, 0);
            Assert.That(view.FindInBuffer("needle"), Is.EqualTo(4), "sanity");

            view.ClearAboveCursor();

            var search = view.SearchResults!;
            Assert.That(view.SearchHitCount, Is.EqualTo(2));
            Assert.That(search.HitsOnRow(0).Length, Is.EqualTo(1), "the cursor row, now the first");
            Assert.That(search.HitsOnRow(2).Length, Is.EqualTo(1), "the row below, two rows down");
            Assert.That(view.FindNext(), Is.True);
            Assert.That(view.FindNext(), Is.True);
            Assert.That(view.SearchCurrentIndex, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Every_picture_on_the_screen_goes_above_and_below_the_cursor()
    {
        var (_, view, window) = Realised();
        try
        {
            view.Terminal.Options.CellWidthPixels = CellPixelWidth;
            view.Terminal.Options.CellHeightPixels = CellPixelHeight;
            var pixels = Convert.ToBase64String(new byte[4 * 6 * 4]);
            var kitty = $"{Esc}_Ga=T,f=32,s=4,v=6,q=2,C=1;{pixels}{St}";
            var sixel = Esc + "P0;1;0q#0;2;100;0;0!4~-!4~" + St;
            Lay(view, 20, ["x"], 0, 0);
            view.Terminal.Write($"{Esc}[2;1H{kitty}{Esc}[9;1H{sixel}{Esc}[12;1H{kitty}{Esc}[6;1H");
            var buffer = view.Terminal.Buffer;
            Assert.That(buffer.GetLine(1)!.HasImages, Is.True, "sanity: a Kitty picture above the cursor");
            Assert.That(buffer.GetLine(8)!.HasImages, Is.True, "sanity: a Sixel picture below it");
            Assert.That(buffer.GetLine(11)!.HasImages, Is.True, "sanity: a Kitty picture below it");

            view.ClearAboveCursor();

            for (int y = 0; y < buffer.Length; y++)
                Assert.That(buffer.GetLine(y)!.HasImages, Is.False, $"row {y} still shows a picture");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// A Kitty image arriving in chunks, half sent when the clear runs: the stored transfer is not touched,
    /// so the rest of it completes and the picture appears at the cursor.
    /// </summary>
    [AvaloniaTest]
    public void A_chunked_Kitty_transfer_in_flight_still_completes()
    {
        var (_, view, window) = Realised();
        try
        {
            view.Terminal.Options.CellWidthPixels = CellPixelWidth;
            view.Terminal.Options.CellHeightPixels = CellPixelHeight;
            var pixels = Convert.ToBase64String(new byte[4 * 6 * 4]);
            Lay(view, 20, ["a", "b", "c"], 3, 0);
            view.Terminal.Write($"{Esc}_Ga=T,f=32,s=4,v=6,i=7,q=2,C=1,m=1;{pixels[..64]}{St}");

            view.ClearAboveCursor();
            view.Terminal.Write($"{Esc}_Gm=0;{pixels[64..]}{St}");

            Assert.That(view.Terminal.Buffer.GetLine(0)!.TryGetImageAt(0, out _), Is.True,
                "the completed transfer is placed at the cursor, now on the first row");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Scrollback rows packed into XTerm.NET's compact form are erased like any other. Packing arrives
    /// with XTerm.NET 3.0.8, so on an older package there is nothing to pack and this reports Ignored.
    /// </summary>
    [AvaloniaTest]
    public void Packed_scrollback_rows_are_erased_like_any_other()
    {
        var compact = typeof(XTerm.Terminal).GetMethod("CompactScrollback");
        if (compact == null)
            Assert.Ignore("XTerm.NET has no CompactScrollback before 3.0.8");

        var (_, view, window) = Realised();
        try
        {
            view.Terminal.Write("needle packed\r\n");
            Lay(view, 80, ["x", "needle above", "needle cursor", "below"], 2, 0);
            var packed = (int)compact!.Invoke(view.Terminal, [int.MaxValue])!;
            Assert.That(packed, Is.GreaterThan(0), "sanity: history rows were packed");
            Assert.That(view.FindInBuffer("needle"), Is.EqualTo(3));

            view.ClearAboveCursor();

            Assert.That(view.MaxScrollback, Is.Zero);
            Assert.That(ScreenRow(view, 0), Is.EqualTo("needle cursor"));
            Assert.That(ScreenRow(view, 1), Is.EqualTo("below"));
            Assert.That(AllText(view), Does.Not.Contain("packed").And.Not.Contain("history"));
            Assert.That(view.SearchHitCount, Is.EqualTo(1));
            Assert.That(view.SearchResults!.HitsOnRow(0).Length, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_hovered_link_is_forgotten()
    {
        var view = new TerminalView { Process = "" };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        window.UpdateLayout();
        try
        {
            view.AttachConnection(new RecordingConnection());
            view.Focus();
            view.Terminal.Write("see https://example.com now\r\n\r\nrunning");
            Dispatcher.UIThread.RunJobs();
            MoveTo(view, col: 10);
            Assert.That(view.HoveredLink, Is.Not.Null, "sanity: the pointer is over the link");

            view.ClearAboveCursor();

            Assert.That(view.HoveredLink, Is.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Is_harmless_before_the_emulator_exists()
    {
        Assert.DoesNotThrow(() => new TerminalView { Process = "" }.ClearAboveCursor());
        Assert.DoesNotThrow(() => new TerminalControl { Process = "" }.ClearAboveCursor());
    }

    [AvaloniaTest]
    public void Refuses_a_call_off_the_UI_thread()
    {
        var (_, view, window) = Realised();
        try
        {
            Lay(view, 20, ["a", "cursor"], 1, 0);
            // A thread of its own: waiting on a pool task can run it inline, on the UI thread.
            bool offThread = true;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                offThread = !Dispatcher.UIThread.CheckAccess();
                try { view.ClearAboveCursor(); }
                catch (Exception e) { error = e; }
            });
            thread.Start();
            thread.Join();

            Assert.That(offThread, Is.True, "sanity: the call was made off the UI thread");

            Assert.That(error, Is.InstanceOf<InvalidOperationException>());
            Assert.That(ScreenRow(view, 0), Is.EqualTo("a"), "and changes nothing");
        }
        finally { window.Close(); }
    }

    private static void MoveTo(TerminalView view, int col)
    {
        view.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, view,
            new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true), view,
            CellCentre(view, col), 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
    }

    private static global::Avalonia.Point CellCentre(TerminalView view, int col)
        => new(Math.Max(0, view.GutterWidth) + (col + 0.5) * Field(view, "_charWidth"),
               0.5 * Field(view, "_charHeight"));

    private static double Field(TerminalView view, string name)
    {
        var f = typeof(TerminalView).GetField(name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.That(f, Is.Not.Null, $"{name} has been renamed; this test needs updating");
        return Convert.ToDouble(f!.GetValue(view));
    }
}
