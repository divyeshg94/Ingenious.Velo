using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Velo.Voice.OnCall;

/// <summary>The three things Velo can do on an on-call call, each only after a spoken yes.</summary>
public enum OnCallStep { OpenIncident, Rollback, CallAuthor }

/// <summary>
/// The scripted part of an on-call call. After the brief, Velo asks about each step in turn (open an
/// incident, start the rollback, call the PR author in), and runs a step only on a clear spoken yes to
/// the question that names it. Answers are read by <see cref="SpokenConfirmation"/>, never by the model.
/// A caller who goes off script gets the model; asking for a step later ("roll back") asks its question again.
/// </summary>
public sealed partial class OnCallDialogue
{
    internal const string WhatElse = "What else would you like to know?";
    internal const string NotCaught = "Sorry, I didn't catch that. ";
    internal const string IncidentDeclined = "Okay, I won't open one.";
    internal const string IncidentNoToken =
        "I can't open work items from this line yet, so nothing was opened. You'll need to open it in Azure DevOps.";
    internal const string IncidentFailed =
        "Sorry, Azure DevOps didn't accept the work item, so nothing was opened. Please open it in Azure DevOps.";
    internal const string IncidentUncertain =
        "Sorry, I couldn't confirm whether Azure DevOps opened the work item. Please check Azure DevOps before you open one yourself.";
    internal const string RollbackDeclined = "Okay, I won't start a rollback.";
    internal const string RollbackNotSetUp =
        "Rollback isn't set up for this line, so I can't start one. You'll need to roll back in Azure DevOps.";
    internal const string RollbackFailed =
        "Sorry, Azure DevOps didn't start the rollback, so nothing is running. Please start it in Azure DevOps.";
    internal const string RollbackUncertain =
        "Sorry, I couldn't confirm whether Azure DevOps started the rollback. Please check Azure DevOps before you start one yourself.";
    internal const string AuthorNotAvailable =
        "I don't have a phone number for any of these pull request authors, so I can't call anyone in.";
    internal const string StillUncertain =
        "I couldn't confirm the earlier attempt, so I won't try it again on this call. Please check first.";

    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(15);

    private enum StepState { Open, Done, Declined, Unknown }

    private readonly FailedDeployment _incident;
    private readonly VoiceLine _line;
    private readonly IIncidentWorkItemCreator _workItems;
    private readonly IRollbackStarter _rollback;
    private readonly IAuthorCaller _authors;
    private readonly ILogger _logger;
    private readonly string? _callSid;

    private readonly IncidentPullRequest? _author;
    private readonly List<OnCallStep> _queue = [];
    private readonly Dictionary<OnCallStep, StepState> _state = new()
    {
        [OnCallStep.OpenIncident] = StepState.Open,
        [OnCallStep.Rollback] = StepState.Open,
        [OnCallStep.CallAuthor] = StepState.Open,
    };

    private OnCallStep? _awaiting;
    private bool _reasked;
    private bool _offScript;
    private int? _workItemId;
    private StartedRun? _rollbackRun;

    public OnCallDialogue(
        FailedDeployment incident,
        VoiceLine line,
        IIncidentWorkItemCreator workItems,
        IRollbackStarter rollback,
        IAuthorCaller authors,
        ILogger logger,
        string? callSid)
    {
        _incident = incident;
        _line = line;
        _workItems = workItems;
        _rollback = rollback;
        _authors = authors;
        _logger = logger;
        _callSid = callSid;
        _author = PickContributor(incident, line);

        _queue.Add(OnCallStep.OpenIncident);
        if (line.CanRollBack) _queue.Add(OnCallStep.Rollback);
        if (_author is not null) _queue.Add(OnCallStep.CallAuthor);
    }

    /// <summary>The step whose yes-or-no question is waiting for an answer, if any.</summary>
    public OnCallStep? Awaiting => _awaiting;

