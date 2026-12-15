using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Velo.Voice;
using Velo.Voice.OnCall;

namespace Velo.Api.IntegrationTests;

// Whole calls, end to end, through the real API host: Twilio's webhook, the TwiML Velo returns, and the
// ConversationRelay WebSocket. Twilio, the model and Azure DevOps are replaced by stand-ins; everything
// between them is the code that runs in production.

/// <summary>Talks to the API the way Twilio does: signed webhooks and a signed ConversationRelay socket.</summary>
internal sealed class TwilioStandIn(ApiFactory factory)
{
    private static string Sign(string url, Dictionary<string, string>? form = null) =>
        TwilioRequestValidator.ComputeSignature(VoiceApiFactory.AuthToken, url, form);

    public async Task<string> RingAsync(string callSid, string from, string to, string direction = "inbound")
    {
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = callSid, ["From"] = from, ["To"] = to, ["Direction"] = direction,
        };
        var request = new HttpRequestMessage(HttpMethod.Post, VoiceEndpoints.TwimlPath) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", Sign(VoiceApiFactory.PublicBaseUrl + VoiceEndpoints.TwimlPath, form));
        var response = await factory.CreateClient().SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    public async Task<RelayCall> ConnectAsync(string callSid, string from, string to, string direction = "inbound")
    {
        var client = factory.Server.CreateWebSocketClient();
        var signature = Sign("wss://voice.test.example" + VoiceEndpoints.RelayPath);
        client.ConfigureRequest = r => r.Headers["X-Twilio-Signature"] = signature;
        var socket = await client.ConnectAsync(new Uri("ws://localhost" + VoiceEndpoints.RelayPath), CancellationToken.None);
        var call = new RelayCall(socket);
        await call.SendAsync($$"""{"type":"setup","callSid":"{{callSid}}","from":"{{from}}","to":"{{to}}","direction":"{{direction}}"}""");
        return call;
    }
}

/// <summary>One ConversationRelay socket, from Twilio's side.</summary>
internal sealed class RelayCall(WebSocket socket) : IAsyncDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

    public List<string> Heard { get; } = [];

    public Task SendAsync(string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public Task SayAsync(string words) =>
        SendAsync($$"""{"type":"prompt","voicePrompt":"{{words}}","last":true}""");

    public async Task PressAsync(string keys)
    {
        foreach (var key in keys) await SendAsync($$"""{"type":"dtmf","digit":"{{key}}"}""");
    }

    /// <summary>Reads what Velo sends until a message matches, and returns that message.</summary>
    public async Task<string> WaitForAsync(Func<string, bool> match)
    {
        while (true)
        {
            var buffer = new byte[8192];
            var result = await socket.ReceiveAsync(buffer, _timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("Velo closed the call before the expected message. Heard: " + string.Join(" | ", Heard));
            var message = Encoding.UTF8.GetString(buffer, 0, result.Count);
            Heard.Add(message);
            if (match(message)) return message;
        }
    }

    public Task<string> WaitForAsync(string text) => WaitForAsync(m => m.Contains(text));

    public async ValueTask DisposeAsync()
    {
        if (socket.State == WebSocketState.Open)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        socket.Dispose();
        _timeout.Dispose();
    }
}

/// <summary>A judge dials the number on the judge page.</summary>
public class JudgeCallJourneyTests(PublicLineApiFactory factory) : IClassFixture<PublicLineApiFactory>
{
    [Fact]
    public async Task Judge_DialsTheNumberOnThePage_AndGetsAnAnswerWithNoPin()
    {
        var twilio = new TwilioStandIn(factory);
        const string judge = "+15553330001";

        // 1. The judge page publishes the demo line's number.
        var page = await factory.CreateClient().GetStringAsync(VoiceEndpoints.JudgePagePath);
        var dialled = Regex.Match(page, "href=\"tel:(\\+\\d+)\"").Groups[1].Value;
        dialled.Should().Be(PublicLineApiFactory.DemoNumber);

        // 2. Twilio asks what to do with the call: hand it to ConversationRelay, with no keypad PIN.
        var twiml = await twilio.RingAsync("CA-judge", judge, dialled);
        twiml.Should().Contain("<ConversationRelay").And.Contain("speechModel=\"flux\"").And.NotContain("dtmfDetection");

        // 3. The judge asks a question and hears an answer straight away.
        await using var call = await twilio.ConnectAsync("CA-judge", judge, dialled);
        await call.SayAsync("How are deploys going?");
        await call.WaitForAsync("\"token\":\"\",\"last\":true");

        string.Concat(call.Heard.Select(Token)).Should().Be("You asked: How are deploys going?");
        call.Heard.Should().NotContain(m => m.Contains("PIN"));
    }

    private static string Token(string message) => Regex.Match(message, "\"token\":\"([^\"]*)\"").Groups[1].Value;
}

/// <summary>VoiceApiFactory that counts every project-data load and every model reply.</summary>
public class CountingVoiceApiFactory : VoiceApiFactory
{
    public CountingLoader Loader { get; } = new();
    public CountingGenerator Generator { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IVoiceContextLoader>();
            services.AddSingleton<IVoiceContextLoader>(Loader);
            services.RemoveAll<IVoiceReplyGenerator>();
            services.AddSingleton<IVoiceReplyGenerator>(Generator);
        });
    }

    public sealed class CountingLoader : IVoiceContextLoader
    {
        public int Loads;
        public Task<string> LoadAsync(VoiceLine line, CancellationToken ct)
        {
            Interlocked.Increment(ref Loads);
            return Task.FromResult(IVoiceContextLoader.Format("CFR 4% [Elite]", "3 runs", "2 PRs"));
        }
    }

    public sealed class CountingGenerator : IVoiceReplyGenerator
    {
        public int Replies;
        public int WarmUps;

        public Task WarmUpAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref WarmUps);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> StreamReplyAsync(
            VoiceCallContext call, IReadOnlyList<VoiceTurn> history, [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Replies);
            await Task.Yield();
            yield return "You asked: " + history[^1].Text;
        }
    }
}

