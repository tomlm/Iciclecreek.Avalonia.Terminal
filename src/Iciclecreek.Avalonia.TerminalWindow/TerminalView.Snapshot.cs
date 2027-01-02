using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using XTerm.Common;
using XTerm.Events;

namespace Iciclecreek.Terminal;

public partial class TerminalView
{
    /// <summary>
    /// Reset the emulator on the UI thread without restarting the process. Resumes tail
    /// following when enabled. Does nothing before initialisation or after disposal.
    /// </summary>
    public void ResetEmulator()
    {
        VerifyAccess();
        if (_disposed || _terminal == null)
            return;

        bool wasAlternate;
        int oldMax, newMax, oldY, newY;
        lock (_terminalLock)
        {
            wasAlternate = _terminal.IsAlternateBufferActive;
            oldMax = MaxScrollback;
            oldY = ViewportY;
            ClearPromptState();
            _terminal.Reset();
            // Reset can end a synchronized update before it clears the cells.
            Interlocked.Increment(ref _liveWriteGeneration);
            _frameCapture.InvalidateAll();
            newMax = MaxScrollback;
            newY = ViewportY;

            // Reset silently leaves the alternate screen. Queue the same notification
            // as a buffer switch, in order with switches from the next PTY chunk.
            if (wasAlternate)
                OnTerminalBufferChanged(_terminal, new TerminalEvents.BufferChangedEventArgs(BufferType.Normal));
        }

        ClearScreenSelection();
        ClearSearch();
        if (!wasAlternate)
        {
            RaiseMaxScrollbackChanged(oldMax, newMax);
            RaiseViewportYChanged(oldY, newY);
        }
        FollowTail();
        Refresh();
    }

    /// <summary>
    /// Capture rows and metadata on the UI thread, serialized with PTY output. Returns null
    /// before initialisation, after disposal, or when the requested range is unavailable
    /// (including an empty selection for <see cref="TerminalSnapshotScope.Selection"/>).
    /// </summary>
    /// <remarks>
    /// Only live rows are cloned here. Each history row costs one reference and its metadata.
    /// Use <see cref="TerminalSnapshot.GetLine"/> to validate and copy history as needed.
    /// </remarks>
    public TerminalSnapshot? CaptureSnapshot(TerminalSnapshotScope scope = TerminalSnapshotScope.Viewport)
    {
        VerifyAccess();
        if (_disposed || _terminal == null)
            return null;

        lock (_terminalLock)
        {
            var selectionCurrent = Volatile.Read(ref _pendingBufferChanges) == 0
                && _isAlternateBuffer == _terminal.IsAlternateBufferActive;
            return TerminalSnapshot.Capture(_terminalLock, _terminal, scope, selectionCurrent);
        }
    }

    /// <summary>
    /// Run <paramref name="read"/> against the emulator on the UI thread, serialized with PTY
    /// output, so everything it reads comes from the same moment: the cursor, the active screen,
    /// shell-integration state, rows and their marks. Returns false, without calling it, before
    /// initialisation or after disposal.
    /// </summary>
    /// <remarks>
    /// <para><paramref name="read"/> runs while output waits for it, so it must:</para>
    /// <list type="bullet">
    /// <item>only read. No writes, no selection, viewport or option changes, and nothing that
    /// raises an event, because handlers would run inside the same lock.</item>
    /// <item>be short. Each chunk of output waits until it returns.</item>
    /// <item>never wait on another thread, a task or the dispatcher. The PTY reader cannot finish
    /// a chunk until it returns, so waiting on anything that needs the reader deadlocks.</item>
    /// <item>return plain values, such as strings, numbers or copied mark lists, rather than
    /// <c>BufferLine</c> or buffer objects, which output keeps rewriting after it returns.</item>
    /// </list>
    /// <para>An exception thrown by <paramref name="read"/> propagates to the caller, and this
    /// call's hold on the lock is released as it unwinds. Calls may nest. To export text, use
    /// <see cref="CaptureSnapshot"/>, which copies rows and holds the lock only for the copy.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Called off the UI thread.</exception>
    public bool TryReadTerminal<T>(Func<XTerm.Terminal, T> read, [MaybeNullWhen(false)] out T result)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(read);
        if (_disposed || _terminal == null)
        {
            result = default;
            return false;
        }

        lock (_terminalLock)
            result = read(_terminal);
        return true;
    }
}
