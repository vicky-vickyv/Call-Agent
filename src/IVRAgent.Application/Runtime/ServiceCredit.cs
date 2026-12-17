namespace IVRAgent.Application.Runtime;

// Whether a paid service (OpenAI, Deepgram) has said its credit is used up. Shared by every call: the first call to meet it sets the flag, the calls that
// come after are declined politely before they spend anything, and the first call after the hold tries again.
public sealed class ServiceCredit
{
    private readonly object _gate = new();
    private long _outUntil;      // Environment.TickCount64 until which the flag holds
    private string? _service;

    // holdMs: how long calls are declined before one is allowed to try again
    public void MarkOut(string service, int holdMs)
    {
        lock (_gate)
        {
            _service = service;
            _outUntil = Environment.TickCount64 + Math.Max(0, holdMs);
        }
    }

    public bool IsOut(out string service)
    {
        lock (_gate)
        {
            service = _service ?? "";
            return _service is not null && Environment.TickCount64 < _outUntil;
        }
    }

    // A reply worked: the credit is back
    public void Clear()
    {
        lock (_gate)
            _service = null;
    }
}