    /// <summary>The newest PR whose author is one of the line's contacts (and isn't the on-call engineer).</summary>
    internal static IncidentPullRequest? PickContributor(FailedDeployment incident, VoiceLine line)
    {
        var onCall = string.IsNullOrWhiteSpace(line.OnCallNumber) ? null : VoiceOptions.NormalizePhone(line.OnCallNumber);
        return incident.PullRequests.FirstOrDefault(pr =>
            line.FindContactNumber(pr.AuthorId) is { } number &&
            VoiceOptions.NormalizePhone(number) != onCall &&
            !string.IsNullOrWhiteSpace(pr.AuthorName));
    }

    /// <summary>The brief, then the first question.</summary>
    public string Opening() => _incident.SpokenSummary() + AskNext();

    /// <returns>What to say, or null when the turn isn't about a step and should go to the model.</returns>
    public Task<string?> HandleTurnAsync(string said, CancellationToken ct) => HandleTurnAsync(said, null, ct);

    /// <param name="beforeAction">
    /// Called just before a confirmed step calls Azure DevOps or Twilio, so the session can tell the
    /// caller to hold on instead of leaving them in silence while it runs.
    /// </param>
    /// <returns>What to say, or null when the turn isn't about a step and should go to the model.</returns>
    public async Task<string?> HandleTurnAsync(string said, Func<CancellationToken, Task>? beforeAction, CancellationToken ct)
    {
        if (_awaiting is { } step)
        {
            // "Yes, open an incident" while the rollback question waits is about the incident, not a yes to
            // the rollback: a named different step is asked about first, and this question comes back after.
            if (AskedFor(said) is { } other && other != step)
            {
                _awaiting = null;
                _queue.Insert(0, step);
                return ResumeAfter(Request(other));
            }

            switch (SpokenConfirmation.Classify(said, EchoWords(step)))
            {
                case ConfirmationAnswer.Yes:
                    _awaiting = null;
                    return await RunAsync(step, beforeAction, ct) + " " + FollowUp();

                case ConfirmationAnswer.No:
                    _awaiting = null;
                    _state[step] = StepState.Declined;
                    _logger.LogInformation("VOICE ONCALL: call {CallSid} declined {Step}", VoiceLog.Safe(_callSid), step);
                    return Declined(step) + " " + FollowUp();

                default:
                    if (!_reasked)
                    {
                        _reasked = true;
                        return NotCaught + Question(step);
                    }
                    // Still unclear: it's a question for the model. Nothing runs without a later, explicit yes.
                    _awaiting = null;
                    _offScript = true;
                    return null;
            }
        }

        return AskedFor(said) is { } asked ? Request(asked) : null;
    }

    /// <summary>Facts and step status for the model, so it never claims an action Velo didn't take.</summary>
    public string ContextBlock()
    {
        var sb = new StringBuilder(_incident.ContextBlock());
        sb.AppendLine(_state[OnCallStep.OpenIncident] switch
        {
            StepState.Done => $"Incident work item: opened as work item {_workItemId}.",
            StepState.Unknown => "Incident work item: an attempt to open one could not be confirmed; the caller must check Azure DevOps.",
            _ => "Incident work item: not opened. The caller can say \"open an incident\".",
        });
        sb.AppendLine(!_line.CanRollBack
            ? "Rollback: not set up on this line; Velo can't start one."
            : _state[OnCallStep.Rollback] switch
            {
                StepState.Done => $"Rollback: started as run {RunLabel()}. Approvals on it still apply in Azure DevOps.",
                StepState.Unknown => "Rollback: an attempt to start it could not be confirmed; the caller must check Azure DevOps.",
                _ => "Rollback: not started. The caller can say \"roll back\".",
            });
        sb.AppendLine(_author is null
            ? "PR author call: no PR author has a phone number on this line; Velo can't call anyone in."
            : _state[OnCallStep.CallAuthor] switch
            {
                StepState.Done => $"PR author call: Velo called {FailedDeployment.Clean(_author.AuthorName)} about PR {_author.PrId}.",
                StepState.Unknown => $"PR author call: the call to {FailedDeployment.Clean(_author.AuthorName)} could not be confirmed.",
                _ => $"PR author call: not placed. The caller can say \"call {FirstName(_author.AuthorName)}\".",
            });
        return sb.ToString();
    }

