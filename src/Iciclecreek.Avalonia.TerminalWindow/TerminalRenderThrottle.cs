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
        private static Dispatcher? _frameDispatcher;   // the dispatcher the scheduled frame belongs to
        private static DispatcherTimer? _delayTimer;
        private static DateTime _lastFrame = DateTime.MinValue;

        // Cached so the immediate path posts no per-frame closure: the owning dispatcher rides as the state.
        private static readonly System.Threading.SendOrPostCallback FlushPosted = state => Flush((Dispatcher)state!);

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
            //
            // A frame counts as scheduled only on the dispatcher it was scheduled on. When Dispatcher.UIThread
            // is replaced while a frame is pending -- Avalonia.Headless replaces it between tests unless an
            // assembly opts out -- that frame's post or timer never runs, and a flag read on its own would
            // stay true and turn every later request away. So a request on a different dispatcher schedules a
            // fresh frame, and the stale one, if it ever runs, finds it is no longer the owner (see Flush).
            //
            // The dispatcher is read inside the lock. Read before it, a request could take the OLD dispatcher,
            // stall, and then -- after a request on the replacement had claimed the frame -- hand ownership
            // back to the old one: a frame that never runs, and a batch the replacement then refuses.
            Dispatcher dispatcher;
            bool schedule;
            lock (Pending)
            {
                dispatcher = Dispatcher.UIThread;
                Pending.Add(control);
                schedule = !_frameScheduled || _frameDispatcher != dispatcher;
                if (schedule)
                {
                    _frameScheduled = true;
                    _frameDispatcher = dispatcher;
                }
            }

            if (schedule)
                ScheduleFrame(dispatcher);
        }

        private static void ScheduleFrame(Dispatcher dispatcher)
        {
            // Sampled once. Read twice, a rate change landing between the comparison and the subtraction below
            // yields a NEGATIVE delay: no interval a timer can wait out, and the frame would never come.
            var interval = FrameInterval;

            var now = DateTime.UtcNow;
            var elapsed = now - _lastFrame;

            // Everything here runs at Default priority, NOT below it. During a flood of output the view posts
            // Default-priority work for nearly every chunk (the scrollbar update, OutputReceived), and the
            // dispatcher always runs a higher priority first: a flush at Input waited behind all of it, so the
            // terminal stopped repainting until the output slowed. At Default it takes its turn in order.
            if (elapsed >= interval)
            {
                dispatcher.Post(FlushPosted, dispatcher, DispatcherPriority.Default);
                return;
            }

            // Otherwise schedule a delayed flush on a reusable DispatcherTimer, which spares each frame a
            // Task.Delay timer and an async state machine; the post below still captures the delay.
            var delay = interval - elapsed;
            dispatcher.Post(() =>
            {
                // A timer belongs to the dispatcher it was created on, and one cached under a dispatcher that
                // has since been replaced never ticks again. So a cached timer is reused only while it belongs
                // to the dispatcher this frame is scheduled on.
                if (_delayTimer?.Dispatcher != dispatcher)
                {
                    _delayTimer = new DispatcherTimer(DispatcherPriority.Default, dispatcher);
                    _delayTimer.Tick += OnDelayElapsed;
                }
                _delayTimer.Interval = delay;
                _delayTimer.Start();
            }, DispatcherPriority.Default);
        }

        private static void OnDelayElapsed(object? sender, EventArgs e)
        {
            // The timer that ticked, not whatever _delayTimer holds by now.
            var timer = (DispatcherTimer)sender!;
            timer.Stop();
            Flush(timer.Dispatcher);
        }

        private static void Flush(Dispatcher owner)
        {
            Control[] batch;

            lock (Pending)
            {
                // A frame scheduled on a dispatcher that has since been replaced is not this one's to drain:
                // the replacement scheduled its own frame for the same batch (see RequestInvalidate), and a
                // stale callback clearing the flag here would leave that frame's controls with none coming.
                if (owner != _frameDispatcher)
                    return;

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