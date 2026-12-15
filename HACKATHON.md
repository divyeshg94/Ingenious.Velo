# Velo On-Call: Twilio Voice AI Hackathon entry

Velo's entry for the Twilio Voice AI Hackathon (Track 1). Each milestone lands on `master` as its
own pull request; everything stays off until `Voice:Enabled` is `true`.

The architecture diagram, the failed-deploy call flow and where each safety line is enforced are in
[docs/architecture/velo-on-call.md](docs/architecture/velo-on-call.md).

## The idea

A failed production deploy at 3 AM shouldn't mean opening five tabs. Velo On-Call is a voice
agent built on Velo's DORA engine:

- **Call in** and ask how the team is doing. Velo answers with live DORA metrics for the project.
- **Get called** when a deployment fails. Velo says which pull requests changed since the last
  good deploy, opens an incident work item, and starts the team's rollback pipeline, each only
  after a spoken "yes".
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
  "PublicLineMaxCallsPerDay": 50,                  // inbound calls per UTC day on an AllowAnyCaller line; 0 = no cap
  "Speech": {                                      // how Twilio hears the caller (these are the defaults)
    "TranscriptionProvider": "Deepgram",
    "SpeechModel": "flux",                         // Deepgram only: decides when the caller has finished; "" for the default
    "IgnoreBackchannel": true,                     // "uh-huh" and "okay" don't cut Velo off
    // "EndOfTurnThreshold": 0.7,                  // 0.5-0.9, Flux only: lower answers sooner, may talk over a pause
    // "InterruptSensitivity": "medium"            // high (Twilio default), medium or low
  },
  "JudgePage": {                                   // the page at /voice/try
    "PhoneNumber": "+1XXXXXXXXXX",                 // must be a line with AllowAnyCaller, or the page is a 404
    "RepoUrl": "https://github.com/divyeshg94/Ingenious.Velo",
    "VideoUrl": "https://..."                       // only https links are shown
  },
  "Lines": [
    {
      "PhoneNumber": "+1XXXXXXXXXX", "OrgId": "<org id>", "ProjectId": "<project id>",
      "AllowedCallers": [ "+1YYYYYYYYYY" ],         // only these numbers get project data
      "Pin": "<from Key Vault>",                    // required unless AllowAnyCaller is true
      "OnCallNumber": "+1YYYYYYYYYY",               // called when a deploy fails; must be in AllowedCallers
      "AdoWorkItemToken": "<from Key Vault>",       // org-scoped PAT with Work Items (Read & write) only
      "IncidentWorkItemType": "Bug",                // "Issue" for Basic-process projects
      "AdoPipelineToken": "<from Key Vault>",       // org-scoped PAT with Build (Read & execute) and Code (Read)
      "RollbackPipelineId": 17,                     // the pipeline Velo starts on a spoken yes to roll back
      "RollbackPipelineName": "Rollback Prod",      // optional; said out loud in the question
      "Contacts": [                                 // PR authors Velo may call in, by Azure DevOps sign-in
        { "AdoUser": "dana@contoso.com", "PhoneNumber": "+1ZZZZZZZZZZ" }
      ]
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

Create both PATs in the line's organization only, never "All accessible organizations": Azure DevOps
stops accepting global PATs on January 27, 2027, while judging runs to February 16. A new PAT expires
after 30 days unless you pick a custom date, so set one after February 16.

Point the Twilio number's voice webhook (HTTP POST) at `https://<api-host>/api/voice/twiml`.
Calls to PR authors fetch their TwiML from `/api/voice/author-twiml` and `/api/voice/author-connect`
themselves, so those need no Twilio console setting.

## Interruptions and response time

Velo streams each answer to Twilio a token at a time, so speech starts with the first words.
When the caller talks over Velo, Twilio stops playback and reports what was heard; Velo cancels the
rest of the answer and keeps only the heard part in the conversation, so the model never assumes
the caller heard something they cut off.

On top of that:

- **Turn detection:** Deepgram's Flux model decides when the caller has finished speaking, rather
  than waiting out a fixed silence. Twilio's changelog quotes Deepgram at 200 to 600 ms faster
  replies and about 30% fewer false interruptions.
- **Backchannel:** "yeah", "uh-huh" and "okay" no longer cut Velo off mid-answer.
- **Warm start:** when a call connects, Velo signs in to Foundry while the greeting plays, so the
  first question doesn't wait for a managed identity token. Nothing about the project is loaded
  for this, so it also runs before the PIN check.
- **No dead air on actions:** after a spoken yes, Velo says "One moment." before it calls Azure DevOps
  or places the author call.
- **Measured:** each answer logs `VOICE: call ... first words after N ms` (from the caller's last word
  to Velo's first), and each call ends with the median and slowest, so the numbers in the demo come
  from real calls.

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

## Rollback and calling in the PR author

After the incident question, Velo asks up to two more, each read by the same plain word matching:

1. **Rollback**, when the line has `RollbackPipelineId` and `AdoPipelineToken`: "Should I start the
   Rollback Prod pipeline in Azure DevOps to roll back?" A clear yes queues one run of that pipeline.
   What it rolls back is whatever the team's pipeline does, and any approvals or checks on its
   environments still apply in Azure DevOps. Velo never approves anything itself.
2. **The PR author**, when a PR's author (looked up live from Azure DevOps with `AdoPipelineToken`)
   is in the line's `Contacts` and isn't the on-call engineer: "Pull request 112 was written by
   Dana Lee. Should I call Dana and offer to connect them to you?" A clear yes calls Dana from the
   line's number. Dana hears a short brief about their PR and can press 1 to be connected to the
   on-call engineer; any other key or silence ends the call. The author never gets the
   question-and-answer agent or any other project data.

The engineer can also ask for either at any time ("roll back first", "call the author", "get Dana
on the phone"); Velo answers with that step's yes-or-no question and runs nothing until the yes.
A refusal from Azure DevOps or Twilio is reported as "nothing happened". A timeout is reported as
"couldn't confirm", and Velo won't try that step again on the same call.

Limits for now: the call-to-incident and author-call maps are kept in memory, so the API must run
as a single instance (or move them to a shared store). A Twilio trial account can only call
verified numbers, so every on-call and contact number must be verified in the Twilio console until
the account is upgraded.

## Running it on the velo App Service

The demo runs on the existing `velo` App Service, so it needs no new Azure resources.
`infra/voice/configure-velo-app.sh` sets it up:

1. In the Foundry project the app already uses (or a new one), deploy a fast chat model that doesn't
   reason before it answers, such as `gpt-4.1-mini` as Global Standard. `FoundryEndpoint` is the
   project endpoint from the project's home page and `DeploymentName` is the deployment's name.
   The app's managed identity needs the **Foundry User** role (formerly Azure AI User) on that project
   or its resource; the setup script grants only Key Vault access.
2. Copy `infra/voice/voice.settings.example.json` to `infra/voice/voice.settings.json` (git-ignored) and
   fill it in. It's the `Voice` section above. Write every secret as `"@kv:<secret-name>"`, never the
   value; the script refuses a file with a raw secret or a leftover `<placeholder>`.
3. Run it against an existing Key Vault:

   ```bash
   RESOURCE_GROUP=<rg> KEY_VAULT_NAME=<vault> ./infra/voice/configure-velo-app.sh
   ```

   It turns on WebSockets (ConversationRelay needs them) and Always On, gives the app a system-assigned
   identity with read access to the vault's secrets, asks for any secret not yet in the vault (typed
   without echo, never put on a command line), and saves the settings as `Voice__*` app settings with
   secrets as Key Vault references. It only adds or updates settings and lists any older `Voice__`
   settings it left alone. Saving app settings restarts the app, so run it at a quiet time. It ends
   by calling the voice endpoint and the judge page, and exits with an error if either doesn't answer.
4. Point each Twilio number's voice webhook at `https://<api-host>/api/voice/twiml`.

The script warns if the plan runs more than one instance; call state is kept in memory, so voice
needs one. Voice replies use the app's identity (or the configured client secret) against
`FoundryEndpoint`, the same way Velo's agent does.

## The judges' line and test page

Judges try Velo On-Call by calling a public demo line: a line with `AllowAnyCaller` that points at the
demo organization in `demo/ado/` and nothing else. `demo/ado/README.md` explains how to set that
organization up and how to break its deploy on purpose for the video.

`/voice/try` is the page judges get: the demo number, things to ask, and how the failed-deploy call
works on a real team's line. It's a 404 unless `Voice:JudgePage:PhoneNumber` belongs to an
`AllowAnyCaller` line, so it can never publish a number that guards real data.

Because anyone can call that line, it takes at most `PublicLineMaxCallsPerDay` calls per UTC day
(on top of `MaxPromptsPerCall` per call). Like the other call state, the count is kept in memory and
resets when the API restarts. Calls Velo places itself aren't counted.

The demo line answers questions only. The failed-deploy call goes to the line's `OnCallNumber`, so
judges see it in the demo video rather than on their own phones.

## Tests

```bash
dotnet test Velo.sln
```

Unit tests cover each piece on its own. `tests/Velo.Api.IntegrationTests/CallJourneyIntegrationTests.cs`
walks whole calls through the real API host, signed webhooks and the ConversationRelay WebSocket, with
Twilio, the model and Azure DevOps replaced by stand-ins:

- a judge dials the number on `/voice/try` and gets an answer with no PIN;
- someone enters a wrong PIN three times and is hung up on before any project data is loaded;
- a caller cuts Velo off mid-answer, and Velo stops and answers the new question;
- the on-call engineer says no to every step, and nothing is written to Azure DevOps and nobody else is called.

`OnCallIntegrationTests.cs` walks the yes path, from a failed deploy to the PR author pressing 1.

## Milestones

| Dates | Milestone |
|---|---|
| Dec 6-7 | CFR Elite threshold fix (separate PR to master) |
| Dec 7-13 | Inbound call answers with live DORA metrics |
| Dec 7-8 (done early) | Failed deploy triggers an outbound call that names the PRs and opens an incident on a spoken yes |
| Dec 8-9 (done early) | Spoken-yes rollback (starts the team's rollback pipeline) and calling in the PR author |
| Dec 12 (done early) | Interruptions and latency: Flux turn detection, backchannel filter, warm start, first-word timing |
| Dec 9-10 (done early) | Demo ADO org kit, judge test page, daily cap on the public line |
| Dec 11 (done early) | Setup script for the existing velo App Service, secrets in Key Vault |
| Dec 13 (done early) | Call journey tests, README, architecture diagram |
| Jan 18-24 | Demo video and submission |

## Deliberately left out

- SMS (US A2P 10DLC registration isn't practical in the hackathon window).
- Any write to Azure DevOps without a spoken human confirmation.
