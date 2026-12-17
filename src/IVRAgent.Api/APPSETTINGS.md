# Appsettings

The environment selects the file. No `appsettings.local.json` overlay.

## Load order (`WebApplication.CreateBuilder`)

1. `appsettings.json` — shared defaults
2. `appsettings.{Environment}.json` — Development / Staging / Production
3. Environment variables / IIS app settings (e.g. `OpenAI__ApiKey`) — win over JSON

Set `ASPNETCORE_ENVIRONMENT` on the host (`Development`, `Staging`, or `Production`).  
That is what selects the file — not `web.config` rewriting connection strings by itself.

## Local PC

Fill `appsettings.Development.json` (keys, connection strings, `PublicUrl`).

## Server

Prefer IIS / environment variables, or fill Staging / Production on the host:

```text
OpenAI__ApiKey
Deepgram__ApiKey
Twilio__AccountSid
Twilio__AuthToken
Twilio__PhoneNumber
PublicUrl
ConnectionStrings__Data
ConnectionStrings__Projects
ASPNETCORE_ENVIRONMENT
```
