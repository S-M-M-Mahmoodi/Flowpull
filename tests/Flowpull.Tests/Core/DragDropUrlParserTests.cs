using Flowpull.Core.Parsing;

namespace Flowpull.Tests.Core;

public sealed class DragDropUrlParserTests
{
    [Fact]
    public void ExtractUrls_HandlesTextHtmlAndUniformResourceLocatorWithDedupAndExtensionless()
    {
        string html = """<a href="https://example.com/get?id=1&amp;token=abc">Download</a> <a href="javascript:void(0)">Skip</a>""";
        string text = "https://example.com/get?id=1&token=abc https://cdn.example.org/file.zip.";
        string locator = "https://dl.example.net/stream\0";

        var urls = DragDropUrlParser.ExtractUrls(text, html, locator);
        Assert.Equal(3, urls.Count);
        Assert.Contains(new Uri("https://dl.example.net/stream"), urls);
        Assert.Contains(new Uri("https://example.com/get?id=1&token=abc"), urls);
        Assert.Contains(new Uri("https://cdn.example.org/file.zip"), urls);
    }

    [Fact]
    public void ExtractUrlFromShortcutContent_ParsesWindowsUrlFile()
    {
        const string shortcut = """
            [InternetShortcut]
            URL=https://example.com/releases/app.exe
            IconIndex=0
            """;

        var uri = DragDropUrlParser.ExtractUrlFromShortcutContent(shortcut);
        Assert.Equal(new Uri("https://example.com/releases/app.exe"), uri);
        Assert.Null(DragDropUrlParser.ExtractUrlFromShortcutContent("[InternetShortcut]\nURL=javascript:alert(1)"));
    }
}
