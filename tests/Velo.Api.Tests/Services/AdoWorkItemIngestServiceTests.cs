using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Velo.Api.Services;
using Velo.Shared.Contracts;
using Velo.Shared.Models;

namespace Velo.Api.Tests.Services;

public class AdoWorkItemIngestServiceTests
{
    private readonly Mock<IMetricsRepository> _repoMock = new();
    private readonly List<HttpRequestMessage> _requests = [];
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _responses = new();
    private List<WorkItemEventDto>? _saved;

    private AdoWorkItemIngestService CreateSut()
    {
        var handler = new StubHandler(req =>
        {
            lock (_requests) _requests.Add(req);
            var path = req.RequestUri!.AbsolutePath;
            return _responses.TryGetValue(path, out var r)
                ? new HttpResponseMessage(r.Status) { Content = new StringContent(r.Body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

        _repoMock.Setup(r => r.SaveWorkItemEventsAsync(It.IsAny<IReadOnlyList<WorkItemEventDto>>(), It.IsAny<CancellationToken>()))
                 .Callback<IReadOnlyList<WorkItemEventDto>, CancellationToken>((e, _) => _saved = e.ToList())
                 .ReturnsAsync((IReadOnlyList<WorkItemEventDto> e, CancellationToken _) => e.Count);

        return new AdoWorkItemIngestService(_repoMock.Object, factory.Object, NullLogger<AdoWorkItemIngestService>.Instance);
    }

    private const string WiqlPath = "/myorg/My%20Project/_apis/wit/wiql";
    private static string UpdatesPath(int id) => $"/myorg/My%20Project/_apis/wit/workItems/{id}/updates";

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static string Update(int rev, string? from, string to, DateTimeOffset changed) => $$"""
        {
          "id": {{rev}}, "workItemId": 0, "rev": {{rev}},
          "revisedDate": "9999-01-01T00:00:00Z",
          "fields": {
            "System.Rev": { "oldValue": {{rev - 1}}, "newValue": {{rev}} },
            "System.State": { {{(from is null ? "" : $"\"oldValue\": \"{from}\", ")}}"newValue": "{{to}}" },
            "System.ChangedDate": { "newValue": "{{Iso(changed)}}" }
          }
        }
        """;

    private static string UpdatesBody(params string[] updates) =>
        $$"""{ "count": {{updates.Length}}, "value": [ {{string.Join(",", updates)}} ] }""";

    [Fact]
    public async Task IngestAsync_StoresStateTransitionsFromTheLast30Days()
    {
        var now = DateTimeOffset.UtcNow;
        _responses[WiqlPath] = (HttpStatusCode.OK, """{ "workItems": [ { "id": 1 }, { "id": 2 }, { "id": 3 } ] }""");
        _responses[UpdatesPath(1)] = (HttpStatusCode.OK, UpdatesBody(
            Update(1, null, "New", now.AddDays(-60)),            // creation: not a transition
            Update(2, "New", "Active", now.AddDays(-40)),        // before the window
            Update(3, "Active", "Resolved", now.AddDays(-10)),
            Update(4, "Resolved", "Active", now.AddDays(-5))));
        _responses[UpdatesPath(2)] = (HttpStatusCode.OK, UpdatesBody(
            """{ "id": 2, "rev": 2, "fields": { "System.Title": { "oldValue": "a", "newValue": "b" } } }"""));
        // Work item 3 cannot be read (404): skipped, the rest still saved.

        var stored = await CreateSut().IngestAsync("myorg", "My Project", "token", CancellationToken.None);

        stored.Should().Be(2);
        _saved.Should().NotBeNull();
        _saved!.Select(e => (e.WorkItemId, e.OldState, e.NewState))
            .Should().BeEquivalentTo(new[] { (1, "Active", "Resolved"), (1, "Resolved", "Active") });
        _saved.Should().OnlyContain(e => e.OrgId == "myorg" && e.ProjectId == "My Project");
        _saved.Single(e => e.NewState == "Resolved").ChangedAt
            .Should().BeCloseTo(now.AddDays(-10), TimeSpan.FromMilliseconds(5));

        var wiql = _requests.Single(r => r.RequestUri!.AbsolutePath == WiqlPath);
        wiql.Method.Should().Be(HttpMethod.Post);
        wiql.Headers.Authorization!.Parameter.Should().Be("token");
    }

    [Fact]
    public async Task IngestAsync_ReturnsZero_WhenWiqlFails()
    {
        _responses[WiqlPath] = (HttpStatusCode.Unauthorized, "{}");

        var stored = await CreateSut().IngestAsync("myorg", "My Project", "token", CancellationToken.None);

        stored.Should().Be(0);
        _repoMock.Verify(r => r.SaveWorkItemEventsAsync(It.IsAny<IReadOnlyList<WorkItemEventDto>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IngestAsync_ReadsEveryPageOfUpdates()
    {
        var now = DateTimeOffset.UtcNow;
        var firstPage = Enumerable.Range(1, 200)
            .Select(rev => $$"""{ "id": {{rev}}, "rev": {{rev}}, "fields": { "System.Title": { "newValue": "t{{rev}}" } } }""")
            .ToArray();
        _responses[WiqlPath] = (HttpStatusCode.OK, """{ "workItems": [ { "id": 9 } ] }""");

        var calls = 0;
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == WiqlPath)
                return Json(_responses[WiqlPath].Body);
            calls++;
            return req.RequestUri.Query.Contains("$skip=0")
                ? Json(UpdatesBody(firstPage))
                : Json(UpdatesBody(Update(201, "Active", "Done", now.AddDays(-1))));
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler));
        _repoMock.Setup(r => r.SaveWorkItemEventsAsync(It.IsAny<IReadOnlyList<WorkItemEventDto>>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((IReadOnlyList<WorkItemEventDto> e, CancellationToken _) => e.Count);
        var sut = new AdoWorkItemIngestService(_repoMock.Object, factory.Object, NullLogger<AdoWorkItemIngestService>.Instance);

        var stored = await sut.IngestAsync("myorg", "My Project", "token", CancellationToken.None);

        calls.Should().Be(2);
        stored.Should().Be(1);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
