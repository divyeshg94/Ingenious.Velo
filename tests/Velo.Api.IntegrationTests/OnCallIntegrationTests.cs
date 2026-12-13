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
    public const string AuthorCallSid = "CA901";
    public RecordingCallPlacer Placer { get; } = new();
    public RecordingWorkItemCreator WorkItems { get; } = new();
    public RecordingRollbackStarter Rollback { get; } = new();
    public FixedAuthorLookup Authors { get; } = new();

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
            services.RemoveAll<IRollbackStarter>();
            services.AddSingleton<IRollbackStarter>(Rollback);
            services.RemoveAll<IPullRequestAuthorLookup>();
            services.AddSingleton<IPullRequestAuthorLookup>(Authors);
        });
    }

    public sealed class RecordingCallPlacer : ITwilioCallPlacer
    {
        private readonly TaskCompletionSource<(string From, string To, string Url)> _placed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(string From, string To, string Url)> Placed => _placed.Task;

        public ConcurrentQueue<(string From, string To, string Url)> All { get; } = new();

        public Task<string> PlaceCallAsync(string from, string to, string twimlUrl, CancellationToken ct)
        {
            _placed.TrySetResult((from, to, twimlUrl));
            All.Enqueue((from, to, twimlUrl));
            return Task.FromResult(to == OnCallEngineer ? TwilioCallSid : AuthorCallSid);
        }
    }

    public sealed class RecordingRollbackStarter : IRollbackStarter
    {
        public int Started;
        public Task<StartedRun> StartAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct)
        {
            Interlocked.Increment(ref Started);
            return Task.FromResult(new StartedRun(321, "20261208.4"));
        }
    }

    public sealed class FixedAuthorLookup : IPullRequestAuthorLookup
    {
        public Dictionary<int, PullRequestAuthor> Authors { get; } = new();
        public Task<IReadOnlyDictionary<int, PullRequestAuthor>> FindContributorsAsync(
            VoiceLine line, IReadOnlyList<int> prIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, PullRequestAuthor>>(
                Authors.Where(a => prIds.Contains(a.Key)).ToDictionary(a => a.Key, a => a.Value));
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
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("One moment.");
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

/// <summary>The on-call line with a rollback pipeline and a PR author in its contacts.</summary>
public class OnCallRollbackApiFactory : OnCallApiFactory
{
    public const string Author = "+15557770000";

    public OnCallRollbackApiFactory() =>
        Authors.Authors[112] = new PullRequestAuthor("Dana Lee", "dana@contoso.com");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Voice:Lines:0:AdoPipelineToken"] = "fake-pipeline-token",
            ["Voice:Lines:0:RollbackPipelineId"] = "17",
            ["Voice:Lines:0:RollbackPipelineName"] = "Rollback Prod",
            ["Voice:Lines:0:Contacts:0:AdoUser"] = "dana@contoso.com",
            ["Voice:Lines:0:Contacts:0:PhoneNumber"] = Author,
        }));
    }
}

public class OnCallRollbackIntegrationTests(OnCallRollbackApiFactory factory) : IClassFixture<OnCallRollbackApiFactory>
{
    private static string Sign(string url, Dictionary<string, string>? form = null) =>
        TwilioRequestValidator.ComputeSignature(VoiceApiFactory.AuthToken, url, form);

    private async Task<string> PostAsync(string path, Dictionary<string, string> form, bool signed = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", signed ? Sign(VoiceApiFactory.PublicBaseUrl + path, form) : "bad");
        var response = await factory.CreateClient().SendAsync(request);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    private static Dictionary<string, string> AuthorForm(string callSid = OnCallApiFactory.AuthorCallSid, string? digits = null)
    {
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = callSid,
            ["From"] = VoiceApiFactory.OurNumber,
            ["To"] = OnCallRollbackApiFactory.Author,
            ["Direction"] = "outbound-api",
        };
        if (digits is not null) form["Digits"] = digits;
        return form;
    }

