using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Porta.Pty;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Iciclecreek.Terminal
{
    /// <summary>
    /// Tells the emulator whether anybody can see this view, so a program that asked (<c>CSI ? 998 n</c>,
    /// DEC private mode 2033) can stop animating or polling while it is hidden.
    /// </summary>
    /// <remarks>
    /// <para>Hidden means nobody can possibly see it: the view is off the visual tree, it or an ancestor
    /// is not visible (a background tab, a collapsed pane), or its window is minimised or hidden. Anything
    /// less certain is reported as visible, because a program that stops drawing for a user who is
    /// looking at it is worse than one that draws for nobody. Being covered by another window, or losing
    /// focus, is not hidden: focus has its own report (mode 1004).</para>
    /// <para>No signal assigns the value directly. Each one posts a single recompute at
    /// <see cref="DispatcherPriority.Background"/>, so a detach and re-attach, a move to another window
    /// or a template re-realisation settles before anything is decided, and the program hears at most one
    /// change, or none. Between <see cref="BeginReparent"/> and <see cref="EndReparent"/> the value is held
    /// outright, for a host that awaits between taking the view out and putting it back.</para>
    /// <para>A session moved to another view does not take mode 2033 with it: modes live in each view's
    /// own emulator. The new view answers <c>CSI ? 998 n</c> from its own state, and reports changes only
    /// once the program sets the mode there again.</para>
    /// </remarks>
    public partial class TerminalView
    {
        /// <summary>Whether a recompute is queued; 1 while one is. At most one at a time.</summary>
        private int _visibilitySyncPosted;

        /// <summary>
        /// Set, on the UI thread and under <see cref="_terminalLock"/>, only for the one assignment of
        /// <c>Terminal.Visible</c> in <see cref="SyncVisibility"/>, so <see cref="OnTerminalDataReceived"/>
        /// keeps the report that assignment raises instead of writing it from inside the lock.
        /// </summary>
        private bool _capturingVisibilityReport;

        private string? _capturedVisibilityReport;

        /// <summary>
        /// The views on a visual tree now, held weakly. UI thread only: added on visual attach, removed
        /// on detach.
        /// </summary>
        private static readonly List<WeakReference<TerminalView>> s_attachedViews = new();

        /// <summary>
        /// Watches every visual's <see cref="Visual.IsVisibleProperty"/>, once per process, so a view
        /// hears when it or an ancestor is hidden or shown.
        /// </summary>
        /// <remarks>
        /// Avalonia raises IsEffectivelyVisible changes only through an internal event, so this follows
        /// IsVisible itself. A single class handler, rather than one on each ancestor, is what keeps a
        /// reparented view from leaving handlers behind on the tree it left: the handler holds no view,
        /// and finds the attached ones through <see cref="s_attachedViews"/>.
        /// </remarks>
        private static void ObserveAncestorVisibility() =>
            IsVisibleProperty.Changed.AddClassHandler<Visual>(static (changed, _) =>
            {
                for (var i = s_attachedViews.Count - 1; i >= 0; i--)
                {
                    if (!s_attachedViews[i].TryGetTarget(out var view))
                        s_attachedViews.RemoveAt(i);
                    else if (ReferenceEquals(changed, view) || changed.IsVisualAncestorOf(view))
                        view.ScheduleVisibilitySync();
                }
            });

        private void TrackVisualAttachment(bool attached)
        {
            for (var i = s_attachedViews.Count - 1; i >= 0; i--)
            {
                if (!s_attachedViews[i].TryGetTarget(out var view) || ReferenceEquals(view, this))
                    s_attachedViews.RemoveAt(i);
            }

            if (attached)
                s_attachedViews.Add(new WeakReference<TerminalView>(this));
        }

        /// <summary>Whether this view can possibly be seen right now. UI thread only.</summary>
        private bool IsVisibleToUser()
        {
            // Covers a hidden window too: the window's IsVisible is part of the chain this reads.
            if (!IsEffectivelyVisible)
                return false;

            var top = TopLevel.GetTopLevel(this);
            if (top is null)
                return false;

            if (top is Window { WindowState: WindowState.Minimized })
                return false;

            return true;
        }

        /// <summary>
        /// Queues one recompute behind whatever the UI thread is doing now. Safe from any thread.
        /// </summary>
        /// <remarks>
        /// The queued job holds the view only weakly: a view closed with a recompute still queued is not
        /// kept alive by it, and one that is disposed by then finds <see cref="_disposed"/> and does nothing.
        /// </remarks>
        private void ScheduleVisibilitySync()
        {
            if (_disposed || Interlocked.Exchange(ref _visibilitySyncPosted, 1) != 0)
                return;

            var view = new WeakReference<TerminalView>(this);
            Dispatcher.UIThread.Post(static state =>
            {
                if (((WeakReference<TerminalView>)state!).TryGetTarget(out var target))
                {
                    Volatile.Write(ref target._visibilitySyncPosted, 0);
                    target.SyncVisibility();
                }
            }, view, DispatcherPriority.Background);
        }

        /// <summary>
        /// Brings <c>Terminal.Visible</c> into line with <see cref="IsVisibleToUser"/> now, and sends the
        /// report a change raises when the program asked for it.
        /// </summary>
        /// <remarks>
        /// <para>Assigned on the UI thread under <see cref="_terminalLock"/>, the lock the read loop holds
        /// around <c>Terminal.Write</c>: XTerm.NET asks for that so a report cannot cross the answer to a
        /// <c>CSI ? 998 n</c> being parsed at the same moment. The lock is skipped when nothing changes, so
        /// a recompute never waits behind a long write for nothing. Only the UI thread assigns the value,
        /// which is what makes that comparison outside the lock safe.</para>
        /// <para>The report is raised synchronously inside the assignment, and written to the pty only
        /// after the lock is released. Written inside it, a pty whose input is full would block the UI
        /// thread while holding the lock the reader needs to drain the output the program is blocked on.
        /// Order is kept all the same: any reply the reader raised before this took the lock has already
        /// queued on the session's writer, whose waiters are served in order.</para>
        /// <para>It goes to the session it was raised for, or nowhere. One detached, replaced or closed
        /// in between gets nothing, and neither does one whose write permit changed (a read-only toggle),
        /// as with every other reply.</para>
        /// <para>Internal so tests can run it inside a reply that carries a stale permit.</para>
        /// </remarks>
        internal void SyncVisibility()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                ScheduleVisibilitySync();
                return;
            }

            // Held while the host moves the view, which EndReparent recomputes after. Nothing to do once
            // disposed, or before the emulator exists; OnInitialized recomputes when it does.
            if (_disposed || _suppressCleanupOnDetach || _terminal is not { } terminal)
                return;

            var visible = IsVisibleToUser();
            if (terminal.Visible == visible)
                return;

            string? report;
            object? permit;
            IPtyConnection? connection;
            long session;
            lock (_terminalLock)
            {
                lock (_exitGate)
                {
                    connection = _ptyConnection;
                    session = _sessionId;
                }
                permit = _writePermit;

                _capturingVisibilityReport = true;
                try { terminal.Visible = visible; }
                finally
                {
                    _capturingVisibilityReport = false;
                    report = _capturedVisibilityReport;
                    _capturedVisibilityReport = null;
                }
            }

            if (report is null || connection is null || session == 0 || permit is null || permit != _writePermit)
                return;

            _ = SendToPtyAsync(report, to: connection, session: session);
        }

        /// <summary>
        /// Keeps a report raised by <see cref="SyncVisibility"/>'s own assignment, rather than sending it.
        /// </summary>
        /// <returns>True when the data was kept, and the caller must not send it.</returns>
        /// <remarks>
        /// Asked before the reply-permit check in <see cref="OnTerminalDataReceived"/>, so a report is never
        /// dropped for a permit it was not raised under; and only for data raised on the UI thread during
        /// that one assignment, which raises nothing else, so no other reply can get past that check
        /// through here.
        /// </remarks>
        private bool CaptureVisibilityReport(string data)
        {
            if (!_capturingVisibilityReport || !Dispatcher.UIThread.CheckAccess())
                return false;

            _capturedVisibilityReport += data;
            return true;
        }
    }
}
