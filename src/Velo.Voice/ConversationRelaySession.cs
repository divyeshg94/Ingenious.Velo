using System.Text;
using Microsoft.Extensions.Logging;
using Velo.Voice.OnCall;

namespace Velo.Voice;

/// <summary>
/// Runs one phone call over a ConversationRelay WebSocket.
///
/// Twilio does speech-to-text and text-to-speech; this class receives the caller's words as
/// "prompt" messages and streams Velo's answer back as "text" tokens so speech starts as soon as
/// the first words are ready. When the caller talks over Velo, Twilio sends "interrupt": the
/// in-flight reply is cancelled and only the part the caller actually heard is kept in history.
/// </summary>
public sealed class ConversationRelaySession(
    IRelayTransport transport,
    VoiceOptions options,
    IVoiceReplyGenerator replies,
    IVoiceContextLoader contextLoader,
    IOnCallIncidentStore incidents,
    IIncidentWorkItemCreator workItems,
    ILogger<ConversationRelaySession> logger)
{
    internal const string NotConfiguredMessage = "Sorry, this number isn't set up for Velo yet. Goodbye.";
    internal const string NotAuthorizedMessage = "Sorry, this phone number isn't allowed to use this Velo line. Goodbye.";
    internal const string DataUnavailableMessage = "Sorry, I can't reach your project data right now. Please try again in a few minutes.";
    internal const string ErrorFallback = "Sorry, I couldn't get that answer just now. Please try asking again.";
    internal const string PromptLimitMessage = "We've covered a lot on this call. Call back any time for more. Goodbye.";
    internal const string PinAcceptedMessage = "Thanks, you're in. What would you like to know?";
    internal const string PinRetryMessage = "That PIN didn't match. Please try again, then press pound.";
    internal const string PinPromptMessage = "Please enter your PIN on the keypad, then press pound.";
    internal const string PinFailedMessage = "That PIN didn't match. Goodbye.";
    internal const string PinAcceptedShort = "Thanks, you're in.";
    internal const string IncidentReaskMessage = "Sorry, I didn't catch that. " + FailedDeployment.IncidentQuestion;
    internal const string IncidentDeclinedMessage = "Okay, I won't open one. What else would you like to know?";
    internal const string IncidentNoTokenMessage =
        "I can't open work items from this line yet, so nothing was opened. You'll need to open it in Azure DevOps.";
    internal const string IncidentFailedMessage =
        "Sorry, Azure DevOps didn't accept the work item, so nothing was opened. Please open it in Azure DevOps.";
    internal const string IncidentUncertainMessage =
        "Sorry, I couldn't confirm whether Azure DevOps opened the work item. Please check Azure DevOps before you open one yourself.";
    internal const string IncidentStillUncertainMessage =
        "I couldn't confirm the earlier attempt, so I won't try again on this call. Please check Azure DevOps first.";
    private static readonly TimeSpan WorkItemTimeout = TimeSpan.FromSeconds(15);
    private const int MaxPinDigits = 16;
    private const int MaxHistoryTurns = 20;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly List<VoiceTurn> _history = [];
    private readonly StringBuilder _pendingPrompt = new();

    private VoiceCallContext? _call;
    private CancellationTokenSource? _replyCts;
    private Task? _replyTask;
    private string? _heardBeforeInterrupt;
    private int _promptCount;

    private VoiceLine? _line;
    private string? _callSid;
    private bool _awaitingPin;
    private int _pinAttempts;
    private readonly StringBuilder _pinDigits = new();

    // On-call calls only: the failed deploy this call is about, and the spoken-yes gate for the incident.
    private FailedDeployment? _incident;
    private int? _workItemId;
    private bool _awaitingIncidentAnswer;
    private bool _incidentReasked;
    private bool _incidentOutcomeUnknown;
    private string _basePreloaded = string.Empty;

    /// <summary>Conversation so far (exposed for tests and for the post-call summary).</summary>
    public IReadOnlyList<VoiceTurn> History => _history;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await transport.ReceiveAsync(ct);
                if (raw is null) break;

                RelayInbound message;
                try { message = RelayInbound.Parse(raw); }
                catch (System.Text.Json.JsonException)
                {
                    logger.LogWarning("VOICE: ignored a malformed ConversationRelay message");
                    continue;
                }

                if (!await HandleAsync(message, ct)) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Call ended by the host.
        }
        finally
        {
            await CancelReplyAsync();
        }
    }

    /// <returns>false when the session should end.</returns>
    private async Task<bool> HandleAsync(RelayInbound message, CancellationToken ct)
    {
        switch (message)
        {
            case SetupMessage setup:
                return await StartCallAsync(setup, ct);

            case DtmfMessage dtmf when _awaitingPin:
                if (dtmf.Digit == "#")
                {
                    var typed = _pinDigits.ToString();
                    _pinDigits.Clear();
                    return await CheckPinAsync(typed, ct);
                }
                if (dtmf.Digit == "*") _pinDigits.Clear();
                else if (dtmf.Digit.Length == 1 && char.IsAsciiDigit(dtmf.Digit[0]) && _pinDigits.Length < MaxPinDigits)
                    _pinDigits.Append(dtmf.Digit);
                return true;

            case PromptMessage spokenPin when _awaitingPin:
                _pendingPrompt.Append(spokenPin.VoicePrompt);
                if (!spokenPin.Last) return true;

                var spokenDigits = SpokenDigits.Extract(_pendingPrompt.ToString());
                _pendingPrompt.Clear();
                if (spokenDigits.Length == 0)
                {
                    await SendAsync(RelayOutbound.Text(PinPromptMessage, last: true), ct);
                    return true;
                }
                return await CheckPinAsync(spokenDigits, ct);

            case PromptMessage prompt when _call is not null:
                _pendingPrompt.Append(prompt.VoicePrompt);
                if (!prompt.Last) return true;

                var said = _pendingPrompt.ToString().Trim();
                _pendingPrompt.Clear();
                if (said.Length == 0) return true;

                await CancelReplyAsync();

                if (++_promptCount > options.MaxPromptsPerCall)
                {
                    logger.LogInformation("VOICE: call {CallSid} reached the per-call question limit", VoiceLog.Safe(_call.CallSid));
                    await EndCallAsync(PromptLimitMessage, ct);
                    return false;
                }

                _history.Add(new VoiceTurn(VoiceSpeaker.Caller, said));
                TrimHistory();
                if (_incident is not null && await HandleIncidentTurnAsync(said, ct)) return true;
                StartReply(_call, ct);
                return true;

            case InterruptMessage interrupt:
                _heardBeforeInterrupt = interrupt.UtteranceUntilInterrupt;
                await CancelReplyAsync();
                // The model may have finished before the caller cut in while Twilio was still speaking:
                // trim the stored answer to what was actually heard either way.
                ReconcileLastVeloTurn(interrupt.UtteranceUntilInterrupt);
                return true;

            case ErrorMessage error:
                logger.LogWarning("VOICE: ConversationRelay reported an error: {Description}", VoiceLog.Safe(error.Description));
                return true;

            default:
                return true;
        }
    }

    private async Task<bool> StartCallAsync(SetupMessage setup, CancellationToken ct)
    {
        var resolution = options.ResolveLine(setup.Direction, setup.From, setup.To);
        if (resolution.Status != LineStatus.Allowed)
        {
            logger.LogWarning("VOICE: call {CallSid} refused ({Status})", VoiceLog.Safe(setup.CallSid), resolution.Status);
            await EndCallAsync(
                resolution.Status == LineStatus.CallerNotAllowed ? NotAuthorizedMessage : NotConfiguredMessage, ct);
            return false;
        }

        _line = resolution.Line!;
        _callSid = setup.CallSid;
        _incident = FindIncident(setup, _line);
        logger.LogInformation("VOICE: call {CallSid} connected ({Direction})",
            VoiceLog.Safe(setup.CallSid), VoiceLog.Safe(setup.Direction));

        if (_line.RequiresPin)
        {
            // Nothing about the project is loaded or said until the PIN checks out.
            _awaitingPin = true;
            return true;
        }

        // Loaded while the welcome greeting plays, so the first answer needs no database round trip.
        if (!await LoadProjectAsync(ct)) return false;
        if (_incident is not null) await AskAboutIncidentAsync(_incident.SpokenBrief(), ct);
        return true;
    }

    /// <summary>An outbound call Velo placed about a failed deploy, if this is one. Never trusted from the call itself.</summary>
    private FailedDeployment? FindIncident(SetupMessage setup, VoiceLine line)
    {
        if (setup.Direction?.StartsWith("outbound", StringComparison.OrdinalIgnoreCase) != true) return null;
        var incident = incidents.Find(setup.CallSid);
        if (incident is null) return null;

        // The incident must belong to the project this line speaks for.
        return string.Equals(incident.OrgId, line.OrgId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(incident.ProjectId, line.ProjectId, StringComparison.OrdinalIgnoreCase)
            ? incident
            : null;
    }

    /// <returns>true when the turn was handled here and needs no model reply.</returns>
    private async Task<bool> HandleIncidentTurnAsync(string said, CancellationToken ct)
    {
        if (_awaitingIncidentAnswer)
        {
            switch (SpokenConfirmation.Classify(said))
            {
                case ConfirmationAnswer.Yes:
                    _awaitingIncidentAnswer = false;
                    await OpenIncidentAsync(ct);
                    return true;
                case ConfirmationAnswer.No:
                    _awaitingIncidentAnswer = false;
                    logger.LogInformation("VOICE ONCALL: call {CallSid} declined the incident", VoiceLog.Safe(_callSid));
                    await SayAsync(IncidentDeclinedMessage, ct);
                    return true;
                default:
                    if (!_incidentReasked)
                    {
                        _incidentReasked = true;
                        await SayAsync(IncidentReaskMessage, ct);
                        return true;
                    }
                    // Still unclear: treat it as a question. Nothing is opened without a later, explicit yes.
                    _awaitingIncidentAnswer = false;
                    return false;
            }
        }

        if (!SpokenConfirmation.AsksToOpenIncident(said)) return false;

        if (_workItemId is not null)
        {
            await SayAsync($"I already opened it as work item {_workItemId}.", ct);
            return true;
        }

        if (_incidentOutcomeUnknown)
        {
            await SayAsync(IncidentStillUncertainMessage, ct);
            return true;
        }

        // Even a direct request gets the question back, so a write always follows a clear yes to a clear question.
        await AskAboutIncidentAsync(FailedDeployment.IncidentQuestion, ct);
        return true;
    }

    private async Task AskAboutIncidentAsync(string question, CancellationToken ct)
    {
        _awaitingIncidentAnswer = true;
        _incidentReasked = false;
        await SayAsync(question, ct);
    }

    private async Task OpenIncidentAsync(CancellationToken ct)
    {
        var line = _line!;
        if (string.IsNullOrWhiteSpace(line.AdoWorkItemToken))
        {
            await SayAsync(IncidentNoTokenMessage, ct);
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(WorkItemTimeout);
            _workItemId = await workItems.CreateAsync(line, _incident!, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "VOICE ONCALL: could not open the incident work item for call {CallSid}", VoiceLog.Safe(_callSid));
            // Only a definite refusal from Azure DevOps means nothing was created. A timeout or an
            // unreadable response may have created it, so say the result is unknown and never retry it.
            if (ex is HttpRequestException { StatusCode: not null })
            {
                await SayAsync(IncidentFailedMessage, ct);
            }
            else
            {
                _incidentOutcomeUnknown = true;
                _call = _call! with { PreloadedContext = BuildContext(_basePreloaded) };
                await SayAsync(IncidentUncertainMessage, ct);
            }
            return;
        }

        logger.LogInformation("VOICE ONCALL: call {CallSid} opened work item {WorkItemId} after a spoken yes",
            VoiceLog.Safe(_callSid), _workItemId);
        _call = _call! with { PreloadedContext = BuildContext(_basePreloaded) };
        await SayAsync($"Done. I opened work item {_workItemId} for this failure. What else would you like to know?", ct);
    }

    private string BuildContext(string preloaded) =>
        _incident is null ? preloaded : preloaded + "\n\n" + _incident.ContextBlock(_workItemId, _incidentOutcomeUnknown);

    /// <summary>Speaks a fixed line and records it, so the model knows what the caller heard.</summary>
    private async Task SayAsync(string text, CancellationToken ct)
    {
        await SendAsync(RelayOutbound.Text(text, last: true), ct);
        AddVeloTurn(text);
    }

    private async Task<bool> CheckPinAsync(string entered, CancellationToken ct)
    {
        if (_line!.PinMatches(entered))
        {
            _awaitingPin = false;
            logger.LogInformation("VOICE: call {CallSid} passed the PIN check", VoiceLog.Safe(_callSid));
            if (!await LoadProjectAsync(ct)) return false;
            if (_incident is not null)
                await AskAboutIncidentAsync($"{PinAcceptedShort} {_incident.SpokenBrief()}", ct);
            else
                await SendAsync(RelayOutbound.Text(PinAcceptedMessage, last: true), ct);
            return true;
        }

        _pinAttempts++;
        logger.LogWarning("VOICE: call {CallSid} entered a wrong PIN (attempt {Attempt})", VoiceLog.Safe(_callSid), _pinAttempts);
        if (_pinAttempts >= options.MaxPinAttempts)
        {
            await EndCallAsync(PinFailedMessage, ct);
            return false;
        }

        await SendAsync(RelayOutbound.Text(PinRetryMessage, last: true), ct);
        return true;
    }

    private async Task<bool> LoadProjectAsync(CancellationToken ct)
    {
        var line = _line!;
        string preloaded;
        try
        {
            preloaded = await contextLoader.LoadAsync(line, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave the caller in dead air: say so and hang up.
            logger.LogError(ex, "VOICE: could not load project data for call {CallSid}", VoiceLog.Safe(_callSid));
            await EndCallAsync(DataUnavailableMessage, ct);
            return false;
        }

        _basePreloaded = preloaded;
        _call = new VoiceCallContext(_callSid ?? string.Empty, line.OrgId, line.ProjectId, BuildContext(preloaded));
        return true;
    }

    private async Task EndCallAsync(string message, CancellationToken ct)
    {
        await SendAsync(RelayOutbound.Text(message, last: true), ct);
        await SendAsync(RelayOutbound.End(), ct);
    }

    private void StartReply(VoiceCallContext call, CancellationToken sessionCt)
    {
        _heardBeforeInterrupt = null;
        _replyCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        var replyCt = _replyCts.Token;
        var snapshot = _history.ToList();
        _replyTask = Task.Run(() => StreamReplyAsync(call, snapshot, replyCt), CancellationToken.None);
    }

    private async Task StreamReplyAsync(VoiceCallContext call, IReadOnlyList<VoiceTurn> snapshot, CancellationToken ct)
    {
        var spoken = new StringBuilder();
        try
        {
            await foreach (var token in replies.StreamReplyAsync(call, snapshot, ct).WithCancellation(ct))
            {
                if (string.IsNullOrEmpty(token)) continue;
                spoken.Append(token);
                await SendAsync(RelayOutbound.Text(token, last: false), ct);
            }

            await SendAsync(RelayOutbound.Text(string.Empty, last: true), ct);
            AddVeloTurn(spoken.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Interrupted or superseded: keep only what the caller actually heard.
            AddVeloTurn(_heardBeforeInterrupt ?? spoken.ToString());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "VOICE: reply failed on call {CallSid}", VoiceLog.Safe(call.CallSid));
            try
            {
                await SendAsync(RelayOutbound.Text(ErrorFallback, last: true), CancellationToken.None);
                AddVeloTurn(ErrorFallback);
            }
            catch (Exception sendEx)
            {
                logger.LogWarning(sendEx, "VOICE: could not send the fallback reply");
            }
        }
    }

    private void AddVeloTurn(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            _history.Add(new VoiceTurn(VoiceSpeaker.Velo, text.Trim()));
    }

    private void ReconcileLastVeloTurn(string heard)
    {
        if (_history.Count == 0 || _history[^1].Speaker != VoiceSpeaker.Velo) return;

        if (string.IsNullOrWhiteSpace(heard))
            _history.RemoveAt(_history.Count - 1);
        else
            _history[^1] = new VoiceTurn(VoiceSpeaker.Velo, heard.Trim());
    }

    private async Task CancelReplyAsync()
    {
        if (_replyTask is null) return;

        _replyCts?.Cancel();
        try { await _replyTask; }
        catch (Exception ex) { logger.LogDebug(ex, "VOICE: reply task ended with an exception"); }

        _replyCts?.Dispose();
        _replyCts = null;
        _replyTask = null;
    }

    private void TrimHistory()
    {
        if (_history.Count > MaxHistoryTurns)
            _history.RemoveRange(0, _history.Count - MaxHistoryTurns);
    }

    private async Task SendAsync(string message, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await transport.SendAsync(message, ct); }
        finally { _sendLock.Release(); }
    }
}
