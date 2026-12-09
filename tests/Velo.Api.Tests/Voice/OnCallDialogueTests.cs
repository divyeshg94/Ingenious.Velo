using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Velo.Voice;
using Velo.Voice.OnCall;
using Xunit;

namespace Velo.Api.Tests.Voice;

public class OnCallDialogueTests
{
    private const string Engineer = "+15559990000";
    private const string DanaPhone = "+15557770000";

    private readonly Mock<IIncidentWorkItemCreator> _workItems = new();
    private readonly Mock<IRollbackStarter> _rollback = new();
    private readonly Mock<IAuthorCaller> _authors = new();

    private readonly VoiceLine _line = new()
    {
        PhoneNumber = "+15550100009", OrgId = "org-1", ProjectId = "proj-1", OnCallNumber = Engineer,
        AdoWorkItemToken = "wi-token", AdoPipelineToken = "pipe-token", RollbackPipelineId = 17, RollbackPipelineName = "Rollback Prod",
        Contacts = [new VoiceContact { AdoUser = "dana@contoso.com", PhoneNumber = DanaPhone }],
    };

    private static readonly IncidentPullRequest DanaPr = new(112, "Move retries into the queue client", "Dana Lee", "Dana@Contoso.com");

    private static readonly FailedDeployment Failure = new(
        "org-1", "proj-1", "Deploy to Prod", "20261207.3", DateTimeOffset.Parse("2026-12-07T09:00:00Z"), null,
        DateTimeOffset.Parse("2026-12-06T18:00:00Z"),
        [DanaPr, new IncidentPullRequest(109, "Bump EF Core", "Sam Roe", "sam@contoso.com")]);

    private OnCallDialogue Dialogue(FailedDeployment? incident = null) =>
        new(incident ?? Failure, _line, _workItems.Object, _rollback.Object, _authors.Object, NullLogger.Instance, "CA50");

