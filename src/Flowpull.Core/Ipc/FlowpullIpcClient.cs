using System.IO.Pipes;

namespace Flowpull.Core.Ipc;

/// <summary>
/// Named Pipe IPC client targeting the current user's Flowpull instance.
/// </summary>
public sealed class FlowpullIpcClient
{
    private readonly string _pipeName;

    public FlowpullIpcClient(string pipeName = IpcFraming.DefaultPipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
    }

    public async Task<IpcResponse?> SendAsync(
        IpcRequest request,
        TimeSpan? connectTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        int timeoutMs = (int)Math.Clamp((connectTimeout ?? TimeSpan.FromSeconds(3)).TotalMilliseconds, 50, 30_000);
        await using var client = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
        await IpcFraming.WriteMessageAsync(client, request, cancellationToken).ConfigureAwait(false);
        return await IpcFraming.ReadMessageAsync<IpcResponse>(client, cancellationToken).ConfigureAwait(false);
    }
}
