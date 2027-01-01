using Flowpull.Core.Models;
using Flowpull.Core.Verification;
using Flowpull.TestServer;

namespace Flowpull.Tests.Core;

public sealed class ChecksumVerifierTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"flowpull_chk_{Guid.NewGuid():N}");

    public ChecksumVerifierTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void TryParseExpectedChecksum_ParsesSha256AndMd5WithOrWithoutPrefix()
    {
        string shaHex = new string('A', 64);
        Assert.True(ChecksumVerifier.TryParseExpectedChecksum(shaHex, out var alg1, out string can1, out string hex1, out _));
        Assert.Equal(ChecksumAlgorithm.Sha256, alg1);
        Assert.Equal($"sha256:{shaHex.ToLowerInvariant()}", can1);
        Assert.Equal(shaHex.ToLowerInvariant(), hex1);

        Assert.True(ChecksumVerifier.TryParseExpectedChecksum($"SHA-256: {shaHex}", out var alg2, out string can2, out _, out _));
        Assert.Equal(ChecksumAlgorithm.Sha256, alg2);
        Assert.Equal($"sha256:{shaHex.ToLowerInvariant()}", can2);

        string md5Hex = new string('b', 32);
        Assert.True(ChecksumVerifier.TryParseExpectedChecksum($"md5:{md5Hex}", out var alg3, out string can3, out _, out _));
        Assert.Equal(ChecksumAlgorithm.Md5, alg3);
        Assert.Equal($"md5:{md5Hex}", can3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex-at-all")]
    [InlineData("abcd1234")]
    [InlineData("sha256:1234")]
    [InlineData("md5:1234")]
    public void TryParseExpectedChecksum_RejectsInvalidInputs(string raw)
    {
        Assert.False(ChecksumVerifier.TryParseExpectedChecksum(raw, out _, out _, out _, out string? err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public async Task VerifyFileAsync_HandlesVerifiedMismatchAndMissing()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 501);
        string path = Path.Combine(_tempDir, "sample.bin");
        await File.WriteAllBytesAsync(path, payload);

        string sha = TestPayloadGenerator.ComputeSha256Hex(payload);
        var ok = await ChecksumVerifier.VerifyFileAsync(path, sha);
        Assert.Equal(ChecksumStatus.Verified, ok.Status);
        Assert.Equal(ChecksumAlgorithm.Sha256, ok.Algorithm);

        string wrongSha = new string('0', 64);
        var mismatch = await ChecksumVerifier.VerifyFileAsync(path, wrongSha);
        Assert.Equal(ChecksumStatus.Mismatch, mismatch.Status);

        var missing = await ChecksumVerifier.VerifyFileAsync(Path.Combine(_tempDir, "missing.bin"), sha);
        Assert.Equal(ChecksumStatus.FileMissing, missing.Status);
    }
}
