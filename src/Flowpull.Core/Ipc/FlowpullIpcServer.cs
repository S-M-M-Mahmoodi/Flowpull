using System.IO.Pipes;

namespace Flowpull.Core.Ipc;

/// <summary>
/// Current-user ACL Named Pipe IPC server accepting framed JSON requests from
/// <c>Flowpull.NativeHost</c> and secondary app launches.
/// </summary>
public sealed class FlowpullIpcServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Func<IpcRequest, CancellationToken, Task<IpcResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public FlowpullIpcServer(
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler,
        string pipeName = IpcFraming.DefaultPipeName)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (_acceptLoop is not null)
        {
            return;
        }

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleConnectionAsync(connected, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                if (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe)
        {
            try
            {
                var request = await IpcFraming.ReadMessageAsync<IpcRequest>(pipe, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                IpcResponse response;
                try
                {
                    response = await _handler(request, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    response = new IpcResponse(false, ex.Message);
                }

                await IpcFraming.WriteMessageAsync(pipe, response, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore abruptly closed client pipes.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _cts.Dispose();
    }
}
