using Flowpull.Core.Models;
using Flowpull.Core.Security;

namespace Flowpull.Tests.Core;

public sealed class SiteLoginMatcherTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    [InlineData("*.*")]
    [InlineData("https://*/path")]
    public void IsValidHostPattern_RejectsEmptyAndBareWildcards(string pattern)
    {
        Assert.False(SiteLoginMatcher.IsValidHostPattern(pattern));
    }

    [Theory]
    [InlineData("files.example.com")]
    [InlineData("*.example.com")]
    [InlineData("https://files.example.com/private/")]
    [InlineData("localhost:8080")]
    public void IsValidHostPattern_AcceptsSpecificPatterns(string pattern)
    {
        Assert.True(SiteLoginMatcher.IsValidHostPattern(pattern));
    }

    [Fact]
    public void FindBestMatch_PrefersExactHostAndLongerPathAndIgnoresDisabled()
    {
        var now = DateTimeOffset.UtcNow;
        var wildcard = new SiteLogin(Guid.NewGuid(), "Wildcard", "*.example.com", "wild", "p1", true, now);
        var exact = new SiteLogin(Guid.NewGuid(), "Exact", "dl.example.com", "exact", "p2", true, now);
        var pathScoped = new SiteLogin(Guid.NewGuid(), "Path", "dl.example.com/private/", "priv", "p3", true, now);
        var disabled = new SiteLogin(Guid.NewGuid(), "Disabled", "dl.example.com/private/vip/", "vip", "p4", false, now);

        var logins = new[] { wildcard, exact, pathScoped, disabled };

        Assert.Equal(wildcard.Id, SiteLoginMatcher.FindBestMatch(new Uri("https://cdn.example.com/a.zip"), logins)?.Id);
        Assert.Equal(exact.Id, SiteLoginMatcher.FindBestMatch(new Uri("https://dl.example.com/public/a.zip"), logins)?.Id);
        Assert.Equal(pathScoped.Id, SiteLoginMatcher.FindBestMatch(new Uri("https://dl.example.com/private/vip/a.zip"), logins)?.Id);
        Assert.Null(SiteLoginMatcher.FindBestMatch(new Uri("https://other.org/a.zip"), logins));
    }
}