/// <summary>Someone who isn't on the team rings a line that needs a PIN.</summary>
public class WrongPinCallJourneyTests(CountingVoiceApiFactory factory) : IClassFixture<CountingVoiceApiFactory>
{
    [Fact]
    public async Task WrongPinThreeTimes_HangsUpBeforeAnyProjectData()
    {
        var twilio = new TwilioStandIn(factory);

        var twiml = await twilio.RingAsync("CA-guess", VoiceApiFactory.OnCallEngineer, VoiceApiFactory.OurNumber);
        twiml.Should().Contain("dtmfDetection=\"true\"");

        await using var call = await twilio.ConnectAsync("CA-guess", VoiceApiFactory.OnCallEngineer, VoiceApiFactory.OurNumber);
        await call.PressAsync("1111#");
        await call.WaitForAsync("didn't match. Please try again");
        await call.SayAsync("How are deploys going?");
        await call.PressAsync("2222#");
        await call.WaitForAsync("didn't match. Please try again");
        await call.PressAsync("3333#");
        await call.WaitForAsync("\"type\":\"end\"");

        call.Heard.Should().Contain(m => m.Contains("That PIN didn't match. Goodbye."));
        call.Heard.Should().NotContain(m => m.Contains("You asked"));

        // Signing in to the model early is allowed; reading the project or asking the model anything is not.
        factory.Loader.Loads.Should().Be(0, "no project data is loaded before the PIN matches");
        factory.Generator.Replies.Should().Be(0, "a question before the PIN never reaches the model");
    }
}

/// <summary>VoiceApiFactory whose first answer stalls mid-sentence, so the caller can cut in.</summary>
public class BargeInApiFactory : PublicLineApiFactory
{
    public StallingGenerator Generator { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IVoiceReplyGenerator>();
            services.AddSingleton<IVoiceReplyGenerator>(Generator);
        });
    }

    public sealed class StallingGenerator : IVoiceReplyGenerator
    {
        private int _calls;

        public ConcurrentQueue<IReadOnlyList<string>> Histories { get; } = new();
        public int Cancelled;

        public async IAsyncEnumerable<string> StreamReplyAsync(
            VoiceCallContext call, IReadOnlyList<VoiceTurn> history, [EnumeratorCancellation] CancellationToken ct)
        {
            Histories.Enqueue(history.Select(t => t.Text).ToList());
            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return "Your deploys are ";
                yield return "fine, and lead time is ";
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { if (ct.IsCancellationRequested) Interlocked.Increment(ref Cancelled); }
                yield return "never heard.";
            }
            else
            {
                await Task.Yield();
                yield return "Change failure rate is 4 percent.";
            }
        }
    }
}

