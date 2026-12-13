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
    public void ConnectConversationRelay_KeypadInput_TurnsOnDtmfAndLetsKeysInterrupt()
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Enter your PIN", keypadInput: true);

        xml.Should().Contain("dtmfDetection=\"true\"");
        xml.Should().Contain("welcomeGreetingInterruptible=\"any\"");
        xml.Should().Contain("interruptible=\"any\"");
    }

    [Fact]
    public void ConnectConversationRelay_WithoutKeypad_HasNoDtmf() =>
        TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi").Should().NotContain("dtmfDetection");

    [Fact]
    public void ConnectConversationRelay_DefaultSpeech_UsesFluxAndIgnoresBackchannel()
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi", speech: new SpeechOptions());

        xml.Should().Contain("transcriptionProvider=\"Deepgram\"")
            .And.Contain("speechModel=\"flux\"")
            .And.Contain("ignoreBackchannel=\"true\"")
            .And.NotContain("eotThreshold")
            .And.NotContain("interruptSensitivity");
    }

    [Fact]
    public void ConnectConversationRelay_TunedSpeech_AddsThresholdAndSensitivity()
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi",
            speech: new SpeechOptions { EndOfTurnThreshold = 0.6, InterruptSensitivity = "Medium" });

        xml.Should().Contain("eotThreshold=\"0.6\"").And.Contain("interruptSensitivity=\"medium\"");
    }

    [Theory]
    [InlineData(0.4, "flux", "bad")]   // threshold out of Twilio's range, unknown sensitivity
    [InlineData(0.7, "nova-3-general", "")] // threshold only means something with Flux
    public void ConnectConversationRelay_IgnoresSettingsTwilioWouldReject(double threshold, string model, string sensitivity)
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi",
            speech: new SpeechOptions { SpeechModel = model, EndOfTurnThreshold = threshold, InterruptSensitivity = sensitivity });

        xml.Should().NotContain("eotThreshold").And.NotContain("interruptSensitivity");
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("")]   // the account's default provider may be Google
    public void ConnectConversationRelay_FluxWithoutDeepgram_LeavesTheModelOut(string provider)
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi",
            speech: new SpeechOptions { TranscriptionProvider = provider, EndOfTurnThreshold = 0.6 });

        xml.Should().NotContain("speechModel").And.NotContain("eotThreshold");
    }

    [Fact]
    public void ConnectConversationRelay_OtherModel_IsPassedThrough() =>
        TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi",
                speech: new SpeechOptions { TranscriptionProvider = "Google", SpeechModel = "telephony" })
            .Should().Contain("transcriptionProvider=\"Google\"").And.Contain("speechModel=\"telephony\"");

    [Fact]
    public void ConnectConversationRelay_SpeechSwitchedOff_LeavesTwilioDefaults()
    {
        var xml = TwiMLBuilder.ConnectConversationRelay("wss://x/relay", "Hi",
            speech: new SpeechOptions { TranscriptionProvider = "", SpeechModel = "", IgnoreBackchannel = false });

        xml.Should().NotContain("transcriptionProvider").And.NotContain("speechModel").And.NotContain("ignoreBackchannel");
    }

    [Fact]
    public async Task FoundryWarmUp_WithBadSettings_DoesNotThrow()
    {
        var generator = new FoundryVoiceReplyGenerator(Microsoft.Extensions.Options.Options.Create(new VoiceOptions { FoundryEndpoint = "" }));

        var warmUp = () => generator.WarmUpAsync(CancellationToken.None);

        await warmUp.Should().NotThrowAsync();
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
    [InlineData("https://api.example.com:8443", "wss", "/api/voice/relay", null, "wss://api.example.com:8443/api/voice/relay")]
    [InlineData("https://api.example.com:443", "wss", "/api/voice/relay", null, "wss://api.example.com/api/voice/relay")]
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

    private static readonly VoiceOptions TwoLines = new()
    {
        Lines =
        [
            new VoiceLine { PhoneNumber = "+15550100001", OrgId = "org-a", Pin = "1111", AllowedCallers = ["+15559990000", "+15550100002"] },
            new VoiceLine { PhoneNumber = "+15550100002", OrgId = "org-b", Pin = "2222", AllowedCallers = ["+15559990000", "+15550100001"] },
        ],
    };

    [Fact]
    public void ResolveLine_Inbound_UsesTheNumberDialled()
    {
        var r = TwoLines.ResolveLine("inbound", "+15550100002", "+15550100001");
        r.Status.Should().Be(LineStatus.Allowed);
        r.Line!.OrgId.Should().Be("org-a");
    }

    [Fact]
    public void ResolveLine_Outbound_UsesTheNumberWeCallFrom()
    {
        var r = TwoLines.ResolveLine("outbound-api", "+15550100002", "+15550100001");
        r.Line!.OrgId.Should().Be("org-b");
    }

    [Fact]
    public void ResolveLine_InboundToUnknownNumber_IgnoresAConfiguredCallerNumber() =>
        TwoLines.ResolveLine("inbound", "+15550100001", "+15557777777").Status.Should().Be(LineStatus.NotConfigured);

    [Fact]
    public void ResolveLine_CallerNotListed_IsRefused() =>
        TwoLines.ResolveLine("inbound", "+15551234567", "+15550100001").Status.Should().Be(LineStatus.CallerNotAllowed);

    [Fact]
    public void ResolveLine_MissingDirection_IsTreatedAsInbound() =>
        TwoLines.ResolveLine(null, "+15559990000", "+15550100001").Line!.OrgId.Should().Be("org-a");

    [Fact]
    public void ResolveLine_RealDataLineWithoutPin_IsRefused()
    {
        var options = new VoiceOptions { Lines = [new VoiceLine { PhoneNumber = "+15550100001", AllowedCallers = ["+15559990000"] }] };
        options.ResolveLine("inbound", "+15559990000", "+15550100001").Status.Should().Be(LineStatus.PinNotConfigured);
    }

    [Fact]
    public void ResolveLine_PublicDemoLine_NeedsNoPin()
    {
        var options = new VoiceOptions { Lines = [new VoiceLine { PhoneNumber = "+15550100001", AllowAnyCaller = true }] };
        options.ResolveLine("inbound", "+15551234567", "+15550100001").Status.Should().Be(LineStatus.Allowed);
    }

    [Theory]
    [InlineData("2468", true)]
    [InlineData(" 2468", false)]
    [InlineData("246", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void PinMatches_ExactDigitsOnly(string? entered, bool expected) =>
        new VoiceLine { Pin = "2468" }.PinMatches(entered).Should().Be(expected);

    [Fact]
    public void Allows_AnyCallerOnlyWhenExplicitlyEnabled()
    {
        new VoiceLine().Allows("+15551234567").Should().BeFalse();
        new VoiceLine { AllowAnyCaller = true }.Allows("+15551234567").Should().BeTrue();
    }
}

public class SpokenDigitsTests
{
    [Theory]
    [InlineData("Two four six eight.", "2468")]
    [InlineData("2468", "2468")]
    [InlineData("1-2-3-4", "1234")]
    [InlineData("1, 2, 3, 4", "1234")]
    [InlineData("My PIN is oh five nine one", "0591")]
    [InlineData("What's our failure rate?", "")]
    public void Extract_ReadsDigitsFromSpeech(string speech, string expected) =>
        SpokenDigits.Extract(speech).Should().Be(expected);

    [Fact]
    public void Extract_CapsLength() =>
        SpokenDigits.Extract(new string('1', 40)).Should().HaveLength(16);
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

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    public void Parse_NonObjectRoot_IsUnknownNotAnException(string json) =>
        RelayInbound.Parse(json).Should().BeOfType<UnknownMessage>();

    [Fact]
    public void Parse_UnknownType() =>
        RelayInbound.Parse("""{"type":"info"}""").Should().Be(new UnknownMessage("info"));

    [Fact]
    public void Text_SerializesTokenAndLast() =>
        RelayOutbound.Text("Hello", last: false).Should().Be("""{"type":"text","token":"Hello","last":false}""");
}
