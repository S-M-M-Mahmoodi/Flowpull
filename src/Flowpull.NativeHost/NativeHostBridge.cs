using System.Text.Json;
using Flowpull.Core.Ipc;

namespace Flowpull.NativeHost;

/// <summary>
/// Relays Chromium Native Messaging JSON commands over a current-user Named Pipe to <c>Flowpull.App</c>,
/// automatically launching the desktop app when needed.
/// </summary>
public sealed class NativeHostBridge
{
    private readonly string _pipeName;
    private readonly Func<bool, CancellationToken, Task<bool>> _appLauncher;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _launchWaitTimeout;

    public NativeHostBridge(
        string pipeName = IpcFraming.DefaultPipeName,
        Func<bool, CancellationToken, Task<bool>>? appLauncher = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? launchWaitTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _appLauncher = appLauncher ?? AppLocator.TryLaunchAppAsync;
        _connectTimeout = connectTimeout ?? TimeSpan.FromMilliseconds(500);
        _launchWaitTimeout = launchWaitTimeout ?? TimeSpan.FromSeconds(6);
    }

    public async Task RunLoopAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            JsonDocument? doc;
            try
            {
                doc = await NativeMessagingFraming.ReadMessageAsync(input, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                break;
            }
            catch (Exception ex)
            {
                await NativeMessagingFraming.WriteMessageAsync(output, new IpcResponse(false, ex.Message), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (doc is null)
            {
                break;
            }

            using (doc)
            {
                IpcResponse response;
                try
                {
                    response = await ProcessMessageAsync(doc, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    response = new IpcResponse(false, ex.Message);
                }

                await NativeMessagingFraming.WriteMessageAsync(output, response, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<IpcResponse> ProcessMessageAsync(JsonDocument message, CancellationToken cancellationToken = default)
    {
        var (ipcRequest, shouldAutoLaunch, startMinimized) = ParseIncomingMessage(message.RootElement);
        if (ipcRequest is null)
        {
            return new IpcResponse(false, "Missing or invalid command.");
        }

        var client = new FlowpullIpcClient(_pipeName);

        try
        {
            var response = await client.SendAsync(ipcRequest, _connectTimeout, cancellationToken).ConfigureAwait(false);
            return response ?? new IpcResponse(false, "Empty IPC response from Flowpull.");
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or FileNotFoundException)
        {
            if (!shouldAutoLaunch)
            {
                return new IpcResponse(false, "Flowpull is not running.");
            }
        }

        bool launched = await _appLauncher(startMinimized, cancellationToken).ConfigureAwait(false);
        if (!launched)
        {
            return new IpcResponse(false, "Flowpull is not running and could not be launched automatically.");
        }

        var deadline = DateTimeOffset.UtcNow + _launchWaitTimeout;
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            try
            {
                var response = await client.SendAsync(ipcRequest, _connectTimeout, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    return response;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or FileNotFoundException)
            {
                // Still starting up; retry until deadline.
            }
        }

        return new IpcResponse(false, "Timed out waiting for Flowpull IPC server after launch.");
    }

    private static (IpcRequest? Request, bool AutoLaunch, bool StartMinimized) ParseIncomingMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (null, false, false);
        }

        string? command = GetString(root, "command") ?? GetString(root, "type");
        if (string.IsNullOrWhiteSpace(command))
        {
            return (null, false, false);
        }

        string normalized = command.Trim().ToLowerInvariant();
        bool explicitAutoLaunch = GetBool(root, "autoLaunch", defaultValue: false);
        bool startMinimized = GetBool(root, "startMinimized", defaultValue: normalized != IpcCommands.ShowMainWindow);

        // Support either nested "payload" object or flat extension fields.
        if (TryGetPropertyCaseInsensitive(root, "payload", out var payloadEl) && payloadEl.ValueKind == JsonValueKind.Object)
        {
            bool autoLaunch = explicitAutoLaunch || RequiresRunningApp(normalized);
            return (new IpcRequest(normalized, payloadEl.Clone()), autoLaunch, startMinimized);
        }

        switch (normalized)
        {
            case IpcCommands.Ping:
            case IpcCommands.GetStatus:
                return (new IpcRequest(normalized), explicitAutoLaunch, startMinimized);

            case IpcCommands.ShowMainWindow:
                return (new IpcRequest(normalized), true, false);

            case IpcCommands.AddDownload:
                string? url = GetString(root, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    return (null, false, false);
                }

                Dictionary<string, string>? headers = null;
                if (TryGetPropertyCaseInsensitive(root, "headers", out var hdrEl) && hdrEl.ValueKind == JsonValueKind.Object)
                {
                    headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in hdrEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string? val = prop.Value.GetString();
                            if (val is not null)
                            {
                                headers[prop.Name] = val;
                            }
                        }
                    }
                }

                var addPayload = new IpcAddDownloadPayload(
                    Url: url,
                    FileName: GetString(root, "fileName"),
                    Headers: headers,
                    Referrer: GetString(root, "referrer"),
                    StartImmediately: GetBool(root, "startImmediately", defaultValue: true));

                return (new IpcRequest(IpcCommands.AddDownload, IpcFraming.ToJsonElement(addPayload)), true, startMinimized);

            case IpcCommands.AddBatch:
                var urls = new List<string>();
                if (TryGetPropertyCaseInsensitive(root, "urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in urlsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                urls.Add(s);
                            }
                        }
                    }
                }

                var batchPayload = new IpcAddBatchPayload(urls, GetBool(root, "startImmediately", defaultValue: false));
                return (new IpcRequest(IpcCommands.AddBatch, IpcFraming.ToJsonElement(batchPayload)), true, startMinimized);

            default:
                return (new IpcRequest(normalized), explicitAutoLaunch, startMinimized);
        }
    }

    private static bool RequiresRunningApp(string command) =>
        command is IpcCommands.AddDownload or IpcCommands.AddBatch or IpcCommands.ShowMainWindow;

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name) =>
        TryGetPropertyCaseInsensitive(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool GetBool(JsonElement obj, string name, bool defaultValue) =>
        TryGetPropertyCaseInsensitive(obj, name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : defaultValue;
}
