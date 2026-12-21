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
}
