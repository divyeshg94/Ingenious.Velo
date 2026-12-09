using FluentAssertions;
using Velo.Voice;
using Xunit;

namespace Velo.Api.Tests.Voice;

public class PublicLineCallLimiterTests
{
    private static readonly VoiceLine PublicLine = new() { PhoneNumber = "+1 555 010 0002", AllowAnyCaller = true };

    [Fact]
    public void CountsCallsPerUtcDay_AndStartsAgainTheNextDay()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero));
        var limiter = new InMemoryPublicLineCallLimiter(time);

        limiter.TryStartCall(PublicLine, "CA1", 2).Should().BeTrue();
        limiter.TryStartCall(new VoiceLine { PhoneNumber = "+15550100002", AllowAnyCaller = true }, "CA2", 2)
            .Should().BeTrue("the same number written differently is the same line");
        limiter.TryStartCall(PublicLine, "CA3", 2).Should().BeFalse();

        time.Now = time.Now.AddHours(2);
        limiter.TryStartCall(PublicLine, "CA4", 2).Should().BeTrue();
    }

    [Fact]
    public void ARetriedWebhookForACallAlreadyLetIn_IsLetInAgainWithoutCounting()
    {
        var limiter = new InMemoryPublicLineCallLimiter(TimeProvider.System);

        limiter.TryStartCall(PublicLine, "CA1", 2).Should().BeTrue();
        limiter.TryStartCall(PublicLine, "CA2", 2).Should().BeTrue();
        limiter.TryStartCall(PublicLine, "CA1", 2).Should().BeTrue("Twilio sent CA1's webhook again");
        limiter.TryStartCall(PublicLine, "CA2", 2).Should().BeTrue();
        limiter.TryStartCall(PublicLine, "CA3", 2).Should().BeFalse();
        limiter.TryStartCall(PublicLine, "CA3", 2).Should().BeFalse("a call turned away stays turned away");
    }

    [Fact]
    public void NeverCountsLinesThatDontAllowAnyCaller()
    {
        var limiter = new InMemoryPublicLineCallLimiter(TimeProvider.System);
        var pinLine = new VoiceLine { PhoneNumber = "+15550100001", Pin = "2468" };

        for (var i = 0; i < 5; i++) limiter.TryStartCall(pinLine, $"CA{i}", 1).Should().BeTrue();
    }

    [Fact]
    public void ZeroTurnsTheCapOff()
    {
        var limiter = new InMemoryPublicLineCallLimiter(TimeProvider.System);
        for (var i = 0; i < 5; i++) limiter.TryStartCall(PublicLine, $"CA{i}", 0).Should().BeTrue();
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

public class JudgePageTests
{
    private static VoiceOptions Options(string judgeNumber, bool allowAnyCaller, string? repo = null, string? video = null) => new()
    {
        Lines = [new VoiceLine { PhoneNumber = "+15550100002", AllowAnyCaller = allowAnyCaller, Pin = allowAnyCaller ? null : "1234" }],
        JudgePage = new JudgePageOptions { PhoneNumber = judgeNumber, RepoUrl = repo, VideoUrl = video },
    };

    [Fact]
    public void FindPublicLine_OnlyReturnsALineThatAllowsAnyCaller()
    {
        JudgePage.FindPublicLine(Options("+15550100002", allowAnyCaller: true)).Should().NotBeNull();
        JudgePage.FindPublicLine(Options("+15550100002", allowAnyCaller: false)).Should().BeNull();
        JudgePage.FindPublicLine(Options("", allowAnyCaller: true)).Should().BeNull();
        JudgePage.FindPublicLine(Options("+15559999999", allowAnyCaller: true)).Should().BeNull();
    }

    [Fact]
    public void Render_ShowsHttpsLinksAndDropsAnythingElse()
    {
        var o = Options("+15550100002", true, repo: "https://github.com/x/y\"><script>", video: "http://example.com/v");
        var html = JudgePage.Render(o, o.Lines[0]);

        html.Should().NotContain("<script>").And.NotContain("http://example.com");
        html.Should().Contain("Read the source code").And.NotContain("Watch the demo video");
    }

    [Theory]
    [InlineData("+15550100002", "+1 (555) 010-0002")]
    [InlineData("+1 555-010-0002", "+1 (555) 010-0002")]
    [InlineData("+447700900123", "+447700900123")]
    public void FormatNumber_FormatsNorthAmericanNumbers(string input, string expected) =>
        JudgePage.FormatNumber(input).Should().Be(expected);

    [Theory]
    [InlineData("https://youtu.be/abc", "https://youtu.be/abc")]
    [InlineData("http://youtu.be/abc", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SafeHttpsUrl_OnlyAllowsHttps(string? input, string? expected) =>
        JudgePage.SafeHttpsUrl(input).Should().Be(expected);
}
