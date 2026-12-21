using Avalonia.Controls;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Iciclecreek.Terminal
{

    /// <summary>
    /// Synchronizes control invalidation to a target frame rate, so all terminals get invalidated together.
    /// </summary>
    public static class TerminalRenderThrottle
    {
        // Held as a rate rather than an interval because a rate is the unit the tradeoff is actually reasoned
        // about in: below roughly 30 FPS a busy `tail -f` visibly stutters, and above it the extra frames cost
        // UI-thread time to buy detail nobody reading text can perceive. 30 is the default for that reason.
        private const int DefaultFrameRate = 30;

        // 1000 FPS is a one millisecond interval, which is "effectively unthrottled" rather than a rate anyone
        // renders at. It exists as a ceiling so the setter has something to reject other than zero.
        private const int MaxFrameRate = 1000;

        private static int _targetFrameRate = DefaultFrameRate;

        /// <summary>
        /// Gets or sets the target frame rate, in frames per second, at which pending terminals are invalidated.
        /// Defaults to 30.
        /// </summary>
        /// <remarks>
        /// <para>Global rather than per-terminal, which is the whole point of this class: every terminal repaints
        /// on the SAME frame, so a window hosting four of them does one invalidation pass and not four staggered
        /// ones. A per-control rate would need a deadline per control and would give up exactly that.</para>
        /// <para>Raise it for a smoother repaint on a high-refresh display; lower it to hand UI-thread time back
        /// to the rest of the app, since a terminal streaming build output at 10 FPS is still perfectly readable
        /// and costs a third of the invalidations.</para>
        /// <para>Takes effect from the next frame scheduled. A frame already in flight completes at the rate that
        /// was in force when it was scheduled, so a change can take up to one old interval to be visible.</para>
        /// <para>Safe to set from any thread — the PTY read thread included, which is where
        /// <see cref="RequestInvalidate"/> is called from.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 or greater than 1000.</exception>
        public static int TargetFrameRate
        {
            get => Volatile.Read(ref _targetFrameRate);
            set
            {
                if (value < 1 || value > MaxFrameRate)
                    throw new ArgumentOutOfRangeException(nameof(value), value,
                        $"Frame rate must be between 1 and {MaxFrameRate} frames per second.");

                Volatile.Write(ref _targetFrameRate, value);
            }
        }

        // Derived per use rather than cached beside the rate: an int write is atomic where a TimeSpan write is
        // not, so storing only the rate is what lets the setter above skip a lock.
        private static TimeSpan FrameInterval => TimeSpan.FromSeconds(1.0 / Volatile.Read(ref _targetFrameRate));

        // Controls waiting to be invalidated
        private static readonly HashSet<Control> Pending = new();

        // State
        private static bool _frameScheduled;
        private static DispatcherTimer? _delayTimer;
        private static DateTime _lastFrame = DateTime.MinValue;

        /// <summary>
        /// Request that a control be invalidated on the next coordinated frame.
        /// </summary>
        public static void RequestInvalidate(this Control control)
        {
            if (control == null)
                return;

            // The set and the flag move together, under the one lock. Read outside it, the flag loses a
            // race that drops a frame: a caller can see it TRUE, decline to schedule, and only then add to
            // Pending — after Flush has already cleared the flag and drained the set. The control is then
            // queued with no frame coming, and the screen keeps whatever it last painted until something
            // else happens to request another. That is the last frame of a burst, which is the one that
            // matters: output stops, and the terminal is left showing text the buffer no longer has.
            bool schedule;
            lock (Pending)
            {
                Pending.Add(control);
                schedule = !_frameScheduled;
                if (schedule)
                    _frameScheduled = true;
            }

            if (schedule)
                ScheduleFrame();
        }

        private static void ScheduleFrame()
        {
            // Sampled once. Read twice, a rate change landing between the comparison and the subtraction below
            // yields a NEGATIVE delay: no interval a timer can wait out, and the frame would never come.
            var interval = FrameInterval;

            var now = DateTime.UtcNow;
            var elapsed = now - _lastFrame;

            // Flushes run at Input priority, one step below Default, so the dispatcher handles pending OS input
            // (a Ctrl+C, a click) before a flush queued during a flood of output. Flush itself only invalidates;
            // the repaint it leads to still runs at Render, above both.
            if (elapsed >= interval)
            {
                Dispatcher.UIThread.Post(Flush, DispatcherPriority.Input);
                return;
            }

            // Otherwise schedule a delayed flush on a reusable DispatcherTimer, which spares each frame a
            // Task.Delay timer and an async state machine; the post below still captures the delay.
            var delay = interval - elapsed;
            Dispatcher.UIThread.Post(() =>
            {
                // A timer belongs to the dispatcher it was created on. When Dispatcher.UIThread is replaced --
                // Avalonia.Headless replaces it between tests unless an assembly opts out -- a timer cached under
                // the old one never ticks again: _frameScheduled stays true and no terminal repaints for the rest
                // of the process. So a cached timer is reused only while it belongs to the current dispatcher.
                if (_delayTimer?.Dispatcher != Dispatcher.UIThread)
                {
                    _delayTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher.UIThread);
                    _delayTimer.Tick += OnDelayElapsed;
                }
                _delayTimer.Interval = delay;
                _delayTimer.Start();
            }, DispatcherPriority.Input);
        }

        private static void OnDelayElapsed(object? sender, EventArgs e)
        {
            // The timer that ticked, not whatever _delayTimer holds by now.
            ((DispatcherTimer)sender!).Stop();
            Flush();
        }

        private static void Flush()
        {
            Control[] batch;

            lock (Pending)
            {
                // Cleared HERE, with the drain. Clearing it first leaves a window in which a request sees a
                // frame still scheduled, adds itself, and is then thrown away by the very drain it was
                // racing.
                _frameScheduled = false;
                _lastFrame = DateTime.UtcNow;

                if (Pending.Count == 0)
                    return;

                batch = new Control[Pending.Count];
                Pending.CopyTo(batch);
                Pending.Clear();
            }

            // Outside the lock: invalidation is UI work and a request arriving from the read task should
            // not be made to wait on it.
            foreach (var control in batch)
                control.InvalidateVisual();
        }
    }
}