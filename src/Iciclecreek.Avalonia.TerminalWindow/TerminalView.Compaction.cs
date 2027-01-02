using System;
using System.Diagnostics;
using System.Threading;

namespace Iciclecreek.Terminal
{
    public partial class TerminalView
    {
        // Finishing the scrollback's compaction once output goes quiet.
        //
        // The emulator packs history rows into a compact form by itself, but only from inside Write:
        // the first write after a 50 ms pause packs up to 1,024 rows. A terminal that floods and then
        // falls silent therefore stops with nearly all of its history unpacked -- measured with 24,000
        // rows, 235 packed and 48.9 MB held at 80 columns (140 MB at 240), where packed it is 5.4 MB.
        // Terminal.CompactScrollback finishes the job, but it has Write's contract -- the writing
        // thread, or serialized with it -- and here that means _terminalLock, which only this view
        // can take.
        //
        // So once a chunk has armed it, a one-shot timer waits for output to stop, then packs in
        // bounded steps on the thread pool, taking the lock for one step at a time, until nothing is
        // left. Then it disarms and nothing runs until the next output.

        /// <summary>How long output must stop before packing starts.</summary>
        internal static readonly TimeSpan CompactionQuietPeriod = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// The most rows one step packs while holding <see cref="_terminalLock"/>. The emulator's own
        /// idle pass uses the same bound: 210-310 ns a row at 80 columns and 350-720 ns at 240, so a
        /// step holds the lock for under a millisecond at a time. That bounds one hold, not the total
        /// wait: the next step can take the lock again at once.
        /// </summary>
        internal const int CompactionStepRows = 1024;

        /// <summary>
        /// The clock the quiet period is timed on. <see cref="TimeProvider.System"/> outside tests; a
        /// test sets a fake one before the first output so it can step past the quiet period.
        /// </summary>
        internal TimeProvider CompactionClock { get; set; } = TimeProvider.System;

        /// <summary>Test seam: runs on the compacting thread before each step looks for new output.</summary>
        internal Action? BeforeCompactionStep;

        /// <summary>1 when output has arrived since the compactor last looked. Set by every chunk.</summary>
        private int _outputSinceCompactionCheck;

        /// <summary>
        /// The session a pass is armed for, or 0 when none is. Only the change from 0 schedules the
        /// timer, so exactly one pass is ever pending or running.
        /// </summary>
        private long _compactionArmedFor;

        /// <summary>A session whose pass failed. It is not armed again; see <see cref="RunCompaction"/>.</summary>
        private long _compactionFailedFor;

        private ITimer? _compactionTimer;
        private readonly object _compactionTimerGate = new();

        private int _compactionSteps;
        private long _compactionRowsPacked;

        /// <summary>How many times a step called <c>Terminal.CompactScrollback</c>.</summary>
        internal int CompactionSteps => Volatile.Read(ref _compactionSteps);

        /// <summary>How many rows those steps packed between them.</summary>
        internal long CompactionRowsPacked => Interlocked.Read(ref _compactionRowsPacked);

        /// <summary>Whether a pass is pending or running.</summary>
        internal bool CompactionArmed => Interlocked.Read(ref _compactionArmedFor) != 0;

        /// <summary>
        /// Called by every chunk before it takes <see cref="_terminalLock"/>: one store, so a flood
        /// pays nothing else for this. Before the lock rather than after the write so a chunk still
        /// waiting for the lock already stops a pass between its steps.
        /// </summary>
        private void NoteOutputForCompaction() => Volatile.Write(ref _outputSinceCompactionCheck, 1);

        /// <summary>
        /// Called after a chunk for <paramref name="sessionId"/> is written: arms a pass unless one is
        /// already armed for that session, which is every chunk but the first after a quiet spell.
        /// </summary>
        /// <remarks>
        /// It runs after the chunk has released the lock, so a newer session can attach and arm before
        /// it does, and this then arms for the session it came from. <see cref="RunCompaction"/> gives
        /// the newer session its pass back. Internal so a test can stage that order.
        /// </remarks>
        internal void ArmCompactionAfterOutput(long sessionId)
        {
            if (Interlocked.Read(ref _compactionArmedFor) != sessionId)
                ArmCompaction(sessionId);
        }

        /// <summary>
        /// Arms a pass for <paramref name="sessionId"/>. Also called after a re-grid: reflow restores
        /// the wrapped rows it rewrites, and narrowing restores a packed row whose text no longer fits,
        /// so a terminal that is only resized grows back and would otherwise never be packed again.
        /// </summary>
        private void ArmCompaction(long sessionId)
        {
            // The option is read here, off the hot path: turned on while idle, the next output arms.
            if (sessionId == 0 || _disposed || _terminal is not { } terminal || !terminal.Options.CompactScrollback
                || Interlocked.Read(ref _compactionFailedFor) == sessionId)
                return;

            // Armed for an older session, the pending pass simply carries on for this one.
            if (Interlocked.Exchange(ref _compactionArmedFor, sessionId) == 0)
                ScheduleCompaction();
        }

