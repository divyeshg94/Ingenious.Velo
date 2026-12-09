using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Velo.Api.Services;
using Velo.Shared.Contracts;
using Velo.Shared.Models;
using Velo.Voice;
using Velo.Voice.OnCall;
using Xunit;

namespace Velo.Api.Tests.Voice;

public class SpokenConfirmationTests
{
    [Theory]
    [InlineData("yes")]
    [InlineData("Yes, please.")]
    [InlineData("yeah go ahead")]
    [InlineData("Sure.")]
    [InlineData("do it")]
    [InlineData("Okay")]
    [InlineData("Okay, please do.")]
    [InlineData("Yeah, open it, thanks")]
    [InlineData("Sounds good")]
    public void Yes(string said) => SpokenConfirmation.Classify(said).Should().Be(ConfirmationAnswer.Yes);

    [Theory]
    [InlineData("no")]
    [InlineData("Nope.")]
    [InlineData("don't")]
    [InlineData("Don’t do that")]
    [InlineData("not yet")]
    [InlineData("hold on")]
    [InlineData("Don’t open it")]
    [InlineData("I wouldn't do it")]
    [InlineData("Never mind")]
    public void No(string said) => SpokenConfirmation.Classify(said).Should().Be(ConfirmationAnswer.No);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("yes, I mean no")]
    [InlineData("please don't")]
    [InlineData("who merged the last PR?")]
    [InlineData("yesterday")]
    [InlineData("nobody")]
    [InlineData("Please explain what failed")]
    [InlineData("Are you sure?")]
    [InlineData("are you sure")]
    [InlineData("Should I do it")]
    [InlineData("Do you know who merged it")]
    [InlineData("Yes but first tell me what changed")]
    [InlineData("I'm not sure")]
    [InlineData("I don't know")]
    [InlineData("okay what failed")]
    public void Unclear(string said) => SpokenConfirmation.Classify(said).Should().Be(ConfirmationAnswer.Unclear);

    [Theory]
    [InlineData("open an incident", true)]
    [InlineData("Can you create a work item for this?", true)]
    [InlineData("please file a bug", true)]
    [InlineData("what's the incident about?", false)]
    [InlineData("how many bugs are open", false)]
    public void AsksToOpenIncident(string said, bool expected) =>
        SpokenConfirmation.AsksToOpenIncident(said).Should().Be(expected);
}

public class FailedDeploymentTests
{
    private static FailedDeployment Make(params IncidentPullRequest[] prs) => new(
        "org", "proj", "Deploy to Prod", "42", DateTimeOffset.Parse("2026-12-07T09:00:00Z"), "Dana",
        prs.Length == 0 ? null : DateTimeOffset.Parse("2026-12-06T09:00:00Z"), prs);

    [Fact]
    public void Brief_NamesUpToThreePrsAndCountsTheRest()
    {
        var brief = Make(
            new(1, "One"), new(2, "Two"), new(3, "Three"), new(4, "Four"), new(5, "Five")).SpokenBrief();

        brief.Should().Contain("5 pull requests").And.Contain("number 1, One").And.Contain("number 3, Three")
            .And.Contain("and 2 more").And.NotContain("Four").And.EndWith(FailedDeployment.IncidentQuestion);
    }

    [Fact]
    public void Brief_WithNoBaseline_SaysItCannotCompare()
    {
        Make().SpokenBrief().Should().Contain("don't have a recent good deploy");
    }

    [Fact]
    public void Brief_StripsControlCharactersFromTitles()
    {
        Make(new IncidentPullRequest(7, "Fix\nlogin\u0007")).SpokenBrief().Should().Contain("number 7, Fix login");
    }

    [Fact]
    public void ContextBlock_ListsTheFactsAndAuthors()
    {
        var d = Make(new IncidentPullRequest(1, "One", "Dana Lee"));
        d.ContextBlock().Should().Contain("PR 1: One (by Dana Lee)");
    }
}

public class OnCallIncidentStoreTests
{
    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Cooldown_BlocksASecondCallUntilItPasses()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-07T09:00:00Z"));
        var store = new InMemoryOnCallIncidentStore(time);

