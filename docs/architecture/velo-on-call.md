# Velo On-Call architecture

Velo On-Call is the voice side of Velo, built for the Twilio Voice AI Hackathon. It adds one library,
`src/Velo.Voice`, to the existing API; DORA metrics, the deployment detector and the Foundry setup are
the same ones the Azure DevOps extension uses. Everything stays off unless `Voice:Enabled` is `true`.

## The pieces

```mermaid
flowchart LR
    caller(["Caller's phone"])
    ado["Azure DevOps<br/>service hooks + REST"]

    subgraph twilio["Twilio"]
        number["Voice number"]
        relay["ConversationRelay<br/>Deepgram Flux speech-to-text<br/>text-to-speech"]
        rest["REST API<br/>outbound calls"]
    end

    subgraph app["velo App Service (ASP.NET Core 9)"]
        webhook["WebhookController<br/>DeploymentDetector"]
        twiml["/api/voice/twiml<br/>signature check, allowed callers,<br/>daily cap on the public line"]
        session["ConversationRelaySession<br/>PIN, barge-in, warm-up,<br/>first-word timing"]
        dialogue["OnCallDialogue<br/>spoken yes or no,<br/>read by word matching"]
        caller2["FailedDeployCaller<br/>AuthorCaller"]
        judge["/voice/try<br/>judge page"]
    end

    sql[("Azure SQL<br/>DORA metrics, RLS")]
    foundry["Microsoft Foundry<br/>chat model"]
    kv["Key Vault<br/>Twilio and ADO secrets"]

    caller <--> number
    number -->|"webhook"| twiml
    twiml -->|"TwiML: ConversationRelay"| relay
    relay <-->|"WebSocket /api/voice/relay"| session
    session -->|"project context"| sql
    session -->|"streamed answer"| foundry
    session --> dialogue
    dialogue -->|"work item, rollback run,<br/>PR author lookup"| ado
    dialogue -->|"call the PR author"| caller2
    ado -->|"build.complete"| webhook
    webhook -->|"failed deploy"| caller2
    caller2 -->|"place call"| rest
    rest --> number
    app -.->|"managed identity"| kv
```

## A failed-deploy call

```mermaid
sequenceDiagram
    autonumber
    participant ADO as Azure DevOps
    participant Velo as Velo API
    participant Twilio
    participant Eng as On-call engineer
    participant Author as PR author

    ADO->>Velo: build.complete (deploy failed)
    Velo->>Velo: last good deploy, PRs since it
    Velo->>Twilio: place call from the line's number
    Twilio->>Eng: rings
    Twilio->>Velo: POST /api/voice/twiml (signed)
    Velo-->>Twilio: ConversationRelay, greeting asks for the PIN
    Twilio->>Velo: WebSocket /api/voice/relay (signed)
    Eng->>Velo: PIN on the keypad
    Velo->>Eng: what failed, who started it, which PRs went in
    Velo->>Eng: Should I open an incident work item?
    Eng->>Velo: "Yes"
    Velo->>Eng: One moment.
    Velo->>ADO: create work item (tagged velo-oncall)
    Velo->>Eng: Should I start the rollback pipeline?
    Eng->>Velo: "Yes"
    Velo->>ADO: queue one rollback run
    Velo->>Eng: Should I call the PR author?
    Eng->>Velo: "Yes"
    Velo->>Twilio: place call to the author
    Twilio->>Author: rings, short brief
    Author->>Twilio: presses 1
    Twilio->>Eng: author is connected
```

An inbound call skips steps 1 to 4: the caller dials the line, and after the PIN (on a team's line) or
straight away (on the public demo line) they ask questions and Velo answers from live DORA metrics.

## Where the safety lines are

| Line | Enforced in |
|---|---|
| Every Twilio request is signed, webhook and WebSocket alike | `TwilioRequestValidator`, `VoiceEndpoints` |
| Only listed numbers reach a team's line, and they need its PIN before Velo says anything about the project | `VoiceEndpoints`, `ConversationRelaySession` |
| Nothing is written to Azure DevOps without a spoken yes to the question that names that step | `OnCallDialogue`, `SpokenConfirmation` |
| The yes is read by plain word matching, never by the model | `SpokenConfirmation` |
| The public demo line answers questions about the demo organization only, and takes a capped number of calls a day | `PublicLineCallLimiter`, `JudgePage` |
| A PR author gets a brief and a press-1 connect, never the question-and-answer agent | `AuthorCaller`, `VoiceEndpoints` |
| Secrets live in Key Vault and reach the app as Key Vault references | `infra/voice/configure-velo-app.sh` |

## What the tests cover

- **Unit tests** (`tests/Velo.Api.Tests/Voice`): TwiML attributes, signature checks, the PIN, barge-in
  and history trimming, first-word timing, every yes, no and unclear answer in the on-call dialogue,
  and every Azure DevOps or Twilio failure being reported as "nothing happened" or "couldn't confirm".
- **Integration tests** (`tests/Velo.Api.IntegrationTests`): the real API host, with Twilio, the model
  and Azure DevOps replaced by stand-ins. `CallJourneyIntegrationTests` walks whole calls: a judge
  dialling the number on `/voice/try`, a wrong PIN three times, a caller cutting Velo off mid-answer,
  and an engineer saying no to every step. `OnCallIntegrationTests` walks the yes path from failed
  deploy to the PR author pressing 1.

## Limits

- Call state (which call is about which incident, which author call goes to whom, the public line's
  daily count) is kept in memory, so the API runs as a single instance.
- The failed-deploy webhook's wiring to the caller is unit-tested rather than integration-tested,
  because the in-memory test database can't take the SQL session context the webhook sets.
