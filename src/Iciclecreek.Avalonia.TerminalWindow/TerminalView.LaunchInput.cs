using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Porta.Pty;

namespace Iciclecreek.Terminal;

public partial class TerminalView
{
    private byte[]? _nextLaunchInput;
    private CancellationTokenSource? _startupWrite; // guarded by _exitGate

    /// <summary>
    /// Copy bytes for the first write to the next locally spawned process. Call on the UI thread
    /// before automatic launch or before calling <see cref="LaunchProcess()"/>. An empty span clears
    /// the pending input and another call replaces it.
    /// </summary>
    /// <remarks>
    /// The next launch attempt consumes the copy even on failure. Attaching an existing connection,
    /// detaching or disposing discards pending input. Delivery is best effort and independent of
    /// launch completion and <see cref="ShellReady"/>. No encoding, newline or <see cref="InputSent"/>
    /// notification is added. The child or terminal driver may still echo the bytes as output.
    /// </remarks>
    public void SetNextLaunchInput(ReadOnlySpan<byte> bytes)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ClearLaunchInput(ref _nextLaunchInput);
        if (!bytes.IsEmpty)
            _nextLaunchInput = bytes.ToArray();
    }

    internal static void ClearLaunchInput(ref byte[]? input)
    {
        if (Interlocked.Exchange(ref input, null) is { } bytes)
            CryptographicOperations.ZeroMemory(bytes);
    }

    internal void AdoptLaunchInput(ref byte[]? pending)
    {
        if (pending == null)
            return;

        ClearLaunchInput(ref _nextLaunchInput);
        _nextLaunchInput = Interlocked.Exchange(ref pending, null);
    }

    // Called under _exitGate while installing the session. Queue on the writer synchronously,
    // before keys or terminal replies can take it. The reader signals asynchronously before
    // its first read, so even a stream whose WriteAsync blocks inline cannot stall launch.
    private async Task WriteLaunchInputAsync(IPtyConnection spawned, long spawnedSessionId, byte[] bytes,
        Task readerUp, CancellationToken launchToken)
    {
        var writer = _semaphore;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(launchToken);
        _startupWrite = lifetime;
        var token = lifetime.Token;
        try
        {
            await writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await readerUp.WaitAsync(token).ConfigureAwait(false);
                lock (_exitGate)
                {
                    if (_disposed || token.IsCancellationRequested || _processExitHandled != 0 ||
                        !ReferenceEquals(_ptyConnection, spawned) || _sessionId != spawnedSessionId)
                        return;
                }

                var stream = spawned.WriterStream;
                await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            finally { writer.Release(); }
        }
        catch (Exception)
        {
            // Never retry or log: even a stream's exception message may include the input.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            lock (_exitGate)
            {
                if (ReferenceEquals(_startupWrite, lifetime))
                    _startupWrite = null;
            }
        }
    }
}
