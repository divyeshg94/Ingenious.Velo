using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Velo.Voice;

namespace Velo.Api.IntegrationTests;

/// <summary>ApiFactory with Velo On-Call switched on and the model replaced by a scripted reply.</summary>
public class VoiceApiFactory : ApiFactory
{
    public const string PublicBaseUrl = "https://voice.test.example";
    public const string AuthToken = "test-twilio-auth-token";
    public const string OurNumber = "+15550100001";
    public const string OnCallEngineer = "+15559990000";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Voice:Enabled"] = "true",
            ["Voice:PublicBaseUrl"] = PublicBaseUrl,
            ["Voice:TwilioAuthToken"] = AuthToken,
            ["Voice:Lines:0:PhoneNumber"] = OurNumber,
            ["Voice:Lines:0:OrgId"] = "voice-org",
            ["Voice:Lines:0:ProjectId"] = "voice-proj",
            ["Voice:Lines:0:AllowedCallers:0"] = OnCallEngineer,
            ["Voice:Lines:0:Pin"] = "2468",
        }));

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IVoiceReplyGenerator>();
            services.AddSingleton<IVoiceReplyGenerator, EchoGenerator>();

            // The in-memory test database can't take SQL Server's session context; RLS is covered elsewhere.
            services.RemoveAll<IVoiceContextLoader>();
            services.AddSingleton<IVoiceContextLoader, CannedContextLoader>();
        });
    }

    private sealed class CannedContextLoader : IVoiceContextLoader
    {
        public Task<string> LoadAsync(VoiceLine line, CancellationToken ct) =>
            Task.FromResult(IVoiceContextLoader.Format("CFR 4% [Elite]", "3 runs", "2 PRs"));
    }

    private sealed class EchoGenerator : IVoiceReplyGenerator
    {
        public async IAsyncEnumerable<string> StreamReplyAsync(
            VoiceCallContext call, IReadOnlyList<VoiceTurn> history, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return "You asked: ";
            yield return history[^1].Text;
        }
    }
}

public class VoiceEndpointsIntegrationTests(VoiceApiFactory factory) : IClassFixture<VoiceApiFactory>
{
    private static readonly Dictionary<string, string> CallForm = new()
    {
        ["CallSid"] = "CA123",
        ["From"] = VoiceApiFactory.OnCallEngineer,
        ["To"] = VoiceApiFactory.OurNumber,
        ["Direction"] = "inbound",
    };

    private static HttpRequestMessage TwimlRequest(Dictionary<string, string> form, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, VoiceEndpoints.TwimlPath)
        {
            Content = new FormUrlEncodedContent(form),
        };
        if (signature is not null) request.Headers.Add("X-Twilio-Signature", signature);
        return request;
    }

    private static string Sign(string url, Dictionary<string, string>? form = null) =>
        TwilioRequestValidator.ComputeSignature(VoiceApiFactory.AuthToken, url, form);

    [Fact]
    public async Task Twiml_WithValidSignature_ConnectsToRelay()
    {
        var signature = Sign(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, CallForm);

        var response = await factory.CreateClient().SendAsync(TwimlRequest(CallForm, signature));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        body.Should().Contain("<ConversationRelay url=\"wss://voice.test.example/api/voice/relay\"");
        body.Should().Contain("speechModel=\"flux\"").And.Contain("ignoreBackchannel=\"true\"");
        body.Should().Contain("dtmfDetection=\"true\"").And.Contain("enter your PIN");
    }

    [Fact]
    public async Task Twiml_WithBadSignature_IsForbidden()
    {
        var response = await factory.CreateClient().SendAsync(TwimlRequest(CallForm, "forged"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Twiml_WithoutSignature_IsForbidden()
    {
        var response = await factory.CreateClient().SendAsync(TwimlRequest(CallForm, null));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Twiml_ForUnconfiguredNumber_SaysSoAndHangsUp()
    {
        var form = new Dictionary<string, string>(CallForm) { ["To"] = "+15550000000" };
        var signature = Sign(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, form);

        var body = await (await factory.CreateClient().SendAsync(TwimlRequest(form, signature))).Content.ReadAsStringAsync();

        body.Should().Contain("<Hangup />").And.NotContain("ConversationRelay");
    }

    [Fact]
    public async Task Twiml_FromCallerNotOnTheList_IsTurnedAway()
    {
        var form = new Dictionary<string, string>(CallForm) { ["From"] = "+15551234567" };
        var signature = Sign(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, form);

        var body = await (await factory.CreateClient().SendAsync(TwimlRequest(form, signature))).Content.ReadAsStringAsync();

        body.Should().Contain("isn't allowed").And.Contain("<Hangup />").And.NotContain("ConversationRelay");
    }

    [Fact]
    public async Task Relay_WithBadSignature_IsRejected()
    {
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = r => r.Headers["X-Twilio-Signature"] = "forged";

        var connect = () => client.ConnectAsync(new Uri("ws://localhost" + VoiceEndpoints.RelayPath), CancellationToken.None);

        await connect.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Relay_FullCall_StreamsAnswerToPrompt()
    {
        var client = factory.Server.CreateWebSocketClient();
        var signature = Sign("wss://voice.test.example" + VoiceEndpoints.RelayPath);
        client.ConfigureRequest = r => r.Headers["X-Twilio-Signature"] = signature;

        using var socket = await client.ConnectAsync(new Uri("ws://localhost" + VoiceEndpoints.RelayPath), CancellationToken.None);
        await SendAsync(socket, $$"""{"type":"setup","callSid":"CA123","from":"+15559990000","to":"{{VoiceApiFactory.OurNumber}}","direction":"inbound"}""");
        foreach (var d in new[] { "2", "4", "6", "8", "#" })
            await SendAsync(socket, $$"""{"type":"dtmf","digit":"{{d}}"}""");
        await SendAsync(socket, """{"type":"prompt","voicePrompt":"How are deploys?","last":true}""");

        var received = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!received.Any(m => m.Contains("\"token\":\"\",\"last\":true")))
            received.Add(await ReceiveAsync(socket, timeout.Token));

        received.Should().Equal(
            """{"type":"text","token":"Thanks, you're in. What would you like to know?","last":true}""",
            """{"type":"text","token":"You asked: ","last":false}""",
            """{"type":"text","token":"How are deploys?","last":false}""",
            """{"type":"text","token":"","last":true}""");

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }

    private static Task SendAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var result = await socket.ReceiveAsync(buffer, ct);
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }
}

public class VoiceDisabledIntegrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Twiml_WhenVoiceDisabled_IsNotMapped()
    {
        var response = await factory.CreateClient().PostAsync(VoiceEndpoints.TwimlPath, new FormUrlEncodedContent([]));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
