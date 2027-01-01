using Flowpull.Core.Ipc;
using Flowpull.NativeHost;

// IMPORTANT: Never write diagnostics to stdout — stdout carries binary length-prefixed Native Messaging frames.
string pipeName = IpcFraming.DefaultPipeName;
for (int i = 0; i < args.Length; i++)
{
    if (args[i].Equals("--pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        pipeName = args[++i];
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var bridge = new NativeHostBridge(pipeName);
await bridge.RunLoopAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cts.Token)
    .ConfigureAwait(false);
return 0;
