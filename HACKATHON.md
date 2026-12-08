# Velo On-Call: Twilio Voice AI Hackathon entry

Velo's entry for the Twilio Voice AI Hackathon (Track 1). Each milestone lands on `master` as its
own pull request; everything stays off until `Voice:Enabled` is `true`.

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
  "TwilioAccountSid": "AC...",                     // needed only to place on-call calls
  "OnCallCooldownMinutes": 15,                     // at most one on-call call per line in this window
  "Lines": [
    {
      "PhoneNumber": "+1XXXXXXXXXX", "OrgId": "<org id>", "ProjectId": "<project id>",
      "AllowedCallers": [ "+1YYYYYYYYYY" ],         // only these numbers get project data
      "Pin": "<from Key Vault>",                    // required unless AllowAnyCaller is true
      "OnCallNumber": "+1YYYYYYYYYY",               // called when a deploy fails; must be in AllowedCallers
      "AdoWorkItemToken": "<from Key Vault>",       // PAT with Work Items (Read & write) only
      "IncidentWorkItemType": "Bug"                 // "Issue" for Basic-process projects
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

## Failed-deploy call

1. Azure DevOps posts `build.complete` to Velo's existing webhook. If the run is a deployment
   (`DeploymentDetector`) and its result is `failed`, Velo looks up the pipeline's last good deploy
   and the pull requests completed between it and the failure.
2. If a line for that org and project has an `OnCallNumber`, Velo asks Twilio's REST API to call it
   from the line's number. A second failure on the same line within `OnCallCooldownMinutes` doesn't
   ring again.
3. When the engineer answers, the call runs through the same TwiML and ConversationRelay path as an
   inbound call: same signature checks, same allowed-callers list, same PIN. Nothing about the
   failure is said before the PIN matches.
4. Velo says which deployment failed, who started it and which PRs went in since the last good
   deploy, then asks: "Should I open an incident work item for this? Please say yes or no."
5. Only a clear spoken yes opens the work item (tagged `velo-oncall`). The answer is read by plain
   word matching, not by the model; a mixed or unclear answer gets the question once more and is
   then treated as a question, with nothing opened. Saying "open an incident" later asks again.

Limits for now: the call-to-incident map is kept in memory, so the API must run as a single
instance (or move it to a shared store); PR authors aren't stored yet, so the call names PRs by
number and title.

## Milestones

| Dates | Milestone |
|---|---|
| Dec 6-7 | CFR Elite threshold fix (separate PR to master) |
| Dec 7-13 | Inbound call answers with live DORA metrics |
| Dec 7-8 (done early) | Failed deploy triggers an outbound call that names the PRs and opens an incident on a spoken yes |
| Dec 21-Jan 3 | Interruptions, latency, spoken-yes rollback approval, calling in the PR author |
| Jan 4-10 | Demo ADO org, judge test page, Azure environment from the existing Bicep |
| Jan 11-17 | Tests, README, architecture diagram |
| Jan 18-24 | Demo video and submission |

## Deliberately left out

- SMS (US A2P 10DLC registration isn't practical in the hackathon window).
- Any write to Azure DevOps without a spoken human confirmation.
