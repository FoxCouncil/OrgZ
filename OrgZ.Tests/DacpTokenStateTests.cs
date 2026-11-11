// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput.AirPlay;

namespace OrgZ.Tests;

/// <summary>
/// What the log records about the token on each request to the AirPlay control endpoint. The
/// record is the evidence that decides whether the token can later be required, so it must say
/// the right thing and must never hold the token.
/// </summary>
public class DacpTokenStateTests
{
    private const string Ours = "1804289383";

    [Fact]
    public void A_request_that_echoes_the_token_matches()
    {
        var request = $"GET /ctrl-int/1/playpause HTTP/1.1\r\nHost: den.local\r\nActive-Remote: {Ours}\r\n\r\n";

        Assert.Equal("matches", DacpControlServer.TokenState(request, Ours));
    }

    [Fact]
    public void A_request_with_another_token_differs()
    {
        var request = "GET /ctrl-int/1/playpause HTTP/1.1\r\nActive-Remote: 42\r\n\r\n";

        Assert.Equal("differs", DacpControlServer.TokenState(request, Ours));
    }

    [Fact]
    public void A_request_with_no_token_is_absent()
    {
        var request = "GET /ctrl-int/1/getproperty?properties=dmcp.volume HTTP/1.1\r\nHost: den.local\r\n\r\n";

        Assert.Equal("absent", DacpControlServer.TokenState(request, Ours));
    }

    [Fact]
    public void The_header_name_is_matched_in_any_case()
    {
        var request = $"GET /ctrl-int/1/pause HTTP/1.1\r\nactive-remote:   {Ours}  \r\n\r\n";

        Assert.Equal("matches", DacpControlServer.TokenState(request, Ours));
    }

    [Fact]
    public void A_token_in_the_request_line_is_not_a_header()
    {
        var request = $"GET /ctrl-int/1/pause?Active-Remote:{Ours} HTTP/1.1\r\nHost: den.local\r\n\r\n";

        Assert.Equal("absent", DacpControlServer.TokenState(request, Ours));
    }

    [Theory]
    [InlineData("Active-Remote: 1804289383")]
    [InlineData("Active-Remote: 99999")]
    [InlineData("X-Other: 1804289383")]
    public void What_is_recorded_never_holds_a_token(string header)
    {
        var request = $"GET /ctrl-int/1/pause HTTP/1.1\r\n{header}\r\n\r\n";

        var recorded = DacpControlServer.TokenState(request, Ours);

        // Neither the sender's token nor the one the caller presented goes into the log.
        Assert.DoesNotContain(Ours, recorded);
        Assert.DoesNotContain("99999", recorded);
    }
}
