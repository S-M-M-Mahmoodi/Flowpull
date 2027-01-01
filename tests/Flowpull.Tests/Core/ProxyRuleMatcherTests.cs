using Flowpull.Core.Models;
using Flowpull.Core.Proxy;
using Flowpull.Engine.Models;

namespace Flowpull.Tests.Core;

public sealed class ProxyRuleMatcherTests
{
    [Theory]
    [InlineData("sub.example.com", "*.example.com", true)]
    [InlineData("a.b.example.com", "*.example.com", true)]
    [InlineData("evil-example.com", "*.example.com", false)]
    [InlineData("cdn01.test.org", "cdn??.test.org", true)]
    [InlineData("api.alpha.com", "foo.com; *.alpha.com", true)]
    public void IsHostMatch_HandlesWildcardsCorrectly(string host, string pattern, bool expected)
    {
        Assert.Equal(expected, ProxyRuleMatcher.IsHostMatch(host, pattern));
    }

    [Fact]
    public void Resolve_RespectsPriorityDisabledAndOverride()
    {
        var p1 = ProxyConfig.Http("127.0.0.1", 8001);
        var p2 = ProxyConfig.Socks5("127.0.0.1", 9001);
        var pOverride = ProxyConfig.Direct;
        var pDefault = ProxyConfig.System;

        var rules = new[]
        {
            new ProxyRule(Guid.NewGuid(), "Disabled High Priority", "*.example.com", 1, false, p1, DateTimeOffset.UtcNow),
            new ProxyRule(Guid.NewGuid(), "Lower Priority", "*.example.com", 20, true, p1, DateTimeOffset.UtcNow),
            new ProxyRule(Guid.NewGuid(), "Specific Priority", "files.example.com", 5, true, p2, DateTimeOffset.UtcNow)
        };

        var res1 = ProxyRuleMatcher.Resolve(new Uri("https://files.example.com/a.zip"), rules, pDefault);
        Assert.Equal(p2, res1.Proxy);
        Assert.False(res1.IsManualOverride);

        var res2 = ProxyRuleMatcher.Resolve(new Uri("https://cdn.example.com/a.zip"), rules, pDefault);
        Assert.Equal(p1, res2.Proxy);

        var res3 = ProxyRuleMatcher.Resolve(new Uri("https://other.net/a.zip"), rules, pDefault);
        Assert.Equal(pDefault, res3.Proxy);
        Assert.Null(res3.MatchedRule);

        var res4 = ProxyRuleMatcher.Resolve(new Uri("https://files.example.com/a.zip"), rules, pDefault, pOverride);
        Assert.Equal(pOverride, res4.Proxy);
        Assert.True(res4.IsManualOverride);
    }
}
