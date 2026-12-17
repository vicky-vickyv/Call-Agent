# Request flows

## Browser (login / dashboard / phone)

```text
Api Controllers + Razor Views
        ↓
Application Services (IAuthService, IDashboardService)
        ↓
Infrastructure (EF DataDbContext / AppUserStore / SqlDataAccess)
        ↓
Domain entities
```

## Phone call

```text
TwilioController (TwiML)
        ↓
/ws/twilio  →  Voice.CallSession
        ↓
Listen (STT) → Brain (GPT + named lookup) → Speak (TTS)
        ↓
Application.IDataAccess
        ↓
Infrastructure.SqlDataAccess (and EF for app tables)
```

## Projects

| Project | Role |
|---|---|
| `IVRAgent.Api` | HTTP, Razor Views, Twilio webhook/WS, DI |
| `IVRAgent.Application` | Interfaces, services controllers call, options |
| `IVRAgent.Domain` | Entities (DB-first shapes) |
| `IVRAgent.Infrastructure` | EF, SQL, Twilio/Google adapters, diagnostics |
| `IVRAgent.Voice` | Live call runtime |
