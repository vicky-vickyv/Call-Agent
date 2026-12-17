namespace IVRAgent.Application.Dashboard;

// How a call ended when the APPLICATION could not do its job (the voice side writes these reasons, the dashboard reads them). Twilio calls such a call "completed" (the stream
// opened and closed, or the polite decline was played), so the status the dashboard shows is worked out here: a call that ended like this is "failed", not "completed".
public static class CallEndReasons
{
    public const string DeclinedAtDoor = "declined at the door";   // "declined at the door: OpenAI is out of credit": no stream was opened
    public const string CouldNotStart = "could not start";         // "could not start: <why>": the ears or the voice would not connect
    public const string UnexpectedError = "unexpected error";      // "unexpected error: <why>"
    public const string OutOfCredit = "is out of credit";          // "<service> is out of credit": a service stopped the call

    // Did the call end because the application failed? (A caller who hangs up, a goodbye, or a time limit is not a failure.)
    public static bool IsFailure(string? reason) =>
        reason is { Length: > 0 } r && (
            r.StartsWith(DeclinedAtDoor, StringComparison.OrdinalIgnoreCase) ||
            r.StartsWith(CouldNotStart, StringComparison.OrdinalIgnoreCase) ||
            r.StartsWith(UnexpectedError, StringComparison.OrdinalIgnoreCase) ||
            r.EndsWith(OutOfCredit, StringComparison.OrdinalIgnoreCase));

    // The status of a call: Twilio's, else completed (it has ended) or in progress; "completed" becomes "failed" when the call ended because the application failed
    public static string Status(string? twilioStatus, bool ended, string? endReason)
    {
        var status = twilioStatus ?? (ended ? "completed" : "in-progress");
        return status == "completed" && IsFailure(endReason) ? "failed" : status;
    }
}
