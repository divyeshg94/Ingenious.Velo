using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Velo.Voice;
using Velo.Voice.OnCall;
using Xunit;

namespace Velo.Api.Tests.Voice;

public class ConversationRelaySessionTests
{
    private const string OurNumber = "+15550100001";
    private const string OnCallEngineer = "+15559990000";
    private const string PinNumber = "+15550100009";
    private const string PinSetup = $$"""{"type":"setup","callSid":"CA9","from":"{{OnCallEngineer}}","to":"{{PinNumber}}","direction":"inbound"}""";
    private const string Setup = $$"""{"type":"setup","callSid":"CA1","from":"+15559990000","to":"{{OurNumber}}","direction":"inbound"}""";

    private readonly FakeTransport _transport = new();
    private readonly Mock<IVoiceContextLoader> _loader = new();
    private readonly InMemoryOnCallIncidentStore _incidents = new();
    private readonly Mock<IIncidentWorkItemCreator> _workItems = new();
    private readonly Mock<IRollbackStarter> _rollback = new();
    private readonly Mock<IAuthorCaller> _authors = new();

    private readonly VoiceOptions _options = new()
    {
        Lines =
        [
            // Public demo line: anyone may call, no PIN.
            new VoiceLine { PhoneNumber = OurNumber, OrgId = "org-1", ProjectId = "proj-1", AllowAnyCaller = true },
            // Real-data line: listed callers only, PIN required.
            new VoiceLine
            {
                PhoneNumber = PinNumber, OrgId = "org-1", ProjectId = "proj-1", AllowedCallers = [OnCallEngineer], Pin = "2468",
                OnCallNumber = OnCallEngineer, AdoWorkItemToken = "fake-test-token",
            },
        ],
    };

