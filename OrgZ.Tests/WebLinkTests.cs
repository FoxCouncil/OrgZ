// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// What OrgZ hands to the operating system when a link is clicked. The link text can come from
/// a podcast feed, a radio directory or another computer's shared library, so only a web
/// address is ever handed over.
/// </summary>
public class WebLinkTests
{
    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://example.com/show?id=1&x=2")]
    [InlineData("HTTPS://EXAMPLE.COM/Path")]
    [InlineData("  https://example.com/padded  ")]
    [InlineData("http://192.168.1.20:8080/")]
    public void A_web_address_is_opened(string url)
    {
        string? opened = null;

        Assert.True(WebLink.Open(url, address => opened = address));

        Assert.NotNull(opened);
        Assert.StartsWith("http", opened);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("file://server/share/payload.exe")]
    [InlineData(@"\\server\share\payload.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData("/usr/bin/open")]
    [InlineData("search-ms:query=x&crumb=location:%5C%5Chost%5Cshare")]
    [InlineData("ms-settings:privacy")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>1</script>")]
    [InlineData("mailto:show@example.com")]
    [InlineData("ftp://example.com/file")]
    [InlineData("example.com/page")]
    [InlineData("www.example.com")]
    [InlineData("http:///no-host")]
    [InlineData("calc.exe")]
    public void Anything_else_is_not_opened(string? url)
    {
        var launched = false;

        Assert.False(WebLink.Open(url, _ => launched = true));

        Assert.False(launched);
        Assert.False(WebLink.IsWeb(url));
    }

    [Fact]
    public void The_address_handed_over_is_escaped()
    {
        string? opened = null;

        WebLink.Open("https://example.com/a b\" --flag", address => opened = address);

        Assert.NotNull(opened);
        Assert.DoesNotContain(" ", opened);
        Assert.DoesNotContain("\"", opened);
    }

    [Fact]
    public void A_system_that_cannot_open_the_address_is_reported_not_thrown()
    {
        Assert.False(WebLink.Open("https://example.com/", _ => throw new InvalidOperationException("no browser")));
    }
}
