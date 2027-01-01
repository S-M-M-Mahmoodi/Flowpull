using System.Buffers.Binary;
using System.Text.Json;

namespace Flowpull.NativeHost;

/// <summary>
/// Chromium Native Messaging framing over stdin/stdout: 4-byte little-endian length prefix + UTF-8 JSON.
/// </summary>
public static class NativeMessagingFraming
{
    public const int MaxNativeMessageBytes = 1024 * 1024; // 1 MiB Chromium host->browser limit

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task<JsonDocument?> ReadMessageAsync(Stream input, CancellationToken cancellationToken = default)
    {
        byte[] lengthPrefix = new byte[4];
        if (!await ReadExactAsync(input, lengthPrefix, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (length <= 0 || length > MaxNativeMessageBytes * 4)
        {
            throw new InvalidDataException($"Invalid native message length: {length}.");
        }

        byte[] payload = new byte[length];
        if (!await ReadExactAsync(input, payload, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return JsonDocument.Parse(payload);
    }

    public static async Task WriteMessageAsync<T>(Stream output, T message, CancellationToken cancellationToken = default)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxNativeMessageBytes)
        {
            throw new InvalidOperationException($"Native response exceeds Chromium 1 MiB limit ({payload.Length} bytes).");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, payload.Length);
        await output.WriteAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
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
}
