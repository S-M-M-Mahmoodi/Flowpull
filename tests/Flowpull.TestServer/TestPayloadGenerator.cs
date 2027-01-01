using System.Security.Cryptography;

namespace Flowpull.TestServer;

public static class TestPayloadGenerator
{
    public static byte[] CreateDeterministicPayload(int sizeBytes, int seed = 1337)
    {
        var rng = new Random(seed);
        byte[] data = new byte[sizeBytes];
        rng.NextBytes(data);
        return data;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }
}
