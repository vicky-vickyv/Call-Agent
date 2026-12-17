namespace IVRAgent.Voice;

// How an entry typed on the phone keypad is written in the conversation: "[keypad] 1234". The brain gets the keys (a typed passcode is
// checked like a spoken one); everything that is LOGGED or RECORDED gets the masked form, "[keypad] ••••", so typed digits never reach a log.
public static class KeypadText
{
    public const string Marker = "[keypad]";

    // The caller's words for an entry (the keys, without the # that ended it)
    public static string Words(string entry) => $"{Marker} {entry}";

    public static bool IsTyped(string? text) => text is not null && text.StartsWith(Marker, StringComparison.Ordinal);

    // The same words with every key hidden; any other text is returned as it is
    public static string Masked(string? text) =>
        !IsTyped(text) ? text ?? "" : Marker + " " + new string('•', Math.Max(0, text!.Length - Marker.Length - 1));
}
