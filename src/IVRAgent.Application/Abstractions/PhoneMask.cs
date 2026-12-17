namespace IVRAgent.Application.Abstractions;

// Phone numbers in logs: enough to recognise, not enough to copy. "+919876543210" -> "+91******3210".
// Twilio Client identities ("client:alice") and short codes pass through unchanged.
public static class PhoneMask
{
    // For APIs/UI: blank stays blank (null); never show "-" for a missing number.
    public static string? Shown(string? number) => string.IsNullOrWhiteSpace(number) ? null : Mask(number);

    public static string Mask(string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
            return "-";
        var n = number.Trim();
        if (n.StartsWith("client:", StringComparison.OrdinalIgnoreCase) || n.Length < 8)
            return n;
        return n[..3] + new string('*', n.Length - 7) + n[^4..];
    }
}