/// <summary>The caller talks over Velo, and Velo stops and answers the new question.</summary>
public class BargeInCallJourneyTests(BargeInApiFactory factory) : IClassFixture<BargeInApiFactory>
{
    [Fact]
    public async Task CallerCutsIn_VeloStops_AndAnswersTheNewQuestion()
    {
        var twilio = new TwilioStandIn(factory);
        const string caller = "+15553330002";
        (await twilio.RingAsync("CA-barge", caller, PublicLineApiFactory.DemoNumber)).Should().Contain("<ConversationRelay");

        await using var call = await twilio.ConnectAsync("CA-barge", caller, PublicLineApiFactory.DemoNumber);
        await call.SayAsync("Give me the full status.");
        await call.WaitForAsync("fine, and lead time is ");

        // Velo had sent more than the caller heard. Twilio stops the audio and reports how far they got,
        // and only that part is kept in what the model sees next.
        await call.SendAsync("""{"type":"interrupt","utteranceUntilInterrupt":"Your deploys are","durationUntilInterruptMs":700}""");
        await call.SayAsync("Just the failure rate.");
        await call.WaitForAsync("Change failure rate is 4 percent.");

        call.Heard.Should().NotContain(m => m.Contains("never heard"));
        factory.Generator.Cancelled.Should().Be(1);
        factory.Generator.Histories.Last().Should().Equal(
            "Give me the full status.", "Your deploys are", "Just the failure rate.");
    }
}

/// <summary>The engineer is called about a failed deploy and says no to every step.</summary>
public class SaysNoCallJourneyTests(OnCallRollbackApiFactory factory) : IClassFixture<OnCallRollbackApiFactory>
{
    [Fact]
    public async Task EngineerSaysNoToEveryStep_NothingIsWrittenAndNobodyElseIsCalled()
    {
        var twilio = new TwilioStandIn(factory);
        var failure = new FailedDeployment(
            "voice-org", "voice-proj", "Deploy to Prod", "20261213.2", DateTimeOffset.Parse("2026-12-13T03:10:00Z"), null,
            DateTimeOffset.Parse("2026-12-12T18:00:00Z"), [new IncidentPullRequest(112, "Move retries into the queue client")]);

        (await factory.Services.GetRequiredService<IFailedDeployCaller>().CallAsync(failure, CancellationToken.None))
            .Should().Be(OnCallOutcome.CallPlaced);
        (await factory.Placer.Placed.WaitAsync(TimeSpan.FromSeconds(10))).To.Should().Be(VoiceApiFactory.OnCallEngineer);

        var twiml = await twilio.RingAsync(OnCallApiFactory.TwilioCallSid, VoiceApiFactory.OurNumber,
            VoiceApiFactory.OnCallEngineer, "outbound-api");
        twiml.Should().Contain("A deployment just failed").And.NotContain("Deploy to Prod");

        await using var call = await twilio.ConnectAsync(OnCallApiFactory.TwilioCallSid, VoiceApiFactory.OurNumber,
            VoiceApiFactory.OnCallEngineer, "outbound-api");
        await call.PressAsync("2468#");
        await call.WaitForAsync("Should I open an incident");

        await call.SayAsync("No.");
        (await call.WaitForAsync("Should I start the Rollback Prod pipeline")).Should().Contain("Okay, I won't open one.");

        await call.SayAsync("No, leave it.");
        (await call.WaitForAsync("Should I call Dana")).Should().Contain("Okay, I won't start a rollback.");

        await call.SayAsync("No.");
        await call.WaitForAsync("Okay, I won't call Dana.");

        call.Heard.Should().NotContain(m => m.Contains("One moment."), "nothing ran, so there was nothing to wait for");
        factory.WorkItems.Created.Should().BeEmpty();
        factory.Rollback.Started.Should().Be(0);
        factory.Placer.All.Should().ContainSingle().Which.To.Should().Be(VoiceApiFactory.OnCallEngineer);
    }
}
