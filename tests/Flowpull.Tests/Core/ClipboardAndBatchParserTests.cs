using Flowpull.Core.Parsing;

namespace Flowpull.Tests.Core;

public sealed class ClipboardAndBatchParserTests
{
    [Fact]
    public void ClipboardUrlParser_FiltersExtensionsAndDeduplicates()
    {
        string text = """
            Check out https://example.com/page.html (not a download)
            Direct: "https://cdn.example.com/archive.tar.gz?token=abc"
            Duplicate: https://cdn.example.com/archive.tar.gz?token=abc
            Wrapped: (https://cdn.example.com/setup.exe).
            Non-http: ftp://example.com/file.zip
            """;

        var urls = ClipboardUrlParser.ExtractDownloadUrls(text);
        Assert.Equal(2, urls.Count);
        Assert.Equal("https://cdn.example.com/archive.tar.gz?token=abc", urls[0].AbsoluteUri);
        Assert.Equal("https://cdn.example.com/setup.exe", urls[1].AbsoluteUri);
    }

    [Fact]
    public void ClipboardUrlTracker_SuppressesRepeatedClipboardEvents()
    {
        var tracker = new ClipboardUrlTracker();
        var first = tracker.ProcessClipboardText("https://example.com/file1.zip");
        Assert.Single(first);

        var repeat = tracker.ProcessClipboardText("https://example.com/file1.zip");
        Assert.Empty(repeat);

        var secondWithSameUrl = tracker.ProcessClipboardText("link: https://example.com/file1.zip and https://example.com/file2.zip");
        Assert.Single(secondWithSameUrl);
        Assert.EndsWith("file2.zip", secondWithSameUrl[0].AbsoluteUri);
    }

    [Fact]
    public void BatchUrlExpander_ExpandsNumericAlphaStepAndMultiBracket()
    {
        var numeric = BatchUrlExpander.ExpandInlinePattern("https://example.com/file[01-05].rar");
        Assert.Empty(numeric.Errors);
        Assert.Equal(5, numeric.Urls.Count);
        Assert.Equal("https://example.com/file01.rar", numeric.Urls[0].AbsoluteUri);
        Assert.Equal("https://example.com/file05.rar", numeric.Urls[4].AbsoluteUri);

        var stepped = BatchUrlExpander.ExpandInlinePattern("https://example.com/part[001-007:2].bin");
        Assert.Equal(["https://example.com/part001.bin", "https://example.com/part003.bin", "https://example.com/part005.bin", "https://example.com/part007.bin"],
            stepped.Urls.Select(u => u.AbsoluteUri));

        var alpha = BatchUrlExpander.ExpandInlinePattern("https://example.com/vol-[A-E:2].zip");
        Assert.Equal(["https://example.com/vol-A.zip", "https://example.com/vol-C.zip", "https://example.com/vol-E.zip"],
            alpha.Urls.Select(u => u.AbsoluteUri));

        var cartesian = BatchUrlExpander.ExpandInlinePattern("https://example.com/[a-b]/img[1-2].png");
        Assert.Equal(4, cartesian.Urls.Count);
    }

    [Fact]
    public void BatchUrlExpander_WildcardListAndTruncation_WorkProperly()
    {
        var wildcard = BatchUrlExpander.ExpandWildcardPattern(
            "https://example.com/pic_*.jpg",
            new BatchPatternRange("1", "10", Step: 2, ZeroPadWidth: 3));
        Assert.Equal(5, wildcard.Urls.Count);
        Assert.Equal("https://example.com/pic_001.jpg", wildcard.Urls[0].AbsoluteUri);

        string list = """
            # comment line
            https://example.com/a.zip
            https://example.com/b[1-3].zip
            """;
        var parsed = BatchUrlExpander.ParseUrlList(list, maxUrls: 3);
        Assert.Equal(3, parsed.Urls.Count);
        Assert.True(parsed.WasTruncated);
    }
}
