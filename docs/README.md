# IVRAgentDemo layer guide

```text
IVRAgent.Api (Presentation)
   Controllers, Views, wwwroot, Flows, policy.json, Twilio WebSocket
        │
        ▼
IVRAgent.Application       ← use-cases / contracts / options
        │
        ├──────────────────┐
        ▼                  ▼
IVRAgent.Voice          IVRAgent.Infrastructure
   call session, brain,    IvrAgentDbContext,
   STT/TTS, flows          SqlDataAccess, adapters
        │                  │
        └────────┬─────────┘
                 ▼
         IVRAgent.Domain
           Entities/IvrAgent
```

Scaffold scripts: `src/IVRAgent.Infrastructure/SCAFFOLD.md`

## Appsettings load order

1. `appsettings.json`
2. `appsettings.{Environment}.json` (Development = local; Staging / Production)
3. Environment variables / IIS (`ASPNETCORE_ENVIRONMENT` selects the file)
