# Database-first scaffolding (IVRAgent.Infrastructure)

**No EF migrations.** Change the SQL (`Sql/*.sql`) and the live database first, then re-scaffold.

## What is scaffolded

One database (`IVRAgent`, `ConnectionStrings:Data`), one folder, one context:

| What | Where | Namespace |
|---|---|---|
| Entities | `Domain/Entities/IvrAgent/` | `IVRAgent.Domain.Entities.IvrAgent` |
| Context | `Infrastructure/Persistence/IvrAgentDbContext.cs` | `IVRAgent.Infrastructure.Persistence` |

The 6 tables EF maps: `AgentRequest`, `AppUser`, `CallerAccess`, `CallHistory`, `Meeting`, `MeetingEvent`.

The other tables of `Sql/*.sql` (`CallTurn`, `CallStep`, `CallAnalysis`, `CallAnalysisIssue`, `CallSecondTranscript`, `PostCallJob`) are written and read with plain SQL, so they are not scaffolded.

## Re-scaffold

Once: `dotnet tool install --global dotnet-ef`. Then, with your own connection string (none is kept in the script):

```powershell
cd src\IVRAgent.Infrastructure
.\scaffold-ivragent-db.ps1 -ConnectionString "Server=.\SQLEXPRESS;Database=Call Agent;Trusted_Connection=True;TrustServerCertificate=True;"
```

`scaffold-ivragent-db.cmd` does the same from CMD. The script replaces every file in `Entities/IvrAgent` and `IvrAgentDbContext.cs`: read `git diff` afterwards, then `dotnet build`.

## Notes

- Do **not** use `dotnet ef migrations add`.
- To add a table to EF: create it in `Sql/`, add its name to `$tables` in the script, and re-scaffold.
- A client database (projects, sales...) is **never scaffolded**: the flows read it with their own SQL through `SqlDataAccess`, so the business stays in the flow JSON.
