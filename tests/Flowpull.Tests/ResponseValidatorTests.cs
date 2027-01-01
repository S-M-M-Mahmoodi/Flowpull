using System.Text;
using Flowpull.Engine.Models;
using Flowpull.Engine.Validation;

namespace Flowpull.Tests;

public sealed class ResponseValidatorTests
{
    [Theory]
    [InlineData("bytes 0-1023/2048", 0L, 1023L, 2048L)]
    [InlineData("bytes 512-512/1024", 512L, 512L, 1024L)]
    [InlineData("bytes */0", null, null, 0L)]
    public void ParseContentRange_ValidHeaders_ParseCorrectly(string header, long? start, long? end, long? total)
    {
        var parsed = ResponseValidator.ParseContentRange(header);
        Assert.NotNull(parsed);
        Assert.Equal(start, parsed!.Value.Start);
        Assert.Equal(end, parsed.Value.End);
        Assert.Equal(total, parsed.Value.TotalLength);
    }

    [Theory]
    [InlineData("items 0-10/20")]
    [InlineData("bytes 50-10/100")]
    [InlineData("bytes 0-100/100")]
    public void ParseContentRange_InvalidHeaders_ReturnNull(string header)
    {
        Assert.Null(ResponseValidator.ParseContentRange(header));
    }

    [Fact]
    public void ValidateInitialPayloadBytes_RejectsDisguisedTooManyConnectionsText()
    {
        byte[] payload = Encoding.UTF8.GetBytes("Error: too many connections. Please retry later.");
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "application/octet-stream",
            baseline: null,
            url: new Uri("http://example.com/archive.zip"),
            expectedTotalLength: 10_000_000);

        Assert.False(result.IsValid);
        Assert.Equal(DownloadErrorCodes.CorruptPayloadDetected, result.ErrorCode);
    }

    [Fact]
    public void ValidateInitialPayloadBytes_RejectsDisguisedHtmlErrorPage()
    {
        byte[] payload = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><head><title>Error</title></head><body>Denied</body></html>");
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "application/octet-stream",
            baseline: null,
            url: new Uri("http://example.com/installer.exe"),
            expectedTotalLength: 5_000_000);

        Assert.False(result.IsValid);
        Assert.Equal(DownloadErrorCodes.CorruptPayloadDetected, result.ErrorCode);
    }

    [Fact]
    public void ValidateInitialPayloadBytes_AllowsLegitimatePlainTextFile()
    {
        byte[] payload = Encoding.UTF8.GetBytes("Hello, this is a normal README text file with standard documentation content.");
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "text/plain",
            baseline: null,
            url: new Uri("http://example.com/readme.txt"),
            expectedTotalLength: payload.Length);

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("https://example.com/", "text/html")]
    [InlineData("https://example.com/about", "text/html; charset=utf-8")]
    [InlineData("https://example.com/page", "application/xhtml+xml")]
    public void ValidateInitialPayloadBytes_AllowsHtmlPageWithoutHtmlExtension(string url, string contentType)
    {
        byte[] payload = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><head><title>Welcome</title></head><body><h1>Home</h1></body></html>");
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: contentType,
            baseline: null,
            url: new Uri(url),
            expectedTotalLength: payload.Length);

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("http://example.com/notes.txt", "text/plain", "Investigating access denied and rate limit logs from yesterday.")]
    [InlineData("http://example.com/app.log", "application/octet-stream", "WARN: too many requests encountered while polling upstream.")]
    [InlineData("http://example.com/doc.json", "application/json", "{\"template\":\"<body>Hello</body>\",\"status\":\"rate limit ok\"}")]
    [InlineData("http://example.com/raw.txt", "application/octet-stream", "Sample text mentioning access denied cleanly.")]
    public void ValidateInitialPayloadBytes_AllowsSmallTextLogJsonFilesContainingErrorPhrases(string url, string contentType, string body)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: contentType,
            baseline: null,
            url: new Uri(url),
            expectedTotalLength: payload.Length);

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("http://example.com/a.log", "text/plain", 5_000_000L, "2027-01-01 WARN access denied for token abc")]
    [InlineData("http://example.com/a.log", "text/plain", 2_000_000L, "2027-01-01 ERROR service unavailable from upstream")]
    [InlineData("http://example.com/d.csv", "text/csv", 7_000_000L, "id,msg\n102,rate limit exceeded retry\n")]
    public void ValidateInitialPayloadBytes_AllowsSecondarySegmentsOfLargeTextFilesWithErrorPhrases(
        string url,
        string contentType,
        long requestedStart,
        string body)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        var baseline = new ResourceMetadata(
            new Uri(url),
            TotalLength: 10_000_000,
            SupportsRange: true,
            ETag: "\"v1\"",
            LastModified: null,
            ContentType: contentType,
            SuggestedFileName: null);

        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: false,
            requestedStart: requestedStart,
            responseContentType: contentType,
            baseline: baseline,
            url: new Uri(url),
            expectedTotalLength: 10_000_000);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void ValidateInitialPayloadBytes_WarnsOnShortExtensionlessPlainTextErrorPayload()
    {
        byte[] payload = Encoding.UTF8.GetBytes("access denied: invalid token");
        var result = ResponseValidator.ValidateInitialPayloadBytes(
            payload,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "text/plain; charset=utf-8",
            baseline: null,
            url: new Uri("http://example.com/download/42"),
            expectedTotalLength: payload.Length);

        Assert.True(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.Warning));
    }

    [Fact]
    public void ValidateInitialPayloadBytes_DoesNotWarnOnCleanExtensionlessOrTxtFile()
    {
        byte[] cleanBody = Encoding.UTF8.GetBytes("Welcome to the documentation portal.");
        var r1 = ResponseValidator.ValidateInitialPayloadBytes(
            cleanBody,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "text/plain",
            baseline: null,
            url: new Uri("http://example.com/docs/intro"),
            expectedTotalLength: cleanBody.Length);
        Assert.True(r1.IsValid);
        Assert.Null(r1.Warning);

        byte[] txtErrBody = Encoding.UTF8.GetBytes("access denied log line");
        var r2 = ResponseValidator.ValidateInitialPayloadBytes(
            txtErrBody,
            reachedEof: true,
            requestedStart: 0,
            responseContentType: "text/plain",
            baseline: null,
            url: new Uri("http://example.com/report.txt"),
            expectedTotalLength: txtErrBody.Length);
        Assert.True(r2.IsValid);
        Assert.Null(r2.Warning);
    }
}
