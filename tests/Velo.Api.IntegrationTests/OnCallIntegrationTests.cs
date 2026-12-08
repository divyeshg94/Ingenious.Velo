using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Velo.Voice;
using Velo.Voice.OnCall;

namespace Velo.Api.IntegrationTests;

/// <summary>Velo On-Call with an on-call number set, and Twilio and Azure DevOps replaced by recorders.</summary>
public class OnCallApiFactory : VoiceApiFactory
{
    public const string TwilioCallSid = "CA900";
    public RecordingCallPlacer Placer { get; } = new();
    public RecordingWorkItemCreator WorkItems { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Voice:TwilioAccountSid"] = "AC-test",
            ["Voice:Lines:0:OnCallNumber"] = OnCallEngineer,
            ["Voice:Lines:0:AdoWorkItemToken"] = "fake-test-token",
        }));

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ITwilioCallPlacer>();
            services.AddSingleton<ITwilioCallPlacer>(Placer);
            services.RemoveAll<IIncidentWorkItemCreator>();
            services.AddSingleton<IIncidentWorkItemCreator>(WorkItems);
        });
    }

    public sealed class RecordingCallPlacer : ITwilioCallPlacer
    {
        private readonly TaskCompletionSource<(string From, string To, string Url)> _placed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(string From, string To, string Url)> Placed => _placed.Task;

        public Task<string> PlaceCallAsync(string from, string to, string twimlUrl, CancellationToken ct)
        {
            _placed.TrySetResult((from, to, twimlUrl));
            return Task.FromResult(TwilioCallSid);
        }
    }

    public sealed class RecordingWorkItemCreator : IIncidentWorkItemCreator
    {
        public ConcurrentQueue<FailedDeployment> Created { get; } = new();

        public Task<int> CreateAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct)
        {
            Created.Enqueue(deployment);
            return Task.FromResult(31);
        }
    }
}

public class OnCallIntegrationTests(OnCallApiFactory factory) : IClassFixture<OnCallApiFactory>
{
    private static string Sign(string url, Dictionary<string, string>? form = null) =>
        TwilioRequestValidator.ComputeSignature(VoiceApiFactory.AuthToken, url, form);

    [Fact]
    public async Task FailedDeploy_RingsTheEngineer_AndASpokenYesOpensTheIncident()
    {
        // 1. A failed deployment reaches the voice layer. (The webhook's wiring to this is unit-tested:
        //    the in-memory test database can't take the SQL session context the webhook sets.)
        var failure = new FailedDeployment(
            "voice-org", "voice-proj", "Deploy to Prod", "20261207.4", DateTimeOffset.Parse("2026-12-07T09:12:00Z"), "Dana Lee",
            DateTimeOffset.Parse("2026-12-06T18:00:00Z"), [new IncidentPullRequest(112, "Move retries into the queue client")]);
        var outcome = await factory.Services.GetRequiredService<IFailedDeployCaller>().CallAsync(failure, CancellationToken.None);
        outcome.Should().Be(OnCallOutcome.CallPlaced);

        // 2. Velo asked Twilio to call the on-call engineer from the project's line.
        var placed = await factory.Placer.Placed.WaitAsync(TimeSpan.FromSeconds(10));
        placed.From.Should().Be(VoiceApiFactory.OurNumber);
        placed.To.Should().Be(VoiceApiFactory.OnCallEngineer);
        placed.Url.Should().Be(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath);

        // 3. The engineer answers: Twilio fetches TwiML for the outbound call.
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = OnCallApiFactory.TwilioCallSid,
            ["From"] = VoiceApiFactory.OurNumber,
            ["To"] = VoiceApiFactory.OnCallEngineer,
            ["Direction"] = "outbound-api",
        };
        var twimlRequest = new HttpRequestMessage(HttpMethod.Post, VoiceEndpoints.TwimlPath) { Content = new FormUrlEncodedContent(form) };
        twimlRequest.Headers.Add("X-Twilio-Signature", Sign(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, form));
        var twiml = await (await factory.CreateClient().SendAsync(twimlRequest)).Content.ReadAsStringAsync();
        twiml.Should().Contain("A deployment just failed").And.Contain("enter your PIN").And.NotContain("Deploy to Prod");

        // 4. ConversationRelay: PIN, then the brief, then a spoken yes.
        var client = factory.Server.CreateWebSocketClient();
        var relaySignature = Sign("wss://voice.test.example" + VoiceEndpoints.RelayPath);
        client.ConfigureRequest = r => r.Headers["X-Twilio-Signature"] = relaySignature;
        using var socket = await client.ConnectAsync(new Uri("ws://localhost" + VoiceEndpoints.RelayPath), CancellationToken.None);

        await SendAsync(socket, $$"""{"type":"setup","callSid":"{{OnCallApiFactory.TwilioCallSid}}","from":"{{VoiceApiFactory.OurNumber}}","to":"{{VoiceApiFactory.OnCallEngineer}}","direction":"outbound-api"}""");
        foreach (var d in new[] { "2", "4", "6", "8", "#" })
            await SendAsync(socket, $$"""{"type":"dtmf","digit":"{{d}}"}""");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var brief = await ReceiveAsync(socket, timeout.Token);
        brief.Should().Contain("you're in").And.Contain("Deploy to Prod").And.Contain("20261207.4")
            .And.Contain("Dana Lee").And.Contain("number 112").And.Contain("Should I open an incident");
        factory.WorkItems.Created.Should().BeEmpty();

        await SendAsync(socket, """{"type":"prompt","voicePrompt":"Yes, go ahead.","last":true}""");
        var done = await ReceiveAsync(socket, timeout.Token);
        done.Should().Contain("I opened work item 31");

        factory.WorkItems.Created.Should().ContainSingle()
            .Which.Should().Be(failure);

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
