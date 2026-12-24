using StrictBff.AspNetCore.Sessions;
using Xunit;

namespace BffHost.Tests;

// A browser removes "." and ".." path segments before it resolves a URL, so a value that passes a
// leading-characters check can still resolve to a path that starts with "//", which the trampoline's
// location.replace reads as a scheme-relative URL to another host.
[Trait("Category", "SecurityInvariant")]
public sealed class ReturnUrlTests
{
    [Theory]
    [InlineData("/.//evil.example")]
    [InlineData("/./")]
    [InlineData("/%2e//evil.example")]
    [InlineData("/%2E//evil.example")]
    [InlineData("/..//evil.example")]
    [InlineData("/%2e%2e//evil.example")]
    [InlineData("/.%2e//evil.example")]
    [InlineData("/a/..//evil.example")]
    [InlineData("/a/%2E%2E//evil.example")]
    [InlineData("/a/.")]
    public void NormalizeLocalReturnUrl_RejectsDotSegments(string returnUrl)
    {
        Assert.Equal("/", SessionLifecycleService.NormalizeLocalReturnUrl(returnUrl));
    }

    [Theory]
    [InlineData("/settings?filter=active")]
    [InlineData("/files/report.v2")]
    [InlineData("/.well-known/thing")]
    [InlineData("/a/...")]
    [InlineData("/search?q=../x")]
    [InlineData("/page#./section")]
    public void NormalizeLocalReturnUrl_KeepsPathsWithoutDotSegments(string returnUrl)
    {
        Assert.Equal(returnUrl, SessionLifecycleService.NormalizeLocalReturnUrl(returnUrl));
    }
}
