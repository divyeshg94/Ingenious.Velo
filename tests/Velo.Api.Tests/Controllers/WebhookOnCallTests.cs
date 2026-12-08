using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Velo.Api.Controllers;
using Velo.Api.Services;
using Velo.Shared.Contracts;
using Velo.Shared.Models;
using Velo.SQL;
using Velo.Voice.OnCall;
using Xunit;

namespace Velo.Api.Tests.Controllers;

/// <summary>The ADO webhook's hand-off to Velo On-Call when a deployment fails.</summary>
public class WebhookOnCallTests : IDisposable
{
    private const string Secret = "test-secret";
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Mock<IMetricsRepository> _repo = new();
    private readonly RecordingCaller _caller = new();
    private readonly ServiceProvider _services;
    private readonly VeloDbContext _db;

    public WebhookOnCallTests()
    {
        _repo.Setup(r => r.GetRunsInPeriodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<VeloDbContext>(o => o.UseInMemoryDatabase(_dbName))
            .AddSingleton(_repo.Object)
            .AddSingleton<IFailedDeployCaller>(_caller)
            .AddSingleton<FailedDeployOnCallTrigger>()
            .BuildServiceProvider();
        _db = new VeloDbContext(new DbContextOptionsBuilder<VeloDbContext>().UseInMemoryDatabase(_dbName).Options);
    }

    public void Dispose()
    {
        _db.Dispose();
        _services.Dispose();
    }

    private WebhookController Controller(bool voiceEnabled, string result, string pipelineName)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Webhook:Secret"] = Secret,
                ["Voice:Enabled"] = voiceEnabled ? "true" : "false",
            })
            .Build();

        var controller = new WebhookController(
            _repo.Object, _db, Mock.Of<IDoraComputeService>(), config,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WebhookController>.Instance);

        var payload = $$"""
        {
          "eventType": "build.complete",
          "resource": {
            "id": 77,
            "buildNumber": "20261207.4",
            "status": "completed",
            "result": "{{result}}",
            "startTime": "2026-12-07T09:00:00Z",
            "finishTime": "2026-12-07T09:12:00Z",
            "project": { "name": "MyProject" },
            "definition": { "id": 3, "name": "{{pipelineName}}" },
            "requestedBy": { "displayName": "Dana Lee" }
          },
          "resourceContainers": { "account": { "baseUrl": "https://dev.azure.com/myorg/" } }
        }
        """;
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-Velo-Secret"] = Secret;
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        return controller;
    }

    [Fact]
    public async Task FailedDeploy_WithVoiceOn_RingsOnCall()
    {
        var result = await Controller(voiceEnabled: true, "failed", "Deploy to Prod").AdoEvent(CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        var d = await _caller.Called.WaitAsync(TimeSpan.FromSeconds(5));
        d.OrgId.Should().Be("myorg");
        d.ProjectId.Should().Be("MyProject");
        d.PipelineName.Should().Be("Deploy to Prod");
        d.RunNumber.Should().Be("20261207.4");
        d.TriggeredBy.Should().Be("Dana Lee");
    }

    [Theory]
    [InlineData(true, "succeeded", "Deploy to Prod")]   // deploy that worked
    [InlineData(true, "failed", "CI build")]            // failed build, not a deployment
    [InlineData(false, "failed", "Deploy to Prod")]     // voice switched off
    public async Task OtherRuns_DoNotRing(bool voiceEnabled, string result, string pipelineName)
    {
        await Controller(voiceEnabled, result, pipelineName).AdoEvent(CancellationToken.None);

        var rang = await Task.WhenAny(_caller.Called, Task.Delay(500)) == _caller.Called;
        rang.Should().BeFalse();
    }

    private sealed class RecordingCaller : IFailedDeployCaller
    {
        private readonly TaskCompletionSource<FailedDeployment> _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<FailedDeployment> Called => _called.Task;

        public Task<OnCallOutcome> CallAsync(FailedDeployment deployment, CancellationToken ct)
        {
            _called.TrySetResult(deployment);
            return Task.FromResult(OnCallOutcome.CallPlaced);
        }
    }
}
