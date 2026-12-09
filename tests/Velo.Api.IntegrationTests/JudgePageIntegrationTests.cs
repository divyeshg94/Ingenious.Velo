using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Velo.Voice;

namespace Velo.Api.IntegrationTests;

/// <summary>VoiceApiFactory plus a public demo line (any caller, cap of 2 calls a day) and its judge page.</summary>
public class PublicLineApiFactory : VoiceApiFactory
{
    public const string DemoNumber = "+15550100002";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Voice:Lines:1:PhoneNumber"] = DemoNumber,
            ["Voice:Lines:1:OrgId"] = "demo-org",
            ["Voice:Lines:1:ProjectId"] = "demo-proj",
            ["Voice:Lines:1:AllowAnyCaller"] = "true",
            ["Voice:PublicLineMaxCallsPerDay"] = "2",
            ["Voice:JudgePage:PhoneNumber"] = DemoNumber,
            ["Voice:JudgePage:RepoUrl"] = "https://github.com/divyeshg94/Ingenious.Velo",
            ["Voice:JudgePage:VideoUrl"] = "javascript:alert(1)",
        }));
    }
}

public class JudgePageIntegrationTests(PublicLineApiFactory factory) : IClassFixture<PublicLineApiFactory>
{
    [Fact]
    public async Task JudgePage_ShowsTheDemoNumberAndSafeLinksOnly()
    {
        var response = await factory.CreateClient().GetAsync(VoiceEndpoints.JudgePagePath);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().StartWith("default-src 'none'");
        body.Should().Contain("href=\"tel:+15550100002\"").And.Contain("+1 (555) 010-0002");
        body.Should().Contain("https://github.com/divyeshg94/Ingenious.Velo");
        body.Should().NotContain("javascript:").And.NotContain("Watch the demo video");
        body.Should().Contain("up to 2 calls a day");
        body.Should().NotContain(VoiceApiFactory.OurNumber, "the PIN line's number must never be published");
    }

    [Fact]
    public async Task PublicLine_TurnsCallersAwayOnceTodaysCapIsReached_AndDoesNotCountOtherLines()
    {
        var client = factory.CreateClient();

        // The PIN line isn't counted toward the public line's cap.
        (await SendAsync(client, "CA-pin", VoiceApiFactory.OnCallEngineer, VoiceApiFactory.OurNumber, "inbound"))
            .Should().Contain("ConversationRelay");

        (await SendAsync(client, "CA-1", "+15551110001", PublicLineApiFactory.DemoNumber, "inbound"))
            .Should().Contain("ConversationRelay").And.NotContain("dtmfDetection");
        (await SendAsync(client, "CA-2", "+15551110002", PublicLineApiFactory.DemoNumber, "inbound"))
            .Should().Contain("ConversationRelay");

        // Twilio sending CA-2's webhook again doesn't use up the last slot.
        (await SendAsync(client, "CA-2", "+15551110002", PublicLineApiFactory.DemoNumber, "inbound"))
            .Should().Contain("ConversationRelay");

        var third = await SendAsync(client, "CA-3", "+15551110003", PublicLineApiFactory.DemoNumber, "inbound");
        third.Should().Contain("taken all the calls it can today").And.Contain("<Hangup />").And.NotContain("ConversationRelay");

        // A call Velo places from the demo line is never turned away by the cap.
        (await SendAsync(client, "CA-out", PublicLineApiFactory.DemoNumber, "+15551110004", "outbound-api"))
            .Should().Contain("ConversationRelay");
    }

    private static async Task<string> SendAsync(HttpClient client, string callSid, string from, string to, string direction)
    {
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = callSid, ["From"] = from, ["To"] = to, ["Direction"] = direction,
        };
        var request = new HttpRequestMessage(HttpMethod.Post, VoiceEndpoints.TwimlPath) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", TwilioRequestValidator.ComputeSignature(
            VoiceApiFactory.AuthToken, VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, form));
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }
}

public class JudgePageNotServedIntegrationTests(VoiceApiFactory factory) : IClassFixture<VoiceApiFactory>
{
    [Fact]
    public async Task JudgePage_WithNoDemoNumberConfigured_IsNotFound()
    {
        var response = await factory.CreateClient().GetAsync(VoiceEndpoints.JudgePagePath);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task JudgePage_PointingAtALineThatNeedsAPin_IsNotFound()
    {
        var client = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(c => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Voice:JudgePage:PhoneNumber"] = VoiceApiFactory.OurNumber }))).CreateClient();

        var response = await client.GetAsync(VoiceEndpoints.JudgePagePath);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

public class JudgePageVoiceDisabledIntegrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task JudgePage_WhenVoiceDisabled_IsNotMapped()
    {
        var response = await factory.CreateClient().GetAsync(VoiceEndpoints.JudgePagePath);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