        store.TryClaimLine("+1 555 0100", TimeSpan.FromMinutes(15)).Should().BeTrue();
        store.TryClaimLine("+15550100", TimeSpan.FromMinutes(15)).Should().BeFalse();
        time.Now = time.Now.AddMinutes(16);
        store.TryClaimLine("+15550100", TimeSpan.FromMinutes(15)).Should().BeTrue();
    }

    [Fact]
    public void Release_FreesTheLineAfterAFailedCall()
    {
        var store = new InMemoryOnCallIncidentStore();
        store.TryClaimLine("+15550100", TimeSpan.FromMinutes(15)).Should().BeTrue();
        store.ReleaseLine("+15550100");
        store.TryClaimLine("+15550100", TimeSpan.FromMinutes(15)).Should().BeTrue();
    }

    [Fact]
    public void Find_ForgetsOldCalls()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-07T09:00:00Z"));
        var store = new InMemoryOnCallIncidentStore(time);
        var d = new FailedDeployment("o", "p", "Deploy", "1", time.Now, null, null, []);

        store.Add("CA1", d);
        store.Find("CA1").Should().Be(d);
        store.Find(null).Should().BeNull();
        time.Now = time.Now.AddHours(7);
        store.Find("CA1").Should().BeNull();
    }
}

public class FailedDeployCallerTests
{
    private const string Line = "+15550100009";
    private const string Engineer = "+15559990000";

    private readonly Mock<ITwilioCallPlacer> _placer = new();
    private readonly Mock<IPullRequestAuthorLookup> _authorLookup = new();
    private readonly InMemoryOnCallIncidentStore _store = new();
    private readonly VoiceOptions _options = new()
    {
        Enabled = true,
        PublicBaseUrl = "https://voice.example",
        Lines =
        [
            new VoiceLine
            {
                PhoneNumber = Line, OrgId = "Org-1", ProjectId = "Proj-1",
                AllowedCallers = [Engineer], Pin = "2468", OnCallNumber = Engineer,
            },
        ],
    };

    private static readonly FailedDeployment Failure = new("org-1", "proj-1", "Deploy", "9", DateTimeOffset.UtcNow, null, null, []);

    private FailedDeployCaller Caller() =>
        new(Options.Create(_options), _placer.Object, _store, _authorLookup.Object, NullLogger<FailedDeployCaller>.Instance);

    [Fact]
    public async Task PlacesTheCallFromTheLineToTheOnCallNumber_AndRemembersTheIncident()
    {
        _placer.Setup(p => p.PlaceCallAsync(Line, Engineer, "https://voice.example/api/voice/twiml", It.IsAny<CancellationToken>()))
            .ReturnsAsync("CA77");

        (await Caller().CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CallPlaced);
        _store.Find("CA77").Should().Be(Failure);
    }

