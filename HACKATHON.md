# Velo On-Call: Twilio Voice AI Hackathon entry

This branch (`hackathon/twilio-voice`) holds Velo's entry for the Twilio Voice AI Hackathon
(Track 1). It merges to `master` only after judging, and only on the maintainer's approval.

## The idea

A failed production deploy at 3 AM shouldn't mean opening five tabs. Velo On-Call is a voice
agent built on Velo's DORA engine:

- **Call in** and ask how the team is doing. Velo answers with live DORA metrics for the project.
- **Get called** when a deployment fails. Velo says which pull requests changed since the last
  good deploy, opens an incident work item, and approves a gated rollback stage, but only after
  a spoken "yes".
- **Bring in the PR author** by placing a call to them with the context already summarised.

## How it fits into Velo

| Piece | Where |
|---|---|
| Twilio webhook, TwiML and ConversationRelay WebSocket | `src/Velo.Voice` (new library, mapped into `Velo.Api`) |
| Twilio signature validation | `Velo.Voice/TwilioRequestValidator.cs` |
| Streaming voice replies (Microsoft Foundry, Microsoft.Extensions.AI) | `Velo.Voice/FoundryVoiceReplyGenerator.cs` |
| DORA, pipeline and PR context | existing `IAgentDataProvider` / `DoraComputeService` |
| Failed-deploy trigger | existing `WebhookController` + `DeploymentDetector` |

Voice is off unless `Voice:Enabled` is `true`, so the existing API behaves exactly as before.

## Configuration

```jsonc
"Voice": {
  "Enabled": true,
  "PublicBaseUrl": "https://<api-host>",          // must match what Twilio calls
  "TwilioAuthToken": "<from Key Vault>",           // used to validate X-Twilio-Signature
  "FoundryEndpoint": "https://<resource>.services.ai.azure.com/api/projects/<project>",
  "DeploymentName": "<fast chat model deployment>",
  "MaxPromptsPerCall": 40,                         // caps model spend per call
  "MaxPinAttempts": 3,                             // wrong PINs before Velo hangs up
  "Lines": [
    {
      "PhoneNumber": "+1XXXXXXXXXX", "OrgId": "<org id>", "ProjectId": "<project id>",
      "AllowedCallers": [ "+1YYYYYYYYYY" ],         // only these numbers get project data
      "Pin": "<from Key Vault>"                     // required unless AllowAnyCaller is true
      // "AllowAnyCaller": true                      // ONLY for a line pointing at public demo data
    }
  ]
}
```

Inbound calls are matched on the number dialled; calls Velo places are matched on the number
they come from. Callers not on `AllowedCallers` are turned away before any data is loaded.
Caller ID can be spoofed, so every line that points at real project data also needs a `Pin`.
The caller types it on the keypad (then #) or says it, and Velo loads nothing until it matches.
Three wrong tries end the call. A line with neither `Pin` nor `AllowAnyCaller` is refused outright.

Point the Twilio number's voice webhook (HTTP POST) at `https://<api-host>/api/voice/twiml`.

## Milestones

| Dates | Milestone |
|---|---|
| Dec 6-7 | CFR Elite threshold fix (separate PR to master), this branch |
| Dec 7-13 | Inbound call answers with live DORA metrics |
| Dec 14-20 | Failed deploy triggers an outbound call that names the PRs and opens an incident |
| Dec 21-Jan 3 | Interruptions, latency, spoken-yes rollback approval, calling in the PR author |
| Jan 4-10 | Demo ADO org, judge test page, Azure environment from the existing Bicep |
| Jan 11-17 | Tests, README, architecture diagram |
| Jan 18-24 | Demo video and submission |

## Deliberately left out

- SMS (US A2P 10DLC registration isn't practical in the hackathon window).
- Any write to Azure DevOps without a spoken human confirmation.