    private string AskNext()
    {
        while (_queue.Count > 0)
        {
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (_state[next] == StepState.Open) return Ask(next);
        }
        return WhatElse;
    }

    private string FollowUp() => _offScript ? WhatElse : AskNext();

    /// <summary>After a request that only got a status (not set up, already done), ask the interrupted question again.</summary>
    private string ResumeAfter(string answer) => _awaiting is null ? answer + " " + AskNext() : answer;

    private string Ask(OnCallStep step)
    {
        _awaiting = step;
        _reasked = false;
        return Question(step);
    }

    /// <summary>The caller asked for a step: say why it can't run, or ask its question. Never runs it directly.</summary>
    private string Request(OnCallStep step)
    {
        _queue.Remove(step);
        switch (step)
        {
            case OnCallStep.Rollback when !_line.CanRollBack:
                return RollbackNotSetUp;
            case OnCallStep.CallAuthor when _author is null:
                return AuthorNotAvailable;
        }

        return _state[step] switch
        {
            StepState.Done => step switch
            {
                OnCallStep.OpenIncident => $"I already opened it as work item {_workItemId}.",
                OnCallStep.Rollback => $"I already started the rollback, run {RunLabel()}.",
                _ => $"I already called {FailedDeployment.Clean(_author!.AuthorName)}.",
            },
            StepState.Unknown => StillUncertain,
            _ => Ask(step),
        };
    }

    private string Question(OnCallStep step) => step switch
    {
        OnCallStep.OpenIncident => FailedDeployment.IncidentQuestion,
        OnCallStep.Rollback => string.IsNullOrWhiteSpace(_line.RollbackPipelineName)
            ? "Should I start the rollback pipeline in Azure DevOps? Please say yes or no."
            : $"Should I start the {FailedDeployment.Clean(_line.RollbackPipelineName)} pipeline in Azure DevOps to roll back? Please say yes or no.",
        _ => $"Pull request {_author!.PrId} was written by {FailedDeployment.Clean(_author.AuthorName)}. " +
             $"Should I call {FirstName(_author.AuthorName)} and offer to connect them to you? Please say yes or no.",
    };

    private string Declined(OnCallStep step) => step switch
    {
        OnCallStep.OpenIncident => IncidentDeclined,
        OnCallStep.Rollback => RollbackDeclined,
        _ => $"Okay, I won't call {FirstName(_author!.AuthorName)}.",
    };

