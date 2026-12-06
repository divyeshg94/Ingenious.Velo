using FluentAssertions;
using Velo.Voice;
using Xunit;

namespace Velo.Api.Tests.Voice;

public class TwilioRequestValidatorTests
{
    // Example from Twilio's webhook security docs.
    private const string AuthToken = "12345";
    private const string Url = "https://mycompany.com/myapp.php?foo=1&bar=2";
    private static readonly Dictionary<string, string> Params = new()
    {
        ["CallSid"] = "CA1234567890ABCDE",
        ["Caller"] = "+12349013030",
        ["Digits"] = "1234",
        ["From"] = "+12349013030",
        ["To"] = "+18005551212",
    };

    [Fact]
    public void ComputeSignature_MatchesTwilioDocsExample() =>
        TwilioRequestValidator.ComputeSignature(AuthToken, Url, Params).Should().Be("0/KCTR6DLpKmkAf8muzZqo1nDgQ=");

    [Fact]
    public void IsValid_AcceptsCorrectSignature() =>
        TwilioRequestValidator.IsValid(AuthToken, Url, "0/KCTR6DLpKmkAf8muzZqo1nDgQ=", Params).Should().BeTrue();

    [Fact]
    public void IsValid_RejectsTamperedParams()
    {
        var tampered = new Dictionary<string, string>(Params) { ["To"] = "+18005550000" };
        TwilioRequestValidator.IsValid(AuthToken, Url, "0/KCTR6DLpKmkAf8muzZqo1nDgQ=", tampered).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-signature")]
    public void IsValid_RejectsMissingOrWrongSignature(string? signature) =>
        TwilioRequestValidator.IsValid(AuthToken, Url, signature, Params).Should().BeFalse();

    [Fact]
    public void IsValid_RejectsWhenAuthTokenNotConfigured() =>
        TwilioRequestValidator.IsValid("", Url, "0/KCTR6DLpKmkAf8muzZqo1nDgQ=", Params).Should().BeFalse();

    [Fact]
    public void IsValid_WebSocketUpgradeSignsWssUrlWithoutParams() =>
        TwilioRequestValidator.IsValid(AuthToken, "wss://api.example.com/api/voice/relay", "4op8dst9oo/gjuj5jMBRpIO4yYg=")
            .Should().BeTrue();
}

public class TwiMLBuilderTests
{
    [Fact]
    public void ConnectConversationRelay_PointsAtRelayAndEscapesGreeting()
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://api.example.com/api/voice/relay", "Hi & welcome", "en-US-Journey-O");

        xml.Should().StartWith("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        xml.Should().Contain("<Response><Connect><ConversationRelay url=\"wss://api.example.com/api/voice/relay\"");
        xml.Should().Contain("welcomeGreeting=\"Hi &amp; welcome\"");
        xml.Should().Contain("voice=\"en-US-Journey-O\"");
    }

    [Fact]
    public void ConnectConversationRelay_OmitsVoiceWhenNotSet() =>
        TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi").Should().NotContain("voice=");

    [Fact]
    public void SayAndHangUp_SaysThenHangsUp() =>
        TwiMLBuilder.SayAndHangUp("Goodbye.").Should().EndWith("<Response><Say>Goodbye.</Say><Hangup /></Response>");
}

public class VoiceEndpointsUrlTests
{
    [Theory]
    [InlineData("https://api.example.com", "https", "/api/voice/twiml", null, "https://api.example.com/api/voice/twiml")]
    [InlineData("https://api.example.com/", "wss", "/api/voice/relay", null, "wss://api.example.com/api/voice/relay")]
    [InlineData("https://host.example.com/velo", "wss", "/api/voice/relay", "?a=1", "wss://host.example.com/velo/api/voice/relay?a=1")]
    public void BuildPublicUrl_RebuildsTheUrlTwilioSigned(string baseUrl, string scheme, string path, string? query, string expected) =>
        VoiceEndpoints.BuildPublicUrl(baseUrl, scheme, path, query).Should().Be(expected);
}

public class VoiceOptionsTests
{
    [Theory]
    [InlineData("+1 (555) 010-0001")]
    [InlineData("+15550100001")]
    public void FindLine_MatchesNumbersIgnoringFormatting(string dialled)
    {
        var options = new VoiceOptions
        {
            Lines = [new VoiceLine { PhoneNumber = "+1 555 010 0001", OrgId = "org", ProjectId = "proj" }],
        };

        options.FindLine(dialled)!.OrgId.Should().Be("org");
    }

    [Fact]
    public void FindLine_ReturnsNullForUnknownNumber() =>
        new VoiceOptions().FindLine("+15550100001").Should().BeNull();
}

public class RelayMessagesTests
{
    [Fact]
    public void Parse_Setup() =>
        RelayInbound.Parse("""{"type":"setup","callSid":"CA1","from":"+1555","to":"+1666","direction":"inbound"}""")
            .Should().Be(new SetupMessage("CA1", "+1555", "+1666", "inbound"));

    [Fact]
    public void Parse_PromptDefaultsLastToTrue() =>
        RelayInbound.Parse("""{"type":"prompt","voicePrompt":"How are we doing?","lang":"en-US"}""")
            .Should().Be(new PromptMessage("How are we doing?", "en-US", true));

    [Fact]
    public void Parse_PartialPrompt() =>
        RelayInbound.Parse("""{"type":"prompt","voicePrompt":"How","last":false}""")
            .Should().Be(new PromptMessage("How", null, false));

    [Fact]
    public void Parse_Interrupt() =>
        RelayInbound.Parse("""{"type":"interrupt","utteranceUntilInterrupt":"Your deploys","durationUntilInterruptMs":900}""")
            .Should().Be(new InterruptMessage("Your deploys"));

    [Fact]
    public void Parse_UnknownType() =>
        RelayInbound.Parse("""{"type":"info"}""").Should().Be(new UnknownMessage("info"));

    [Fact]
    public void Text_SerializesTokenAndLast() =>
        RelayOutbound.Text("Hello", last: false).Should().Be("""{"type":"text","token":"Hello","last":false}""");
}