    [Fact]
    public async Task SecondFailureInsideTheCooldown_DoesNotRingAgain()
    {
        _placer.Setup(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("CA1");
        var caller = Caller();

        await caller.CallAsync(Failure, CancellationToken.None);
        (await caller.CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CoolingDown);
        _placer.Verify(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TwilioFailure_FreesTheLineForTheNextFailure()
    {
        _placer.SetupSequence(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("400"))
            .ReturnsAsync("CA2");
        var caller = Caller();

        (await caller.CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CallFailed);
        (await caller.CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CallPlaced);
    }

    [Fact]
    public async Task TwilioTimeout_FreesTheLineAndReportsCallFailed()
    {
        _placer.SetupSequence(p => p.PlaceCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("HttpClient.Timeout elapsed"))
            .ReturnsAsync("CA3");
        var caller = Caller();

        (await caller.CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CallFailed);
        (await caller.CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.CallPlaced);
    }

    [Fact]
    public async Task OnCallNumberNotAllowedOnTheLine_PlacesNoCall()
    {
        _options.Lines[0].AllowedCallers = ["+15551112222"];
        (await Caller().CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.LineNotUsable);
        _placer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LineWithoutPin_PlacesNoCall()
    {
        _options.Lines[0].Pin = null;
        (await Caller().CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.LineNotUsable);
        _placer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OtherProjectOrVoiceOff_PlacesNoCall()
    {
        (await Caller().CallAsync(Failure with { ProjectId = "other" }, CancellationToken.None)).Should().Be(OnCallOutcome.NoOnCallLine);
        _options.Enabled = false;
        (await Caller().CallAsync(Failure, CancellationToken.None)).Should().Be(OnCallOutcome.VoiceDisabled);
        _placer.VerifyNoOtherCalls();
    }
}

public class OnCallHttpClientTests
{
    private sealed class CapturingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Twilio_PostsTheCallWithBasicAuth_AndReturnsTheSid()
    {
        var handler = new CapturingHandler(HttpStatusCode.Created, """{"sid":"CA123","status":"queued"}""");
        var placer = new TwilioRestCallPlacer(new HttpClient(handler),
            Options.Create(new VoiceOptions { TwilioAccountSid = "AC1", TwilioAuthToken = "tok" }));

        var sid = await placer.PlaceCallAsync("+15550100001", "+15559990000", "https://voice.example/api/voice/twiml", CancellationToken.None);

        sid.Should().Be("CA123");
        handler.Request!.RequestUri!.ToString().Should().Be("https://api.twilio.com/2010-04-01/Accounts/AC1/Calls.json");
        handler.Request.Headers.Authorization!.Scheme.Should().Be("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(handler.Request.Headers.Authorization.Parameter!)).Should().Be("AC1:tok");
        handler.RequestBody.Should().Contain("To=%2B15559990000").And.Contain("From=%2B15550100001")
            .And.Contain("Url=https%3A%2F%2Fvoice.example%2Fapi%2Fvoice%2Ftwiml");
    }

    [Fact]
    public async Task Twilio_Refusal_Throws()
    {
        var placer = new TwilioRestCallPlacer(new HttpClient(new CapturingHandler(HttpStatusCode.BadRequest, "{}")),
            Options.Create(new VoiceOptions { TwilioAccountSid = "AC1", TwilioAuthToken = "tok" }));

        var act = () => placer.PlaceCallAsync("+1", "+2", "https://x", CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Twilio_WithoutAccountSid_Throws()
    {
        var placer = new TwilioRestCallPlacer(new HttpClient(new CapturingHandler(HttpStatusCode.Created, "{}")),
            Options.Create(new VoiceOptions { TwilioAuthToken = "tok" }));

        var act = () => placer.PlaceCallAsync("+1", "+2", "https://x", CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Ado_CreatesABugWithTitleReproStepsAndTags()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, """{"id":4242}""");
        var creator = new AdoIncidentWorkItemCreator(new HttpClient(handler));
        var line = new VoiceLine { OrgId = "contoso", ProjectId = "Web App", AdoWorkItemToken = "pat" };
        var failure = new FailedDeployment("contoso", "Web App", "Deploy <Prod>", "7", DateTimeOffset.Parse("2026-12-07T09:00:00Z"), null,
            null, [new IncidentPullRequest(3, "A & B")]);

        var id = await creator.CreateAsync(line, failure, CancellationToken.None);

        id.Should().Be(4242);
        handler.Request!.RequestUri!.AbsoluteUri.Should().Be("https://dev.azure.com/contoso/Web%20App/_apis/wit/workitems/$Bug?api-version=7.1");
        handler.Request.Content!.Headers.ContentType!.MediaType.Should().Be("application/json-patch+json");
        Encoding.UTF8.GetString(Convert.FromBase64String(handler.Request.Headers.Authorization!.Parameter!)).Should().Be(":pat");
        handler.RequestBody.Should().Contain("/fields/System.Title").And.Contain("Failed deployment: Deploy \\u003CProd\\u003E run 7")
            .And.Contain("Microsoft.VSTS.TCM.ReproSteps").And.Contain("velo-oncall")
            .And.Contain("A \\u0026amp; B");
    }

    [Fact]
    public async Task Ado_IssueType_SkipsReproSteps()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, """{"id":1}""");
        var creator = new AdoIncidentWorkItemCreator(new HttpClient(handler));
        var line = new VoiceLine { OrgId = "o", ProjectId = "p", AdoWorkItemToken = "pat", IncidentWorkItemType = "Issue" };

        await creator.CreateAsync(line, new FailedDeployment("o", "p", "D", "1", DateTimeOffset.UtcNow, null, null, []), CancellationToken.None);

        handler.Request!.RequestUri!.AbsolutePath.Should().EndWith("/_apis/wit/workitems/$Issue");
        handler.RequestBody.Should().NotContain("ReproSteps");
    }

    [Fact]
    public async Task Ado_WithoutToken_Throws()
    {
        var creator = new AdoIncidentWorkItemCreator(new HttpClient(new CapturingHandler(HttpStatusCode.OK, "{}")));
        var act = () => creator.CreateAsync(new VoiceLine { OrgId = "o", ProjectId = "p" },
            new FailedDeployment("o", "p", "D", "1", DateTimeOffset.UtcNow, null, null, []), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}

public class FailedDeployOnCallTriggerTests
{
    private static readonly DateTimeOffset FailedStart = DateTimeOffset.Parse("2026-12-07T09:00:00Z");

    private static PipelineRunDto Run(string result, DateTimeOffset start, int pipelineId = 5, bool deploy = true) => new()
    {
        Id = Guid.NewGuid(), OrgId = "org", ProjectId = "proj", AdoPipelineId = pipelineId, PipelineName = "Deploy to Prod",
        RunNumber = start.ToString("yyyyMMdd.HH"), Result = result, StartTime = start, FinishTime = start.AddMinutes(10),
        IsDeployment = deploy, TriggeredBy = "Dana",
    };

    private static PullRequestEventDto Pr(int id, string status, DateTimeOffset? closed, string title = "t") => new()
    {
        Id = Guid.NewGuid(), OrgId = "org", ProjectId = "proj", PrId = id, Title = title, Status = status,
        CreatedAt = (closed ?? FailedStart).AddDays(-2), ClosedAt = closed,
    };

    [Fact]
    public void OnlyFailedDeploymentsTrigger()
    {
        FailedDeployOnCallTrigger.IsFailedDeployment(Run("failed", FailedStart)).Should().BeTrue();
        FailedDeployOnCallTrigger.IsFailedDeployment(Run("Failed", FailedStart)).Should().BeTrue();
        FailedDeployOnCallTrigger.IsFailedDeployment(Run("succeeded", FailedStart)).Should().BeFalse();
        FailedDeployOnCallTrigger.IsFailedDeployment(Run("partiallySucceeded", FailedStart)).Should().BeFalse();
        FailedDeployOnCallTrigger.IsFailedDeployment(Run("failed", FailedStart, deploy: false)).Should().BeFalse();
    }

    [Fact]
    public async Task Build_ListsPrsMergedBetweenTheLastGoodDeployOfThisPipelineAndTheFailure()
    {
        var failed = Run("failed", FailedStart);
        var lastGood = Run("succeeded", FailedStart.AddHours(-20));          // finishes at -19h50m
        var olderGood = Run("succeeded", FailedStart.AddDays(-3));
        var otherPipelineGood = Run("succeeded", FailedStart.AddHours(-2), pipelineId: 6);
        var nonDeployGood = Run("succeeded", FailedStart.AddHours(-4), deploy: false); // same pipeline, no deploy stage
        var failedBefore = Run("failed", FailedStart.AddHours(-5));

        var repo = new Mock<IMetricsRepository>();
        repo.Setup(r => r.GetRunsInPeriodAsync("org", "proj", It.IsAny<DateTimeOffset>(), FailedStart, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([failedBefore, nonDeployGood, lastGood, olderGood, otherPipelineGood]);
        repo.Setup(r => r.GetCompletedPrEventsAsync("org", "proj", lastGood.FinishTime!.Value, FailedStart,
                FailedDeployOnCallTrigger.MaxPullRequests, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Pr(11, "completed", FailedStart.AddHours(-3), "Older"),
                Pr(10, "completed", FailedStart.AddHours(-1), "Newest"),
                Pr(10, "completed", FailedStart.AddHours(-2), "Newest"),       // a second event for the same PR
            ]);

        var d = await FailedDeployOnCallTrigger.BuildAsync(repo.Object, failed, CancellationToken.None);

        d.LastGoodDeployAt.Should().Be(lastGood.FinishTime);
        d.PullRequests.Should().Equal(new IncidentPullRequest(10, "Newest"), new IncidentPullRequest(11, "Older"));
        d.PipelineName.Should().Be("Deploy to Prod");
        d.TriggeredBy.Should().Be("Dana");
        d.FailedAt.Should().Be(failed.FinishTime);
        repo.Verify(r => r.GetPrEventsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Build_WithNoGoodDeployOnRecord_ListsNoPrs()
    {
        var repo = new Mock<IMetricsRepository>();
        repo.Setup(r => r.GetRunsInPeriodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var d = await FailedDeployOnCallTrigger.BuildAsync(repo.Object, Run("failed", FailedStart), CancellationToken.None);

        d.LastGoodDeployAt.Should().BeNull();
        d.PullRequests.Should().BeEmpty();
        repo.Verify(r => r.GetCompletedPrEventsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
