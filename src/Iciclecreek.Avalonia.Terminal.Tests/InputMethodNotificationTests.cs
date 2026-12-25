using System.Diagnostics;
using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Threading;
using NUnit.Framework;

namespace Iciclecreek.Terminal.Tests;

/// <summary>What output tells the input method, which caches the cursor rectangle until told again.</summary>
[TestFixture]
public class InputMethodNotificationTests
{
    private static bool PumpUntil(Func<bool> done, int milliseconds = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < milliseconds)
        {
            // RunJobs promotes due timers only after it executes a job, so give it one to execute.
            Dispatcher.UIThread.Post(static () => { });
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        return done();
    }

    [AvaloniaTest]
    public void The_last_output_of_a_burst_reaches_the_input_method()
    {
        var view = new TerminalView { Process = "" };
        var window = TerminalHost.Show(view);
        var connection = new PushConnection();
        try
        {
            view.AttachConnection(connection);
            view.Focus();
            var args = new TextInputMethodClientRequestedEventArgs
            {
                RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
            };
            view.RaiseEvent(args);
            var client = args.Client!;

            var told = new List<Rect>();
            var texts = 0;
            client.CursorRectangleChanged += (_, _) => told.Add(client.CursorRectangle);
            client.SurroundingTextChanged += (_, _) => texts++;

            var clock = Stopwatch.StartNew();
            connection.Push("a");
            Assert.That(PumpUntil(() => told.Count == 1), Is.True, "the first chunk");

            // Well inside the interval that began with the first, and nothing follows it.
            const int chunks = 10;
            for (var i = 0; i < chunks; i++)
            {
                connection.Push("b");
                var column = i + 2;
                Assert.That(PumpUntil(() => view.Terminal.Buffer.X == column), Is.True);
            }

            Assert.That(PumpUntil(() => told[^1] == client.CursorRectangle), Is.True,
                "the input method was left with the cursor position from before the last output");
            Assert.That(told[0], Is.Not.EqualTo(told[^1]));
            // Bounded by time, not by the chunk count, which a slow machine could reach legitimately.
            var interval = TimeSpan.FromMilliseconds(100);
            Assert.That(told.Count, Is.AtMost(1 + (int)(clock.Elapsed / interval)), "still rate limited");
            Assert.That(texts, Is.EqualTo(told.Count));
        }
        finally
        {
            connection.Done();
            window.Close();
        }
    }
}
