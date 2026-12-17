# AI Call Agent: Real-Time Voice Receptionist

A phone agent that answers real calls, talks naturally with the caller, looks up live data in your database, books meetings and hands over to a human when needed. Everything the agent does is defined in **JSON flow files**. Change a file and the agent behaves differently on the next call, with no code change.

Built with **.NET 9** in a clean n-tier solution.

> **This is the `v2` branch.** It adds a new desk-based call engine, issue reporting, emailed reports and a mail pipeline. See [What's new in v2](#whats-new-in-v2). The `main` branch has v1.

## How a call works

```
Caller ──▶ Twilio (phone line) ──▶ WebSocket media stream (μ-law 8 kHz)
                                        │
                                        ▼
                                  CallSession
        ┌───────────────────────────────┼───────────────────────────────┐
        ▼                               ▼                               ▼
   Listen (STT)                   Brain (LLM)                     Speak (TTS)
   Deepgram Flux                  OpenAI, streamed                Deepgram Aura-2
   end-of-turn detection          tools: SQL lookups,             sentence by sentence
   barge-in                       slots, calendar, transfer       while the reply streams
                                        │
                                        ▼
                          Flow JSON (what to ask, what to look up,
                          what it may say, where to hand over)
```

## Features

- **Low latency.** The reply streams from the LLM straight into speech sentence by sentence, an early (speculative) reply can start before the caller's turn is confirmed, and the caller can interrupt the agent (barge-in).
- **Flow-driven, multi-business.** Each `*.flow.json` holds the persona, greeting, knowledge, the fields to collect, the SQL lookups and the handoffs. Different phone numbers can map to different flows, and flows reload on save.
- **Live database lookups.** Flows run named, parameterised, read-only SQL. `SqlGuard` blocks anything that isn't a safe read.
- **Caller verification.** The agent recognises callers by their number and checks a passcode before reading any private data.
- **Answers it can't make up.** `Grounding`, `ClaimGuard` and `NumberGuard` check that names, numbers and claims in a reply come from the data that was looked up.
- **Meeting scheduling** with Google Calendar: it finds free slots and reads times out naturally.
- **Warm transfer** to a human, plus callback and demo requests saved as leads.
- **Post-call pipeline.** Whole-call recording, a second transcript, an LLM call review and analysis, and issue tracking.
- **Privacy.** Phone numbers are masked and personal data is redacted from traces. A retention sweeper deletes old recordings.
- **Dashboard.** Live calls, call history with transcripts and analysis, leads, meetings, health checks, role-based access, and an in-browser test phone using the Twilio Voice SDK.

## What's new in v2

- **Desk-based call engine** (`IVRAgent.Voice/Engine`). Each keypad option is its own desk (`Key1`–`Key5`) behind a common `ICallFlow` interface. A front desk routes the caller, and each desk runs its own conversation.
- **Issue reporting by phone** (`Voice/Issues`, `Data/issues.json`). A verified caller can report a new issue on a project, or a problem with an app (the new `app_support` flow). The issue is saved with a reference number and mailed to the support team.
- **Emailed reports** (`Voice/Reports`, `Data/reports.json`). The caller names a fixed report and the agent builds it as a PDF and emails it. Callers can only pick a report by name, never filter or change it, so nothing in the data can leak through a request.
- **Mail pipeline.** An SMTP sender, an outbox table with a background worker, and branded HTML mail templates.
- **Call cost tracking.** The Twilio price of each call is fetched after the call and stored with it.
- **Lead capture** from calls into the dashboard, and per-turn traces for debugging conversations.

## Solution layout

| Project | Role |
|---|---|
| `IVRAgent.Api` | ASP.NET Core: controllers, Razor dashboard, Twilio webhooks and WebSocket, flow files |
| `IVRAgent.Application` | Use cases, contracts, options |
| `IVRAgent.Domain` | Entities |
| `IVRAgent.Infrastructure` | EF Core and SQL Server, Twilio and Google adapters, diagnostics, SQL scripts |
| `IVRAgent.Voice` | Call runtime: session, brain, STT/TTS, flows, post-call jobs |

See [docs/FLOW.md](docs/FLOW.md) for the request flow and [src/IVRAgent.Api/Flows/README.md](src/IVRAgent.Api/Flows/README.md) for the flow file format.

## Tech stack

C# · .NET 9 · ASP.NET Core · EF Core · SQL Server · Twilio Media Streams and the Voice SDK · Deepgram Flux (STT) and Aura-2 (TTS) · OpenAI · Google Calendar API

## Run it

1. **Database.** Run the scripts in `src/IVRAgent.Infrastructure/Sql/` against a SQL Server database for the agent's own tables. For sample business data, build the invented test database from `Sql/testdb/` (see its README).
2. **Settings.** Copy `src/IVRAgent.Api/appsettings.local.example.json` to `appsettings.local.json` in the same folder and fill in the OpenAI, Deepgram and Twilio keys, the connection strings and the public URL. Git ignores that file.
3. **Public URL.** Expose the app (for example `ngrok http 5140`) and point your Twilio number's voice webhook at `<PublicUrl>/twiml/voice`.
4. **Start it.**

```bash
dotnet run --project src/IVRAgent.Api
```

- Dashboard: http://localhost:5140/dashboard
- Browser test phone: http://localhost:5140/phone

## Sample flows

| Flow | What it does |
|---|---|
| `front_desk` | Greets the caller, recognises known callers and routes them to the right assistant |
| `tracking_desk` | A verified caller asks about their projects, equipment, tests and issues |
| `quotes_desk` | A verified staff member asks about sales quotes and vendor quotes |
| `demo_request` | Takes a demo request with the caller's preferred day and time |
| `callback_request` | Takes a callback request |
| `satisfaction_check` | After a transfer, asks whether the call helped |
| `app_support` | **v2:** takes a registered caller's problem with an app and mails it to the support team |
