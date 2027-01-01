using System.Diagnostics;
using System.Text.Json;
using Flowpull.Core.Ipc;
using Flowpull.NativeHost;

namespace Flowpull.Tests.NativeHost;

public sealed class NativeHostBridgeTests
{
    [Fact]
    public async Task RelayAddDownload_ForwardsHeadersAndCookiesOverNamedPipe()
    {
        string pipeName = "Flowpull.NativeTest." + Guid.NewGuid().ToString("N");
        IpcAddDownloadPayload? received = null;

        await using var server = new FlowpullIpcServer((req, _) =>
        {
            if (req.Command == IpcCommands.AddDownload)
            {
                received = IpcFraming.FromJsonElement<IpcAddDownloadPayload>(req.Payload);
                return Task.FromResult(new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { ok = true })));
            }

            return Task.FromResult(new IpcResponse(false, "unexpected"));
        }, pipeName);
        server.Start();

        var bridge = new NativeHostBridge(pipeName, connectTimeout: TimeSpan.FromSeconds(3));
        using var input = new MemoryStream();
        using var output = new MemoryStream();

        await NativeMessagingFraming.WriteMessageAsync(input, new
        {
            command = "add_download",
            url = "https://cloud.example.com/remote.php/dav/files/alice/data.zip",
            fileName = "data.zip",
            referrer = "https://cloud.example.com/apps/files/",
            headers = new Dictionary<string, string>
            {
                ["Cookie"] = "__Host-nc_sameSiteCookiestrict=true; oc_sessionPassphrase=abc",
                ["User-Agent"] = "Chromium/140"
            }
        });
        input.Position = 0;

        await bridge.RunLoopAsync(input, output);
        output.Position = 0;

        using var responseDoc = await NativeMessagingFraming.ReadMessageAsync(output);
        Assert.NotNull(responseDoc);
        Assert.True(responseDoc!.RootElement.GetProperty("ok").GetBoolean());

        Assert.NotNull(received);
        Assert.Equal("data.zip", received!.FileName);
        Assert.Equal("__Host-nc_sameSiteCookiestrict=true; oc_sessionPassphrase=abc", received.Headers!["Cookie"]);
        Assert.Equal("https://cloud.example.com/apps/files/", received.Referrer);
    }

    [Fact]
    public async Task AutoLaunch_WhenPipeInitiallyMissing_LaunchesAppAndRelaysRequest()
    {
        string pipeName = "Flowpull.AutoLaunchTest." + Guid.NewGuid().ToString("N");
        FlowpullIpcServer? server = null;
        int launchCount = 0;
        bool receivedAdd = false;

        try
        {
            var bridge = new NativeHostBridge(
                pipeName,
                appLauncher: (_, _) =>
                {
                    Interlocked.Increment(ref launchCount);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(120);
                        server = new FlowpullIpcServer((req, _) =>
                        {
                            if (req.Command == IpcCommands.AddDownload)
                            {
                                receivedAdd = true;
                                return Task.FromResult(new IpcResponse(true));
                            }

                            return Task.FromResult(new IpcResponse(false));
                        }, pipeName);
                        server.Start();
                    });
                    return Task.FromResult(true);
                },
                connectTimeout: TimeSpan.FromMilliseconds(150),
                launchWaitTimeout: TimeSpan.FromSeconds(5));

            using var doc = JsonDocument.Parse("""{"command":"add_download","url":"https://example.com/a.zip"}""");
            var response = await bridge.ProcessMessageAsync(doc);

            Assert.True(response.Ok, response.Error);
            Assert.Equal(1, launchCount);
            Assert.True(receivedAdd);
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task PingWithoutAutoLaunch_WhenOffline_ReturnsNotRunningWithoutLaunching()
    {
        string pipeName = "Flowpull.OfflinePing." + Guid.NewGuid().ToString("N");
        bool launched = false;

        var bridge = new NativeHostBridge(
            pipeName,
            appLauncher: (_, _) =>
            {
                launched = true;
                return Task.FromResult(true);
            },
            connectTimeout: TimeSpan.FromMilliseconds(120));

        using var doc = JsonDocument.Parse("""{"command":"ping"}""");
        var response = await bridge.ProcessMessageAsync(doc);

        Assert.False(response.Ok);
        Assert.False(launched);
    }

    [Fact]
    public async Task NativeHostProcess_EndToEndStdioToNamedPipe_Succeeds()
    {
        string pipeName = "Flowpull.ProcE2E." + Guid.NewGuid().ToString("N");
        string? receivedUrl = null;

        await using var server = new FlowpullIpcServer((req, _) =>
        {
            if (req.Command == IpcCommands.AddDownload)
            {
                var p = IpcFraming.FromJsonElement<IpcAddDownloadPayload>(req.Payload);
                receivedUrl = p?.Url;
                return Task.FromResult(new IpcResponse(true));
            }

            return Task.FromResult(new IpcResponse(false));
        }, pipeName);
        server.Start();

        string binaryName = OperatingSystem.IsWindows() ? "Flowpull.NativeHost.exe" : "Flowpull.NativeHost";
        string hostExe = Path.Combine(AppContext.BaseDirectory, binaryName);
        if (!File.Exists(hostExe))
        {
            hostExe = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..",
                "src", "Flowpull.NativeHost", "bin", "Debug", "net10.0", binaryName));
        }

        Assert.True(File.Exists(hostExe), $"Could not locate {binaryName} at {hostExe}");

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--pipe {pipeName}",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        await NativeMessagingFraming.WriteMessageAsync(proc.StandardInput.BaseStream, new
        {
            command = "add_download",
            url = "https://example.com/e2e-file.bin"
        });
        proc.StandardInput.Close();

        using var resp = await NativeMessagingFraming.ReadMessageAsync(proc.StandardOutput.BaseStream);
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, proc.ExitCode);
        Assert.NotNull(resp);
        Assert.True(resp!.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("https://example.com/e2e-file.bin", receivedUrl);
    }
}
