using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Flowpull.Engine.Models;

namespace Flowpull.Core.Ipc;

public static class IpcCommands
{
    public const string Ping = "ping";
    public const string ShowMainWindow = "show_main_window";
    public const string AddDownload = "add_download";
    public const string AddBatch = "add_batch";
    public const string GetStatus = "get_status";
}

public sealed record IpcRequest(string Command, JsonElement? Payload = null);

public sealed record IpcResponse(bool Ok, string? Error = null, JsonElement? Data = null);

public sealed record IpcAddDownloadPayload(
    string Url,
    string? FileName = null,
    Dictionary<string, string>? Headers = null,
    string? Referrer = null,
    bool StartImmediately = true,
    Guid? QueueId = null,
    ProxyConfig? ProxyOverride = null);

public sealed record IpcAddBatchPayload(
    IReadOnlyList<string> Urls,
    bool StartImmediately = false,
    Guid? QueueId = null);

/// <summary>
/// Length-prefixed (4-byte little-endian) UTF-8 JSON framing over Named Pipes.
/// </summary>
public static class IpcFraming
{
    public const string DefaultPipeName = "Flowpull.Ipc.v1";
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken cancellationToken = default)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxMessageBytes)
        {
            throw new InvalidOperationException($"IPC message exceeds maximum size ({payload.Length} > {MaxMessageBytes}).");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, payload.Length);
        await stream.WriteAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] lengthPrefix = new byte[4];
        if (!await ReadExactAsync(stream, lengthPrefix, cancellationToken).ConfigureAwait(false))
        {
            return default;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (length < 0 || length > MaxMessageBytes)
        {
            throw new InvalidDataException($"Invalid IPC message length: {length}.");
        }

        byte[] payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public static JsonElement ToJsonElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, JsonOptions);

    public static T? FromJsonElement<T>(JsonElement? element) =>
        element.HasValue ? element.Value.Deserialize<T>(JsonOptions) : default;
}