    private async Task<string> RunAsync(OnCallStep step, Func<CancellationToken, Task>? beforeAction, CancellationToken ct)
    {
        if (step == OnCallStep.OpenIncident && string.IsNullOrWhiteSpace(_line.AdoWorkItemToken))
            return IncidentNoToken;

        if (beforeAction is not null)
        {
            // The caller already said yes: a failure to say "one moment" must not stop the step.
            try { await beforeAction(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "VOICE ONCALL: could not tell call {CallSid} to hold on", VoiceLog.Safe(_callSid));
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ActionTimeout);
        try
        {
            switch (step)
            {
                case OnCallStep.OpenIncident:
                    _workItemId = await _workItems.CreateAsync(_line, _incident, timeout.Token);
                    _state[step] = StepState.Done;
                    _logger.LogInformation("VOICE ONCALL: call {CallSid} opened work item {WorkItemId} after a spoken yes",
                        VoiceLog.Safe(_callSid), _workItemId);
                    return $"Done. I opened work item {_workItemId} for this failure.";

                case OnCallStep.Rollback:
                    _rollbackRun = await _rollback.StartAsync(_line, _incident, timeout.Token);
                    _state[step] = StepState.Done;
                    _logger.LogInformation("VOICE ONCALL: call {CallSid} started rollback run {RunId} after a spoken yes",
                        VoiceLog.Safe(_callSid), _rollbackRun.Id);
                    return $"Done. I started the rollback, run {RunLabel()}. Any approvals on it still apply in Azure DevOps.";

                default:
                    await _authors.CallAsync(_line, _incident, _author!, timeout.Token);
                    _state[step] = StepState.Done;
                    _logger.LogInformation("VOICE ONCALL: call {CallSid} called in the author of PR {PrId} after a spoken yes",
                        VoiceLog.Safe(_callSid), _author!.PrId);
                    return $"Done. I'm calling {FirstName(_author.AuthorName)} now. If they press 1, your phone will ring to connect you.";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "VOICE ONCALL: {Step} failed on call {CallSid}", step, VoiceLog.Safe(_callSid));
            // Only a definite refusal (or a step that never left Velo) means nothing happened. A timeout or an
            // unreadable response, even after a success status, may have gone through, so say the result is
            // unknown and never retry it on this call.
            var definite = ex is HttpRequestException { StatusCode: not null } or ActionNotAttemptedException;
            if (!definite) _state[step] = StepState.Unknown;
            return step switch
            {
                OnCallStep.OpenIncident => definite ? IncidentFailed : IncidentUncertain,
                OnCallStep.Rollback => definite ? RollbackFailed : RollbackUncertain,
                _ => definite
                    ? $"Sorry, I couldn't place the call to {FirstName(_author!.AuthorName)}."
                    : $"Sorry, I couldn't confirm whether the call to {FirstName(_author!.AuthorName)} went out, so I won't try again on this call.",
            };
        }
    }

    private HashSet<string> EchoWords(OnCallStep step) => step switch
    {
        OnCallStep.OpenIncident => ["open", "create", "an", "incident", "work", "item", "it"],
        OnCallStep.Rollback => ["roll", "back", "rollback", "start", "it", "the", "pipeline"],
        _ => ["call", "ring", "them", "him", "her", "connect", "us", FirstName(_author?.AuthorName).ToLowerInvariant()],
    };

    private OnCallStep? AskedFor(string said)
    {
        if (SpokenConfirmation.AsksToOpenIncident(said)) return OnCallStep.OpenIncident;
        var lower = said.ToLowerInvariant();
        if (RollbackPattern().IsMatch(lower)) return OnCallStep.Rollback;
        if (CallSomeonePattern().Match(lower) is { Success: true } call)
        {
            var who = call.Groups["who"].Value;
            if (ContributorWords().IsMatch(who)) return OnCallStep.CallAuthor;
            if (_author is not null && Regex.IsMatch(who, $@"\b{Regex.Escape(FirstName(_author.AuthorName).ToLowerInvariant())}\b"))
                return OnCallStep.CallAuthor;
        }
        return null;
    }

    private string RunLabel() =>
        string.IsNullOrWhiteSpace(_rollbackRun?.Name) ? $"{_rollbackRun?.Id}" : FailedDeployment.Clean(_rollbackRun.Name);

    internal static string FirstName(string? name)
    {
        var clean = FailedDeployment.Clean(name);
        var space = clean.IndexOf(' ');
        return space > 0 ? clean[..space] : clean;
    }

    [GeneratedRegex(@"\b(roll ?back|revert (the |that )?(deploy|deployment|release))\b")]
    private static partial Regex RollbackPattern();

    [GeneratedRegex(@"\b(call|ring|phone|bring in|loop in|get)\b(?<who>.{0,40})")]
    private static partial Regex CallSomeonePattern();

    [GeneratedRegex(@"\b(author|authors|owner|whoever (wrote|merged))\b")]
    private static partial Regex ContributorWords();
}