        private void ScheduleCompaction()
        {
            lock (_compactionTimerGate)
            {
                if (_disposed)
                    return;

                // Once per view, then reused: a one-shot that Change() re-aims. The state is a weak
                // reference and the callback static, so a pending timer cannot keep a closed view alive.
                _compactionTimer ??= CompactionClock.CreateTimer(
                    static state => OnCompactionTimer((WeakReference<TerminalView>)state!),
                    new WeakReference<TerminalView>(this), Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _compactionTimer.Change(CompactionQuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }

        private static void OnCompactionTimer(WeakReference<TerminalView> owner)
        {
            if (owner.TryGetTarget(out var view))
                view.RunCompaction();
        }

        /// <summary>
        /// The timer's callback: packs step by step until nothing is left, or output resumes, or the
        /// armed session ends.
        /// </summary>
        /// <remarks>
        /// <para>On the thread pool, never the UI thread, and nothing but the step itself runs under
        /// the lock -- no host code, no event, no post. Packing changes no content, so no repaint is
        /// asked for either; a row drawn from its cache before the step is what it would draw after.</para>
        /// <para>An exception here would end the process, for what is only a memory optimisation. It
        /// stops packing for that session instead, and is written to the debug output with the stack,
        /// the way a failing host callback is.</para>
        /// </remarks>
        private void RunCompaction()
        {
            long armed = 0;
            try
            {
                // Output since the last look: not quiet yet. One more period, not one per chunk.
                if (Interlocked.Exchange(ref _outputSinceCompactionCheck, 0) != 0)
                {
                    ScheduleCompaction();
                    return;
                }

                while (true)
                {
                    armed = Interlocked.Read(ref _compactionArmedFor);
                    if (armed == 0)
                        return;

                    BeforeCompactionStep?.Invoke();

                    // New output takes priority, including a chunk still waiting for the lock.
                    if (Volatile.Read(ref _outputSinceCompactionCheck) != 0)
                    {
                        ScheduleCompaction();
                        return;
                    }

                    if (CompactionStep(armed) > 0)
                        continue;

                    // Nothing left, the option is off, or the session is gone. Re-armed meanwhile for
                    // a newer session, the pass goes on for that one.
                    if (Interlocked.CompareExchange(ref _compactionArmedFor, 0, armed) != armed)
                        continue;

                    // The CompareExchange is a full fence, and it has to be. A chunk stores the output
                    // flag and then reads "armed"; this stores "not armed" and then reads the flag. A
                    // plain store followed by a load can be reordered on x64 and arm64 alike, and then
                    // each side reads the other's old value: the chunk sees a pass armed, this sees no
                    // output, and that chunk's rows are never packed. (The chunk's side is fenced by the
                    // lock it takes between the two.)
                    //
                    // A chunk arms after releasing the lock, so a stale one can overwrite the arming
                    // of a newer session, whose step this pass then refused. When the view now has
                    // another session, it gets the pass it lost. This cannot loop: ArmCompaction refuses
                    // no session, a disposed view and a failed session, and the next pass is armed for
                    // the current session, so it re-arms only if the session changes again.
                    var current = Interlocked.Read(ref _sessionId);
                    if (current != armed || Volatile.Read(ref _outputSinceCompactionCheck) != 0)
                        ArmCompaction(current);
                    return;
                }
            }
            catch (Exception ex)
            {
                if (armed != 0)
                {
                    Interlocked.Exchange(ref _compactionFailedFor, armed);

                    // A newer session that armed meanwhile found a pass pending and scheduled nothing;
                    // this pass is ending, so it schedules one for that session.
                    var current = Interlocked.CompareExchange(ref _compactionArmedFor, 0, armed);
                    if (current != armed && current != 0)
                        ScheduleCompaction();
                }
                Debug.WriteLine($"[TerminalView] scrollback compaction failed and is off for this session: {DescribeWithoutMessages(ex)}");
            }
        }

        /// <summary>
        /// One step: packs up to <see cref="CompactionStepRows"/> rows under <see cref="_terminalLock"/>.
        /// </summary>
        /// <returns>How many rows were packed, or -1 when <paramref name="sessionId"/> is no longer this
        /// view's session or the view cannot be written to.</returns>
        /// <remarks>
        /// The session is asked under the lock, which cleanup holds while it clears the session on a
        /// close, a detach or a replacement attach, so a step runs wholly before that or refuses after it.
        /// </remarks>
        internal int CompactionStep(long sessionId)
        {
            lock (_terminalLock)
            {
                if (Volatile.Read(ref _disposed) || !_emulatorReady || _terminal is not { } terminal
                    || Interlocked.Read(ref _sessionId) != sessionId)
                    return -1;

                Interlocked.Increment(ref _compactionSteps);
                var packed = terminal.CompactScrollback(CompactionStepRows);
                Interlocked.Add(ref _compactionRowsPacked, packed);
                return packed;
            }
        }

        /// <summary>Stops and drops the timer. Called by Dispose.</summary>
        private void DisposeCompaction()
        {
            lock (_compactionTimerGate)
            {
                _compactionTimer?.Dispose();
                _compactionTimer = null;
            }
            Interlocked.Exchange(ref _compactionArmedFor, 0);
        }
    }
}