    private void AllSucceed()
    {
        _workItems.Setup(w => w.CreateAsync(_line, It.IsAny<FailedDeployment>(), It.IsAny<CancellationToken>())).ReturnsAsync(4242);
        _rollback.Setup(r => r.StartAsync(_line, It.IsAny<FailedDeployment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StartedRun(321, "20261208.4"));
        _authors.Setup(a => a.CallAsync(_line, It.IsAny<FailedDeployment>(), DanaPr, It.IsAny<CancellationToken>())).ReturnsAsync("CA60");
    }

    [Fact]
    public async Task AsksIncidentThenRollbackThenAuthor_AndRunsEachOnItsYes()
    {
        AllSucceed();
        var d = Dialogue();

        d.Opening().Should().Contain("Deploy to Prod").And.EndWith(FailedDeployment.IncidentQuestion);
        d.Awaiting.Should().Be(OnCallStep.OpenIncident);

        (await d.HandleTurnAsync("yes", default)).Should()
            .Contain("work item 4242").And.Contain("Should I start the Rollback Prod pipeline");
        d.Awaiting.Should().Be(OnCallStep.Rollback);

        (await d.HandleTurnAsync("yes, roll back", default)).Should()
            .Contain("run 20261208.4").And.Contain("approvals on it still apply")
            .And.Contain("Pull request 112 was written by Dana Lee. Should I call Dana");
        d.Awaiting.Should().Be(OnCallStep.CallAuthor);

        (await d.HandleTurnAsync("Yes, call Dana.", default)).Should()
            .Contain("I'm calling Dana now").And.EndWith(OnCallDialogue.WhatElse);
        d.Awaiting.Should().BeNull();

        _rollback.Verify(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()), Times.Once);
        _authors.Verify(a => a.CallAsync(_line, Failure, DanaPr, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task No_RunsNothing_AndMovesOn()
    {
        var d = Dialogue();
        d.Opening();

        (await d.HandleTurnAsync("no", default)).Should().StartWith(OnCallDialogue.IncidentDeclined).And.Contain("roll back?");
        (await d.HandleTurnAsync("no thanks", default)).Should().StartWith(OnCallDialogue.RollbackDeclined).And.Contain("Should I call Dana");
        (await d.HandleTurnAsync("nope", default)).Should().StartWith("Okay, I won't call Dana.");

        _workItems.VerifyNoOtherCalls();
        _rollback.VerifyNoOtherCalls();
        _authors.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("roll back")]
    [InlineData("yes roll back now please maybe not")]
    [InlineData("should I roll back?")]
    public async Task RollbackWithoutAClearYes_NeverStartsIt(string said)
    {
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);

        await d.HandleTurnAsync(said, default);

        _rollback.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Unclear_ReasksOnce_ThenHandsTheTurnToTheModel()
    {
        var d = Dialogue();
        d.Opening();

        (await d.HandleTurnAsync("hmm, what broke?", default)).Should().Be(OnCallDialogue.NotCaught + FailedDeployment.IncidentQuestion);
        (await d.HandleTurnAsync("what broke?", default)).Should().BeNull();
        d.Awaiting.Should().BeNull();

        // A later explicit ask still gets its question, never a direct run.
        (await d.HandleTurnAsync("Can you roll back?", default)).Should().Contain("Should I start the Rollback Prod pipeline");
        (await d.HandleTurnAsync("yes", default)).Should().EndWith(OnCallDialogue.WhatElse);
        _rollback.Verify(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()), Times.Once);
        _workItems.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AskingForAnotherStep_AsksThatFirst_ThenComesBack()
    {
        AllSucceed();
        var d = Dialogue();
        d.Opening();

        (await d.HandleTurnAsync("Roll back first.", default)).Should().Contain("Should I start the Rollback Prod pipeline");
        d.Awaiting.Should().Be(OnCallStep.Rollback);
        (await d.HandleTurnAsync("yes", default)).Should().Contain("run 20261208.4").And.EndWith(FailedDeployment.IncidentQuestion);
        d.Awaiting.Should().Be(OnCallStep.OpenIncident);
    }

    [Fact]
    public async Task YesNamingAnotherStep_IsNotAYesToTheQuestionWaiting()
    {
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);
        d.Awaiting.Should().Be(OnCallStep.Rollback);

        (await d.HandleTurnAsync("yes, open an incident", default)).Should().Be(FailedDeployment.IncidentQuestion);
        d.Awaiting.Should().Be(OnCallStep.OpenIncident);
        _rollback.VerifyNoOtherCalls();

        _workItems.Setup(w => w.CreateAsync(_line, Failure, It.IsAny<CancellationToken>())).ReturnsAsync(7);
        (await d.HandleTurnAsync("yes", default)).Should().Contain("work item 7").And.Contain("Should I start the Rollback Prod pipeline");
        _rollback.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AskingForAStepThatOnlyGetsAStatus_ComesBackToTheQuestionWaiting()
    {
        _line.Contacts = [];
        _workItems.Setup(w => w.CreateAsync(_line, Failure, It.IsAny<CancellationToken>())).ReturnsAsync(7);
        var d = Dialogue();
        d.Opening();

        (await d.HandleTurnAsync("call the author", default)).Should()
            .Be(OnCallDialogue.AuthorNotAvailable + " " + FailedDeployment.IncidentQuestion);
        d.Awaiting.Should().Be(OnCallStep.OpenIncident);
        (await d.HandleTurnAsync("yes", default)).Should().Contain("work item 7");
    }

    [Fact]
    public async Task AskingToCallTheAuthor_ByNameOrRole_AsksTheAuthorQuestion()
    {
        var d = Dialogue();
        d.Opening();
        (await d.HandleTurnAsync("Can you call whoever wrote it?", default)).Should().Contain("Should I call Dana");

        var d2 = Dialogue();
        d2.Opening();
        (await d2.HandleTurnAsync("get dana on the phone", default)).Should().Contain("Should I call Dana");
        _authors.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LineWithoutRollbackOrContacts_SkipsThoseQuestions_AndSaysSoWhenAsked()
    {
        _line.RollbackPipelineId = null;
        _line.Contacts = [];
        var d = Dialogue();
        d.Opening();

        (await d.HandleTurnAsync("no", default)).Should().Be(OnCallDialogue.IncidentDeclined + " " + OnCallDialogue.WhatElse);
        (await d.HandleTurnAsync("please roll back", default)).Should().Be(OnCallDialogue.RollbackNotSetUp);
        (await d.HandleTurnAsync("call the author", default)).Should().Be(OnCallDialogue.AuthorNotAvailable);
        d.ContextBlock().Should().Contain("Rollback: not set up").And.Contain("can't call anyone in");
    }

    [Fact]
    public void AuthorWhoIsTheOnCallEngineer_IsNotOffered()
    {
        _line.Contacts = [new VoiceContact { AdoUser = "dana@contoso.com", PhoneNumber = Engineer }];
        OnCallDialogue.PickContributor(Failure, _line).Should().BeNull();
    }

    [Fact]
    public void PicksTheFirstPrWhoseAuthorIsAContact()
    {
        _line.Contacts = [new VoiceContact { AdoUser = "sam@contoso.com", PhoneNumber = DanaPhone }];
        OnCallDialogue.PickContributor(Failure, _line)!.PrId.Should().Be(109);
    }

    [Fact]
    public async Task RollbackTimeout_IsUnknown_AndNeverRetried()
    {
        _rollback.Setup(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>())).ThrowsAsync(new TaskCanceledException());
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("yes", default)).Should().StartWith(OnCallDialogue.RollbackUncertain);
        (await d.HandleTurnAsync("no", default)).Should().NotBeNull(); // declines the author question
        (await d.HandleTurnAsync("roll back", default)).Should().Be(OnCallDialogue.StillUncertain);
        d.ContextBlock().Should().Contain("could not be confirmed");
        _rollback.Verify(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RollbackRefused_SaysNothingIsRunning_AndAllowsAnotherTry()
    {
        _rollback.SetupSequence(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("refused", null, HttpStatusCode.Forbidden))
            .ReturnsAsync(new StartedRun(5, null));
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("yes", default)).Should().StartWith(OnCallDialogue.RollbackFailed);
        await d.HandleTurnAsync("no", default);
        (await d.HandleTurnAsync("roll back", default)).Should().Contain("Should I start");
        (await d.HandleTurnAsync("yes", default)).Should().Contain("run 5");
    }

    [Fact]
    public async Task FailureAfterTheRequestWasSent_IsUnknown_NotAFailure()
    {
        _rollback.Setup(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The requested operation requires an element of type 'Number'"));
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("yes", default)).Should().StartWith(OnCallDialogue.RollbackUncertain);
        await d.HandleTurnAsync("no", default);
        (await d.HandleTurnAsync("roll back", default)).Should().Be(OnCallDialogue.StillUncertain);
        _rollback.Verify(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ActionNeverAttempted_IsReportedAsNothingHappened()
    {
        _rollback.Setup(r => r.StartAsync(_line, Failure, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActionNotAttemptedException("not set up"));
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("yes", default)).Should().StartWith(OnCallDialogue.RollbackFailed);
    }

    [Fact]
    public async Task AuthorCallFailure_IsReported()
    {
        _authors.Setup(a => a.CallAsync(_line, Failure, DanaPr, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad", null, HttpStatusCode.BadRequest));
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("yes", default)).Should().StartWith("Sorry, I couldn't place the call to Dana.");
    }

    [Fact]
    public async Task AlreadyDone_SaysSoInsteadOfAskingAgain()
    {
        AllSucceed();
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("yes", default);
        await d.HandleTurnAsync("yes", default);
        await d.HandleTurnAsync("yes", default);

        (await d.HandleTurnAsync("open an incident", default)).Should().Be("I already opened it as work item 4242.");
        (await d.HandleTurnAsync("roll back", default)).Should().Be("I already started the rollback, run 20261208.4.");
        (await d.HandleTurnAsync("call Dana", default)).Should().Be("I already called Dana Lee.");
        d.ContextBlock().Should().Contain("opened as work item 4242").And.Contain("started as run 20261208.4")
            .And.Contain("Velo called Dana Lee about PR 112");
    }

    [Fact]
    public async Task TurnsAboutSomethingElse_GoToTheModel()
    {
        var d = Dialogue();
        d.Opening();
        await d.HandleTurnAsync("no", default);
        await d.HandleTurnAsync("no", default);
        await d.HandleTurnAsync("no", default);

        (await d.HandleTurnAsync("What's our change failure rate?", default)).Should().BeNull();
    }

    [Fact]
    public void FirstName_TakesTheFirstWord()
    {
        OnCallDialogue.FirstName("Dana Lee").Should().Be("Dana");
        OnCallDialogue.FirstName("Prince").Should().Be("Prince");
    }
}

public class AdoPipelineClientTests
{
    private sealed class CapturingHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        private int _next;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
            var (status, body) = responses[Math.Min(_next++, responses.Length - 1)];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly FailedDeployment Failure = new("org-1", "proj-1", "Deploy", "9", DateTimeOffset.UtcNow, null, null, []);

    private static VoiceLine Line() => new()
    {
        PhoneNumber = "+1", OrgId = "my org", ProjectId = "proj-1", AdoPipelineToken = "pat", RollbackPipelineId = 17,
    };

    [Fact]
    public async Task Rollback_QueuesTheConfiguredPipeline_WithBasicAuth()
    {
        var handler = new CapturingHandler((HttpStatusCode.OK, """{"id":321,"name":"20261208.4","state":"inProgress"}"""));
        var run = await new AdoRollbackStarter(new HttpClient(handler)).StartAsync(Line(), Failure, default);

        run.Should().Be(new StartedRun(321, "20261208.4"));
        var request = handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.AbsoluteUri.Should().Be("https://dev.azure.com/my%20org/proj-1/_apis/pipelines/17/runs?api-version=7.1");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Should().Be(":pat");
        handler.Bodies.Single().Should().Be("{}");
    }

    [Fact]
    public async Task Rollback_Refusal_ThrowsWithTheStatus()
    {
        var handler = new CapturingHandler((HttpStatusCode.Forbidden, "{}"));
        var act = () => new AdoRollbackStarter(new HttpClient(handler)).StartAsync(Line(), Failure, default);
        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Rollback_NotSetUp_ThrowsWithoutCallingAzureDevOps()
    {
        var handler = new CapturingHandler((HttpStatusCode.OK, "{}"));
        var line = Line();
        line.RollbackPipelineId = null;
        var act = () => new AdoRollbackStarter(new HttpClient(handler)).StartAsync(line, Failure, default);
        await act.Should().ThrowAsync<ActionNotAttemptedException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Authors_ReadsCreatedBy_AndSkipsPrsItCantRead()
    {
        var handler = new CapturingHandler(
            (HttpStatusCode.OK, """{"pullRequestId":112,"createdBy":{"displayName":"Dana Lee","uniqueName":"dana@contoso.com"}}"""),
            (HttpStatusCode.NotFound, "{}"));
        var found = await new AdoPullRequestAuthorLookup(new HttpClient(handler)).FindContributorsAsync(Line(), [112, 404], default);

        found.Should().ContainSingle().Which.Value.Should().Be(new PullRequestAuthor("Dana Lee", "dana@contoso.com"));
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsoluteUri.Should().Be("https://dev.azure.com/my%20org/proj-1/_apis/git/pullrequests/112?api-version=7.1");
    }

    [Fact]
    public async Task Authors_WithoutAToken_ReadsNothing()
    {
        var handler = new CapturingHandler((HttpStatusCode.OK, "{}"));
        var line = Line();
        line.AdoPipelineToken = null;
        (await new AdoPullRequestAuthorLookup(new HttpClient(handler)).FindContributorsAsync(line, [1], default)).Should().BeEmpty();
        handler.Requests.Should().BeEmpty();
    }
}

public class AuthorCallerTests
{
    private readonly Mock<ITwilioCallPlacer> _placer = new();
    private readonly InMemoryOnCallIncidentStore _store = new();

    private static readonly IncidentPullRequest Pr = new(112, "Move retries", "Dana Lee", "dana@contoso.com");
    private static readonly FailedDeployment Failure = new("org-1", "proj-1", "Deploy to Prod", "9", DateTimeOffset.UtcNow, null, null, [Pr]);

    private readonly VoiceLine _line = new()
    {
        PhoneNumber = "+15550100009", OrgId = "org-1", ProjectId = "proj-1", OnCallNumber = "+15559990000",
        Contacts = [new VoiceContact { AdoUser = "DANA@contoso.com", PhoneNumber = "+15557770000" }],
    };

    private AuthorCaller Caller() => new(
        Options.Create(new VoiceOptions { PublicBaseUrl = "https://voice.example" }), _placer.Object, _store, NullLogger<AuthorCaller>.Instance);

    [Fact]
    public async Task CallsTheContactFromTheLine_AndRemembersTheBrief()
    {
        _placer.Setup(p => p.PlaceCallAsync("+15550100009", "+15557770000", "https://voice.example/api/voice/author-twiml", It.IsAny<CancellationToken>()))
            .ReturnsAsync("CA60");

        (await Caller().CallAsync(_line, Failure, Pr, default)).Should().Be("CA60");

        var call = _store.FindContributorCall("CA60")!;
        call.AuthorPhoneNumber.Should().Be("+15557770000");
        call.OnCallNumber.Should().Be("+15559990000");
        call.Brief.Should().StartWith("Hi Dana Lee").And.Contain("number 112").And.Contain("Press 1");
    }

    [Fact]
    public async Task AuthorWhoIsNotAContact_IsNeverCalled()
    {
        var act = () => Caller().CallAsync(_line, Failure, Pr with { AuthorId = "eve@contoso.com" }, default);
        await act.Should().ThrowAsync<ActionNotAttemptedException>();
        _placer.VerifyNoOtherCalls();
    }
}

public class FailedDeployCallerAuthorTests
{
    private const string Line = "+15550100009";
    private const string Engineer = "+15559990000";

    private readonly Mock<ITwilioCallPlacer> _placer = new();
    private readonly Mock<IPullRequestAuthorLookup> _authors = new();
    private readonly InMemoryOnCallIncidentStore _store = new();
    private readonly VoiceOptions _options = new()
    {
        Enabled = true,
        PublicBaseUrl = "https://voice.example",
        Lines =
        [
            new VoiceLine
            {
                PhoneNumber = Line, OrgId = "org-1", ProjectId = "proj-1", AllowedCallers = [Engineer], Pin = "2468",
                OnCallNumber = Engineer, AdoPipelineToken = "pat",
            },
        ],
    };

    private static readonly FailedDeployment Failure = new("org-1", "proj-1", "Deploy", "9", DateTimeOffset.UtcNow, null,
        DateTimeOffset.UtcNow.AddDays(-1), [new IncidentPullRequest(112, "Move retries"), new IncidentPullRequest(109, "Bump EF")]);

    private FailedDeployCaller Caller() =>
        new(Options.Create(_options), _placer.Object, _store, _authors.Object, NullLogger<FailedDeployCaller>.Instance);

    [Fact]
    public async Task AddsAuthorsToTheIncident()
    {
        _placer.Setup(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("CA1");
        _authors.Setup(a => a.FindContributorsAsync(It.IsAny<VoiceLine>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, PullRequestAuthor> { [112] = new("Dana Lee", "dana@contoso.com") });

        await Caller().CallAsync(Failure, default);

        var stored = _store.Find("CA1")!;
        stored.PullRequests[0].Should().Be(new IncidentPullRequest(112, "Move retries", "Dana Lee", "dana@contoso.com"));
        stored.PullRequests[1].AuthorName.Should().BeNull();
    }

    [Fact]
    public async Task AuthorLookupFailure_StillPlacesTheCall()
    {
        _placer.Setup(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("CA2");
        _authors.Setup(a => a.FindContributorsAsync(It.IsAny<VoiceLine>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        (await Caller().CallAsync(Failure, default)).Should().Be(OnCallOutcome.CallPlaced);
        _store.Find("CA2").Should().Be(Failure);
    }

    [Fact]
    public async Task LineWithoutPipelineToken_DoesNotLookUpAuthors()
    {
        _options.Lines[0].AdoPipelineToken = null;
        _placer.Setup(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("CA3");

        await Caller().CallAsync(Failure, default);
        _authors.VerifyNoOtherCalls();
    }
}