    [Fact]
    public async Task SpokenYeses_StartTheRollback_AndCallInTheAuthor_WhoCanPress1ToConnect()
    {
        var failure = new FailedDeployment(
            "voice-org", "voice-proj", "Deploy to Prod", "20261207.4", DateTimeOffset.Parse("2026-12-07T09:12:00Z"), null,
            DateTimeOffset.Parse("2026-12-06T18:00:00Z"), [new IncidentPullRequest(112, "Move retries into the queue client")]);
        (await factory.Services.GetRequiredService<IFailedDeployCaller>().CallAsync(failure, CancellationToken.None))
            .Should().Be(OnCallOutcome.CallPlaced);

        var client = factory.Server.CreateWebSocketClient();
        var relaySignature = Sign("wss://voice.test.example" + VoiceEndpoints.RelayPath);
        client.ConfigureRequest = r => r.Headers["X-Twilio-Signature"] = relaySignature;
        using var socket = await client.ConnectAsync(new Uri("ws://localhost" + VoiceEndpoints.RelayPath), CancellationToken.None);
        await SendAsync(socket, $$"""{"type":"setup","callSid":"{{OnCallApiFactory.TwilioCallSid}}","from":"{{VoiceApiFactory.OurNumber}}","to":"{{VoiceApiFactory.OnCallEngineer}}","direction":"outbound-api"}""");
        foreach (var d in "2468#") await SendAsync(socket, $$"""{"type":"dtmf","digit":"{{d}}"}""");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("number 112, Move retries into the queue client, by Dana Lee")
            .And.Contain("Should I open an incident");

        await SendAsync(socket, """{"type":"prompt","voicePrompt":"No.","last":true}""");
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("Should I start the Rollback Prod pipeline");
        factory.Rollback.Started.Should().Be(0);

        await SendAsync(socket, """{"type":"prompt","voicePrompt":"Yes, roll back.","last":true}""");
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("One moment.");
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("run 20261208.4").And.Contain("Should I call Dana");
        factory.Rollback.Started.Should().Be(1);

        await SendAsync(socket, """{"type":"prompt","voicePrompt":"Yes.","last":true}""");
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("One moment.");
        (await ReceiveAsync(socket, timeout.Token)).Should().Contain("I'm calling Dana now");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

        factory.Placer.All.Should().Contain((VoiceApiFactory.OurNumber, OnCallRollbackApiFactory.Author,
            VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.AuthorTwimlPath));
        factory.WorkItems.Created.Should().BeEmpty();

        // Dana answers: a short brief and press 1, never the question-and-answer agent.
        var answer = await PostAsync(VoiceEndpoints.AuthorTwimlPath, AuthorForm());
        answer.Should().StartWith("200").And.Contain("Hi Dana Lee").And.Contain("pull request number 112").And.Contain("<Gather")
            .And.NotContain("ConversationRelay");

        var connect = await PostAsync(VoiceEndpoints.AuthorConnectPath, AuthorForm(digits: "1"));
        connect.Should().Contain("<Dial").And.Contain(VoiceApiFactory.OnCallEngineer).And.Contain(VoiceApiFactory.OurNumber);

        (await PostAsync(VoiceEndpoints.AuthorConnectPath, AuthorForm(digits: "2"))).Should().Contain("No problem. Goodbye.")
            .And.NotContain("<Dial");
    }

    [Fact]
    public async Task AuthorEndpoints_RefuseBadSignatures_AndUnknownCalls()
    {
        (await PostAsync(VoiceEndpoints.AuthorConnectPath, AuthorForm(digits: "1"), signed: false)).Should().StartWith("403");
        (await PostAsync(VoiceEndpoints.AuthorTwimlPath, AuthorForm(), signed: false)).Should().StartWith("403");

        var notAForm = await factory.CreateClient().PostAsync(VoiceEndpoints.AuthorConnectPath, new StringContent("{}", Encoding.UTF8, "application/json"));
        ((int)notAForm.StatusCode).Should().Be(400);

        var unknown = await PostAsync(VoiceEndpoints.AuthorConnectPath, AuthorForm("CA-not-ours", "1"));
        unknown.Should().Contain("this call has expired").And.NotContain("<Dial");
    }

    [Fact]
    public async Task AuthorConnect_FromAnotherNumber_DoesNotDial()
    {
        factory.Services.GetRequiredService<IOnCallIncidentStore>().AddContributorCall("CA950",
            new AuthorCall(VoiceApiFactory.OurNumber, OnCallRollbackApiFactory.Author, VoiceApiFactory.OnCallEngineer, "Hi"));
        var form = AuthorForm("CA950", "1");
        form["To"] = "+15551234567";

        (await PostAsync(VoiceEndpoints.AuthorConnectPath, form)).Should().Contain("this call has expired").And.NotContain("<Dial");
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
