using Flowpull.Core.Ipc;

namespace Flowpull.Tests.Core;

public sealed class FlowpullIpcTests
{
    [Fact]
    public async Task NamedPipeIpc_HandlesPingShowAndAddDownloadConcurrently()
    {
        string pipeName = "Flowpull.TestIpc." + Guid.NewGuid().ToString("N");
        IpcAddDownloadPayload? receivedAdd = null;

        await using var server = new FlowpullIpcServer((req, _) =>
        {
            switch (req.Command)
            {
                case IpcCommands.Ping:
                    return Task.FromResult(new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { status = "ok" })));
                case IpcCommands.ShowMainWindow:
                    return Task.FromResult(new IpcResponse(true));
                case IpcCommands.AddDownload:
                    receivedAdd = IpcFraming.FromJsonElement<IpcAddDownloadPayload>(req.Payload);
                    return Task.FromResult(new IpcResponse(true));
                default:
                    return Task.FromResult(new IpcResponse(false, "Unknown command"));
            }
        }, pipeName);

        server.Start();
        var client = new FlowpullIpcClient(pipeName);

        var addPayload = new IpcAddDownloadPayload(
            "https://cloud.example.com/dav/file.zip",
            "file.zip",
            new Dictionary<string, string> { ["Cookie"] = "__Host-sid=xyz" },
            "https://cloud.example.com/");

        var responses = await Task.WhenAll(
            client.SendAsync(new IpcRequest(IpcCommands.Ping)),
            client.SendAsync(new IpcRequest(IpcCommands.ShowMainWindow)),
            client.SendAsync(new IpcRequest(IpcCommands.AddDownload, IpcFraming.ToJsonElement(addPayload))));

        Assert.All(responses, r => Assert.True(r is { Ok: true }));
        Assert.NotNull(receivedAdd);
        Assert.Equal("https://cloud.example.com/dav/file.zip", receivedAdd!.Url);
        Assert.Equal("__Host-sid=xyz", receivedAdd.Headers!["Cookie"]);
    }
}
