namespace IVRAgent.Application.Dashboard;

// How long a call lasted. The application times the audio stream it carried; a call that was passed to a person goes on after the stream closed (the ring, then the person talking
// to the caller), and only Twilio times that: its figure is the call's length. Twilio's whole seconds can be a second or so longer than the stream for any call, so it is used only
// when it is clearly longer (a call that came back to the assistant after the ring has the whole time in its own figure already).
public static class CallLength
{
    public const double Margin = 2;

    public static double? Seconds(double? own, double? twilio) =>
        own is not { } mine ? twilio
        : twilio is { } theirs && theirs >= mine + Margin ? theirs
        : mine;
}
