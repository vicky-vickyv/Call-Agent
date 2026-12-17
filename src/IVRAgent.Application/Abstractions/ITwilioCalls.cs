namespace IVRAgent.Application.Abstractions;

// What Twilio charged for a call, the calls made from it (a leg to a person) and any other call of the same phone call (the dev phone's browser leg): Total in dollars (positive), Calls how many different calls were added up
public sealed record TwilioCallsPrice(decimal Total, int Calls);

// Twilio's call records of our own account, by their id (CA…). Twilio fills in a call's price some minutes after the call ends.
public interface ITwilioCalls
{
    // The account and its credentials are set
    bool Ready { get; }

    // The price of each of these calls and of the calls made from them, each different call counted once; null while any of them has no price yet (or is not finished). Any failure of Twilio's API throws.
    Task<TwilioCallsPrice?> PriceAsync(IReadOnlyList<string> callSids, string tag, CancellationToken ct);
}