    public ConversationRelaySessionTests()
    {
        _loader.Setup(l => l.LoadAsync(It.Is<VoiceLine>(v => v.OrgId == "org-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(IVoiceContextLoader.Format("CFR 4% [Elite]", "3 runs", "2 PRs"));
    }

    private ConversationRelaySession Session(IVoiceReplyGenerator generator) =>
        new(_transport, _options, generator, _loader.Object, _incidents, _workItems.Object, _rollback.Object, _authors.Object,
            NullLogger<ConversationRelaySession>.Instance);

    // ── Latency ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Setup_WarmsUpTheModelBeforeTheFirstQuestion()
    {
        var generator = new ScriptedGenerator("unused");
        var session = Session(generator);
        _transport.Push(Setup);
        _transport.Close();
        await session.RunAsync(CancellationToken.None);

        generator.WarmUps.Should().Be(1);
        generator.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Setup_OnAPinLine_WarmsUpButLoadsNoProjectData()
    {
        var generator = new ScriptedGenerator("unused");
        var session = Session(generator);
        _transport.Push(PinSetup);
        _transport.Close();
        await session.RunAsync(CancellationToken.None);

        generator.WarmUps.Should().Be(1);
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setup_RefusedCaller_DoesNotWarmUp()
    {
        var generator = new ScriptedGenerator("unused");
        var session = Session(generator);
        _transport.Push($$"""{"type":"setup","callSid":"CA2","from":"+15551112222","to":"{{PinNumber}}","direction":"inbound"}""");
        await session.RunAsync(CancellationToken.None);

        generator.WarmUps.Should().Be(0);
    }

    [Fact]
    public async Task EachAnswer_RecordsHowLongTheCallerWaitedForTheFirstWord()
    {
        var session = Session(new ScriptedGenerator("Two ", "deploys."));
        _transport.Push(Setup);
        _transport.Push(Prompt("How many deploys today?"));
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true") && !m.Contains("deploys."));
        _transport.Push(Prompt("And yesterday?"));
        await WaitForAsync(() => session.FirstWordLatenciesMs.Count == 2);
        _transport.Close();
        await run;

        session.FirstWordLatenciesMs.Should().HaveCount(2).And.OnlyContain(ms => ms >= 0 && ms < 5000);
    }

    [Fact]
    public async Task ACancelledReply_DoesNotCountTowardTheNextAnswersWait()
    {
        var generator = new ScriptedGenerator("First ", "answer.") { HoldAfterFirstToken = true };
        var session = Session(generator);
        _transport.Push(Setup);
        _transport.Push(Prompt("First question"));
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("First "));
        _transport.Push(Prompt("Second question"));
        await WaitForAsync(() => generator.Calls.Count == 2 && session.FirstWordLatenciesMs.Count == 2);
        _transport.Close();
        await run;

        generator.Calls[0].Cancelled.Should().BeTrue();
        session.FirstWordLatenciesMs.Should().HaveCount(2);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    // ── On-call calls about a failed deploy ─────────────────────────────────────

    private const string OnCallSetup = $$"""{"type":"setup","callSid":"CA50","from":"{{PinNumber}}","to":"{{OnCallEngineer}}","direction":"outbound-api"}""";

    private static readonly FailedDeployment Failure = new(
        "org-1", "proj-1", "Deploy to Prod", "20261207.3", DateTimeOffset.Parse("2026-12-07T09:00:00Z"), "Dana Lee",
        DateTimeOffset.Parse("2026-12-06T18:00:00Z"),
        [new IncidentPullRequest(112, "Move retries into the queue client"), new IncidentPullRequest(109, "Bump EF Core")]);

    private static string Prompt(string text) => $$"""{"type":"prompt","voicePrompt":"{{text}}","last":true}""";

    private async Task<(ConversationRelaySession Session, Task Run)> AnsweredOnCallAsync(ScriptedGenerator generator)
    {
        _incidents.Add("CA50", Failure);
        var session = Session(generator);
        _transport.Push(OnCallSetup);
        foreach (var d in "2468#") _transport.Push($$"""{"type":"dtmf","digit":"{{d}}"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("Should I open an incident"));
        return (session, run);
    }

    [Fact]
    public async Task OnCall_AfterPin_NamesTheFailureAndThePrsThenAsks()
    {
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));
        _transport.Close();
        await run;

        var brief = _transport.Sent.Single(m => m.Contains("Should I open an incident"));
        brief.Should().Contain("you're in").And.Contain("Deploy to Prod").And.Contain("20261207.3")
            .And.Contain("number 112, Move retries into the queue client").And.Contain("number 109, Bump EF Core");
        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_BeforePin_SaysNothingAboutTheFailure()
    {
        _incidents.Add("CA50", Failure);
        var session = Session(new ScriptedGenerator("unused"));
        _transport.Push(OnCallSetup);
        _transport.Push(Prompt("yes"));
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains(ConversationRelaySession.PinPromptMessage));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains("Deploy to Prod"));
        _workItems.VerifyNoOtherCalls();
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_SpokenYes_OpensTheWorkItemWithoutTheModel()
    {
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>())).ReturnsAsync(4242);
        var generator = new ScriptedGenerator("unused");
        var (session, run) = await AnsweredOnCallAsync(generator);

        _transport.Push(Prompt("Yes, please."));
        await _transport.WaitForSentAsync(m => m.Contains("work item 4242"));
        _transport.Close();
        await run;

        _workItems.Verify(w => w.CreateAsync(It.Is<VoiceLine>(l => l.PhoneNumber == PinNumber), Failure, It.IsAny<CancellationToken>()), Times.Once);
        generator.Calls.Should().BeEmpty();
        session.History.Should().Contain(new VoiceTurn(VoiceSpeaker.Caller, "Yes, please."));
    }

    [Fact]
    public async Task OnCall_SpokenYes_SaysOneMomentBeforeCallingAzureDevOps()
    {
        var sentBeforeCreate = new List<string>();
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>()))
            .Callback(() => sentBeforeCreate.AddRange(_transport.Sent))
            .ReturnsAsync(4242);
        var (session, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("Yes"));
        await _transport.WaitForSentAsync(m => m.Contains("work item 4242"));
        _transport.Close();
        await run;

        sentBeforeCreate.Last().Should().Contain(ConversationRelaySession.OneMoment);
        session.FirstWordLatenciesMs.Should().HaveCount(1);
    }

    [Fact]
    public async Task OnCall_SpokenNo_HasNoHoldOn()
    {
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("No"));
        await _transport.WaitForSentAsync(m => m.Contains(OnCallDialogue.IncidentDeclined));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains(ConversationRelaySession.OneMoment));
    }

    [Fact]
    public async Task OnCall_AfterOpening_TheModelSeesTheWorkItem()
    {
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>())).ReturnsAsync(4242);
        var generator = new ScriptedGenerator("It's open.");
        var (_, run) = await AnsweredOnCallAsync(generator);

        _transport.Push(Prompt("yes"));
        await _transport.WaitForSentAsync(m => m.Contains("work item 4242"));
        _transport.Push(Prompt("What failed?"));
        await _transport.WaitForSentAsync(m => m.Contains("It's open."));
        _transport.Close();
        await run;

        var context = generator.Calls.Single().Call.PreloadedContext;
        context.Should().Contain("CFR 4% [Elite]").And.Contain("Deploy to Prod").And.Contain("opened as work item 4242");
    }

    [Fact]
    public async Task OnCall_SpokenNo_OpensNothing()
    {
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("No, not yet."));
        await _transport.WaitForSentAsync(m => m.Contains(OnCallDialogue.IncidentDeclined));
        _transport.Close();
        await run;

        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_UnclearTwice_AsksOnceMoreThenAnswersAsAQuestionAndOpensNothing()
    {
        var generator = new ScriptedGenerator("The last good deploy was yesterday.");
        var (_, run) = await AnsweredOnCallAsync(generator);

        _transport.Push(Prompt("Hmm, when was the last good one?"));
        await _transport.WaitForSentAsync(m => m.Contains("didn't catch that"));
        _transport.Push(Prompt("When was the last good deploy?"));
        await _transport.WaitForSentAsync(m => m.Contains("yesterday"));
        _transport.Push(Prompt("ok"));
        await _transport.WaitForSentAsync(_ => _transport.Sent.Count(x => x.Contains("yesterday")) >= 2);
        _transport.Close();
        await run;

        // "ok" after the question was dropped is just a remark, not a yes.
        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_MixedAnswer_IsNotAYes()
    {
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("yes, I mean no"));
        await _transport.WaitForSentAsync(m => m.Contains("didn't catch that"));
        _transport.Close();
        await run;

        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_AskingLater_GetsTheQuestionAgainThenOpensOnYes()
    {
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>())).ReturnsAsync(77);
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("no"));
        await _transport.WaitForSentAsync(m => m.Contains(OnCallDialogue.IncidentDeclined));
        _transport.Push(Prompt("Actually, open an incident."));
        await _transport.WaitForSentAsync(m => _transport.Sent.Count(x => x.Contains("Should I open an incident")) >= 2);
        _workItems.VerifyNoOtherCalls();

        _transport.Push(Prompt("yes"));
        await _transport.WaitForSentAsync(m => m.Contains("work item 77"));
        _transport.Close();
        await run;

        _workItems.Verify(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCall_CreatorFails_SaysNothingWasOpened()
    {
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("401", null, System.Net.HttpStatusCode.Unauthorized));
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("yes"));
        await _transport.WaitForSentAsync(m => m.Contains("nothing was opened"));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains("Done. I opened"));
    }

    [Fact]
    public async Task OnCall_CreatorTimesOut_SaysTheResultIsUnknown_AndNeverRetries()
    {
        _workItems.Setup(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timed out"));
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("yes"));
        await _transport.WaitForSentAsync(m => m.Contains("couldn't confirm whether Azure DevOps opened"));
        _transport.Push(Prompt("Can you open an incident?"));
        await _transport.WaitForSentAsync(m => m.Contains("won't try it again on this call"));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains("nothing was opened"));
        _workItems.Verify(w => w.CreateAsync(It.IsAny<VoiceLine>(), Failure, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCall_LineWithoutAdoToken_SaysItCannotOpenOne()
    {
        _options.Lines[1].AdoWorkItemToken = null;
        var (_, run) = await AnsweredOnCallAsync(new ScriptedGenerator("unused"));

        _transport.Push(Prompt("yes"));
        await _transport.WaitForSentAsync(m => m.Contains("can't open work items from this line"));
        _transport.Close();
        await run;

        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnCall_IncidentForAnotherProject_IsIgnored()
    {
        _incidents.Add("CA50", Failure with { OrgId = "org-2" });
        var session = Session(new ScriptedGenerator("unused"));
        _transport.Push(OnCallSetup);
        foreach (var d in "2468#") _transport.Push($$"""{"type":"dtmf","digit":"{{d}}"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains(ConversationRelaySession.PinAcceptedMessage));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains("Deploy to Prod"));
    }

    [Fact]
    public async Task OnCall_InboundCallWithAKnownCallSid_GetsNoIncident()
    {
        _incidents.Add("CA9", Failure);
        var session = Session(new ScriptedGenerator("unused"));
        _transport.Push(PinSetup);
        foreach (var d in "2468#") _transport.Push($$"""{"type":"dtmf","digit":"{{d}}"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains(ConversationRelaySession.PinAcceptedMessage));
        _transport.Close();
        await run;

        _transport.Sent.Should().NotContain(m => m.Contains("Deploy to Prod"));
    }

    [Fact]
    public async Task Prompt_StreamsReplyTokensThenLastMarker()
    {
        var generator = new ScriptedGenerator("Change failure ", "rate is four percent.");
        var session = Session(generator);

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"What's our change failure rate?","last":true}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Close();
        await run;

        _transport.Sent.Should().Equal(
            """{"type":"text","token":"Change failure ","last":false}""",
            """{"type":"text","token":"rate is four percent.","last":false}""",
            """{"type":"text","token":"","last":true}""");

        session.History.Should().Equal(
            new VoiceTurn(VoiceSpeaker.Caller, "What's our change failure rate?"),
            new VoiceTurn(VoiceSpeaker.Velo, "Change failure rate is four percent."));
    }

    [Fact]
    public async Task Setup_PreloadsTheLinesProjectData()
    {
        var generator = new ScriptedGenerator("ok");
        var session = Session(generator);

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"Hi"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Close();
        await run;

        _loader.Verify(l => l.LoadAsync(It.Is<VoiceLine>(v => v.ProjectId == "proj-1"), It.IsAny<CancellationToken>()), Times.Once);
        generator.Calls.Single().Call.PreloadedContext.Should().Contain("CFR 4% [Elite]").And.Contain("3 runs").And.Contain("2 PRs");
        generator.Calls.Single().Call.OrgId.Should().Be("org-1");
    }

    [Fact]
    public async Task Setup_UnknownNumber_SaysSoAndEndsWithoutTouchingData()
    {
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push("""{"type":"setup","callSid":"CA2","from":"+15559990000","to":"+15550000000"}""");
        await session.RunAsync(CancellationToken.None);

        _transport.Sent.Should().HaveCount(2);
        _transport.Sent[0].Should().Contain(ConversationRelaySession.NotConfiguredMessage);
        _transport.Sent[1].Should().Contain("\"type\":\"end\"");
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setup_CallerNotOnTheLinesList_IsTurnedAwayBeforeAnyDataLoads()
    {
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push($$"""{"type":"setup","callSid":"CA3","from":"+15551234567","to":"{{PinNumber}}","direction":"inbound"}""");
        await session.RunAsync(CancellationToken.None);

        _transport.Sent[0].Should().Contain(ConversationRelaySession.NotAuthorizedMessage);
        _transport.Sent[1].Should().Contain("\"type\":\"end\"");
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setup_InboundFromAConfiguredNumberToAnUnknownOne_DoesNotUseTheCallersLine()
    {
        var session = Session(new ScriptedGenerator("unused"));

        // The caller's own number is a configured line, but inbound calls are matched on To only.
        _transport.Push($$"""{"type":"setup","callSid":"CA4","from":"{{OurNumber}}","to":"+15550000000","direction":"inbound"}""");
        await session.RunAsync(CancellationToken.None);

        _transport.Sent[0].Should().Contain(ConversationRelaySession.NotConfiguredMessage);
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setup_RealDataLineWithoutPin_IsRefused()
    {
        _options.Lines.Add(new VoiceLine { PhoneNumber = "+15550100007", OrgId = "org-1", ProjectId = "proj-1", AllowedCallers = [OnCallEngineer] });
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push($$"""{"type":"setup","callSid":"CA7","from":"{{OnCallEngineer}}","to":"+15550100007","direction":"inbound"}""");
        await session.RunAsync(CancellationToken.None);

        _transport.Sent[0].Should().Contain(ConversationRelaySession.NotConfiguredMessage);
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Pin_TypedCorrectly_UnlocksTheProject()
    {
        var generator = new ScriptedGenerator("CFR is four percent.");
        var session = Session(generator);

        _transport.Push(PinSetup);
        foreach (var d in new[] { "2", "4", "6", "8", "#" })
            _transport.Push($$"""{"type":"dtmf","digit":"{{d}}"}""");
        _transport.Push("""{"type":"prompt","voicePrompt":"What's our failure rate?"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"token\":\"\",\"last\":true"));
        _transport.Close();
        await run;

        _transport.Sent[0].Should().Contain(ConversationRelaySession.PinAcceptedMessage);
        _transport.Sent.Should().Contain(m => m.Contains("CFR is four percent."));
        _loader.Verify(l => l.LoadAsync(It.IsAny<VoiceLine>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Pin_Spoken_UnlocksTheProject()
    {
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push(PinSetup);
        _transport.Push("""{"type":"prompt","voicePrompt":"Two four six eight."}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains(ConversationRelaySession.PinAcceptedMessage));
        _transport.Close();
        await run;

        _loader.Verify(l => l.LoadAsync(It.IsAny<VoiceLine>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Pin_QuestionBeforePin_GetsNoDataAndNoModelCall()
    {
        var generator = new ScriptedGenerator("leak");
        var session = Session(generator);

        _transport.Push(PinSetup);
        _transport.Push("""{"type":"prompt","voicePrompt":"What's our change failure rate?"}""");
        _transport.Close();
        await session.RunAsync(CancellationToken.None);

        _transport.Sent.Should().ContainSingle().Which.Should().Contain(ConversationRelaySession.PinPromptMessage);
        generator.Calls.Should().BeEmpty();
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Pin_WrongThreeTimes_HangsUpWithoutLoadingData()
    {
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push(PinSetup);
        for (var i = 0; i < 3; i++)
        {
            _transport.Push("""{"type":"dtmf","digit":"1"}""");
            _transport.Push("""{"type":"dtmf","digit":"#"}""");
        }
        await session.RunAsync(CancellationToken.None);

        _transport.Sent.Count(m => m.Contains(ConversationRelaySession.PinRetryMessage)).Should().Be(2);
        _transport.Sent[^2].Should().Contain(ConversationRelaySession.PinFailedMessage);
        _transport.Sent[^1].Should().Contain("\"type\":\"end\"");
        _loader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Pin_StarClearsWhatWasTyped()
    {
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push(PinSetup);
        foreach (var d in new[] { "9", "9", "*", "2", "4", "6", "8", "#" })
            _transport.Push($$"""{"type":"dtmf","digit":"{{d}}"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains(ConversationRelaySession.PinAcceptedMessage));
        _transport.Close();
        await run;
    }

    [Fact]
    public async Task LateInterrupt_AfterReplyFinished_TrimsStoredAnswerToWhatWasHeard()
    {
        var session = Session(new ScriptedGenerator("Deploys are fine ", "and lead time is forty minutes."));

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"Status?"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));

        // Generation is done but Twilio is still speaking when the caller cuts in.
        _transport.Push("""{"type":"interrupt","utteranceUntilInterrupt":"Deploys are fine"}""");
        _transport.Close();
        await run;

        session.History.Select(t => t.Text).Should().Equal("Status?", "Deploys are fine");
    }

    [Fact]
    public async Task PromptLimit_EndsTheCallPolitely()
    {
        _options.MaxPromptsPerCall = 1;
        var generator = new ScriptedGenerator("ok");
        var session = Session(generator);

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"One"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Push("""{"type":"prompt","voicePrompt":"Two"}""");
        await run;

        generator.Calls.Should().ContainSingle();
        _transport.Sent.Should().Contain(m => m.Contains(ConversationRelaySession.PromptLimitMessage));
        _transport.Sent[^1].Should().Contain("\"type\":\"end\"");
    }

    [Fact]
    public async Task Setup_DataFailure_ApologisesAndEnds()
    {
        _loader.Setup(l => l.LoadAsync(It.IsAny<VoiceLine>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var session = Session(new ScriptedGenerator("unused"));

        _transport.Push(Setup);
        await session.RunAsync(CancellationToken.None);

        _transport.Sent.Should().HaveCount(2);
        _transport.Sent[0].Should().Contain(ConversationRelaySession.DataUnavailableMessage);
        _transport.Sent[1].Should().Contain("\"type\":\"end\"");
    }

    [Fact]
    public async Task PartialPrompts_AreJoinedBeforeReplying()
    {
        var generator = new ScriptedGenerator("ok");
        var session = Session(generator);

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"How did ","last":false}""");
        _transport.Push("""{"type":"prompt","voicePrompt":"the last deploy go?","last":true}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Close();
        await run;

        generator.Calls.Should().ContainSingle();
        session.History[0].Text.Should().Be("How did the last deploy go?");
    }

    [Fact]
    public async Task Interrupt_CancelsReplyAndKeepsOnlyWhatWasHeard()
    {
        var generator = new ScriptedGenerator("Your deploys ", "are fine, ", "and lead time is...") { HoldAfterFirstToken = true };
        var session = Session(generator);

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"Status?"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("Your deploys"));

        _transport.Push("""{"type":"interrupt","utteranceUntilInterrupt":"Your deploys","durationUntilInterruptMs":800}""");
        _transport.Push("""{"type":"prompt","voicePrompt":"Just the failure rate."}""");
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Close();
        await run;

        session.History.Select(t => t.Text).Should().Equal(
            "Status?", "Your deploys", "Just the failure rate.", "Your deploys are fine, and lead time is...");
        generator.Calls[0].Cancelled.Should().BeTrue();
        generator.Calls[1].History.Select(t => t.Text).Should().Equal("Status?", "Your deploys", "Just the failure rate.");
    }

    [Fact]
    public async Task ReplyFailure_SpeaksFallbackInsteadOfGoingSilent()
    {
        var session = Session(new ScriptedGenerator { Throw = new InvalidOperationException("model down") });

        _transport.Push(Setup);
        _transport.Push("""{"type":"prompt","voicePrompt":"Status?"}""");
        var run = session.RunAsync(CancellationToken.None);
        await _transport.WaitForSentAsync(m => m.Contains("\"last\":true"));
        _transport.Close();
        await run;

        _transport.Sent.Single().Should().Contain(ConversationRelaySession.ErrorFallback);
        session.FirstWordLatenciesMs.Should().HaveCount(1, "the fallback is what the caller heard first");
    }

    [Theory]
    [InlineData(new[] { 400.0 }, 400.0)]
    [InlineData(new[] { 100.0, 900.0 }, 500.0)]
    [InlineData(new[] { 100.0, 300.0, 900.0 }, 300.0)]
    public void Median_AveragesTheTwoMiddleValuesForAnEvenCount(double[] sorted, double expected) =>
        ConversationRelaySession.Median(sorted).Should().Be(expected);

    [Fact]
    public async Task PromptBeforeSetup_IsIgnored()
    {
        var generator = new ScriptedGenerator("ok");
        var session = Session(generator);

        _transport.Push("""{"type":"prompt","voicePrompt":"Hello?"}""");
        _transport.Push("not json");
        _transport.Push("[]");
        _transport.Push("null");
        _transport.Close();
        await session.RunAsync(CancellationToken.None);

        generator.Calls.Should().BeEmpty();
        _transport.Sent.Should().BeEmpty();
    }

    // ── Fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeTransport : IRelayTransport
    {
        private readonly Channel<string> _inbound = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _sent = new();
        private readonly SemaphoreSlim _sentSignal = new(0);

        public List<string> Sent => _sent.ToList();

        public void Push(string message) => _inbound.Writer.TryWrite(message);
        public void Close() => _inbound.Writer.TryComplete();

        public async Task<string?> ReceiveAsync(CancellationToken ct) =>
            await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var m) ? m : null;

        public Task SendAsync(string message, CancellationToken ct)
        {
            _sent.Enqueue(message);
            _sentSignal.Release();
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task WaitForSentAsync(Func<string, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!_sent.Any(predicate))
                await _sentSignal.WaitAsync(timeout.Token);
        }
    }

    private sealed class ScriptedGenerator(params string[] tokens) : IVoiceReplyGenerator
    {
        public sealed record Invocation(VoiceCallContext Call, List<VoiceTurn> History)
        {
            public bool Cancelled { get; set; }
        }

        public List<Invocation> Calls { get; } = [];
        public int WarmUps;
        public bool HoldAfterFirstToken { get; init; }

        public Task WarmUpAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref WarmUps);
            return Task.CompletedTask;
        }
        public Exception? Throw { get; init; }

        public async IAsyncEnumerable<string> StreamReplyAsync(
            VoiceCallContext call, IReadOnlyList<VoiceTurn> history, [EnumeratorCancellation] CancellationToken ct)
        {
            var invocation = new Invocation(call, history.ToList());
            Calls.Add(invocation);
            if (Throw is not null) throw Throw;

            for (var i = 0; i < tokens.Length; i++)
            {
                yield return tokens[i];

                // First call only: stall after the first token until cancelled, like a slow model mid-sentence.
                if (HoldAfterFirstToken && Calls.Count == 1 && i == 0)
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    finally { invocation.Cancelled = ct.IsCancellationRequested; }
                }
            }
        }
    }
}
