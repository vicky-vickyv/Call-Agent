namespace IVRAgent.Voice.Phone;

// The two ways a dev-phone call reaches the agent (the page's "route")
public static class WebPhoneRoutes
{
    public const string Number = "number";   // the browser's call dials our own number, which arrives as a real inbound call
    public const string Agent = "agent";     // /twiml/client answers the browser's call with the agent itself
}

// What the dev phone chose for one browser call: who it calls as, and how it gets there.
//   CallerChosen false: nothing (or an unknown id) was chosen, so the usual rule applies (Twilio:WebPhoneCallerNumber)
//   CallerNumber null with CallerChosen true: "no number" was chosen
public sealed record WebPhoneCall(string BrowserCallSid, bool CallerChosen, string? CallerNumber, string? CallerLabel, bool DialsNumber);

// The browser's call reaches the agent in two ways. Straight: /twiml/client answers it, and the choice is in the same request.
// Through our number: /twiml/client <Dial>s our own number, and that call arrives at /twiml/voice as a NEW call that knows nothing
// of the page's choice. So /twiml/client leaves the choice here, and /twiml/voice takes it for the call that comes from our own
// number. One at a time (one dev phone on this PC), and only for a short while: a choice nobody takes is dropped.
public sealed class WebPhoneHandover
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private (WebPhoneCall Call, DateTimeOffset At)? _pending;

    public WebPhoneHandover() : this(() => DateTimeOffset.UtcNow)
    {
    }

    public WebPhoneHandover(Func<DateTimeOffset> now) => _now = now;

    public void Put(WebPhoneCall call)
    {
        lock (_gate)
            _pending = (call, _now());
    }

    // The choice left for the call that has just arrived from our own number, once; null when there is none or it is too old
    public WebPhoneCall? Take()
    {
        lock (_gate)
        {
            var pending = _pending;
            _pending = null;
            return pending is { } p && _now() - p.At <= Lifetime ? p.Call : null;
        }
    }
}
