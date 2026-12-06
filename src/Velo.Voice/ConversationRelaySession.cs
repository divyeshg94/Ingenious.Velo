using System.Text;
using Microsoft.Extensions.Logging;
using Velo.Agent;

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
    IAgentDataProvider data,
    IVoiceTenantScope tenantScope,
    ILogger<ConversationRelaySession> logger)
{
    internal const string NotConfiguredMessage = "Sorry, this number isn't set up for Velo yet. Goodbye.";
    internal const string DataUnavailableMessage = "Sorry, I can't reach your project data right now. Please try again in a few minutes.";
    internal const string ErrorFallback = "Sorry, I couldn't get that answer just now. Please try asking again.";
    private const int MaxHistoryTurns = 20;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly List<VoiceTurn> _history = [];
    private readonly StringBuilder _pendingPrompt = new();

    private VoiceCallContext? _call;
    private CancellationTokenSource? _replyCts;
    private Task? _replyTask;
    private string? _heardBeforeInterrupt;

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

            case PromptMessage prompt when _call is not null:
                _pendingPrompt.Append(prompt.VoicePrompt);
                if (!prompt.Last) return true;

                var said = _pendingPrompt.ToString().Trim();
                _pendingPrompt.Clear();
                if (said.Length == 0) return true;

                await CancelReplyAsync();
                _history.Add(new VoiceTurn(VoiceSpeaker.Caller, said));
                TrimHistory();
                StartReply(_call, ct);
                return true;

            case InterruptMessage interrupt:
                _heardBeforeInterrupt = interrupt.UtteranceUntilInterrupt;
                await CancelReplyAsync();
                return true;

            case ErrorMessage error:
                logger.LogWarning("VOICE: ConversationRelay reported an error: {Description}", error.Description);
                return true;

            default:
                return true;
        }
    }

    private async Task<bool> StartCallAsync(SetupMessage setup, CancellationToken ct)
    {
        // Inbound calls arrive on our number (To); outbound calls we place come from it (From).
        var line = options.FindLine(setup.To) ?? options.FindLine(setup.From);
        if (line is null)
        {
            logger.LogWarning("VOICE: call {CallSid} reached a number with no Velo line configured", setup.CallSid);
            await SendAsync(RelayOutbound.Text(NotConfiguredMessage, last: true), ct);
            await SendAsync(RelayOutbound.End(), ct);
            return false;
        }

        string dora, pipelines, prs;
        try
        {
            await tenantScope.EnterAsync(line.OrgId, ct);

            // Preload while the welcome greeting plays, so the first answer needs no database round trip.
            dora = await data.GetDoraContextAsync(line.OrgId, line.ProjectId, ct);
            pipelines = await data.GetPipelineContextAsync(line.OrgId, line.ProjectId, ct);
            prs = await data.GetPrContextAsync(line.OrgId, line.ProjectId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave the caller in dead air: say so and hang up.
            logger.LogError(ex, "VOICE: could not load project data for call {CallSid}", setup.CallSid);
            await SendAsync(RelayOutbound.Text(DataUnavailableMessage, last: true), ct);
            await SendAsync(RelayOutbound.End(), ct);
            return false;
        }

        _call = new VoiceCallContext(setup.CallSid, line.OrgId, line.ProjectId,
            $"""
            ## DORA Metrics
            {dora}

            ## Recent Pipeline Runs
            {pipelines}

            ## Pull Request Insights
            {prs}
            """);

        logger.LogInformation("VOICE: call {CallSid} connected ({Direction})", setup.CallSid, setup.Direction ?? "unknown");
        return true;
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
            logger.LogError(ex, "VOICE: reply failed on call {CallSid}", call.CallSid);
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
