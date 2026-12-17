namespace IVRAgent.Voice;

// How an entry typed on the phone keypad is written in the conversation: "[keypad] 1234". The brain gets the keys (a typed passcode is
// checked like a spoken one); everything that is LOGGED or RECORDED gets the masked form, "[keypad] ••••", so typed digits never reach a log.
public static class KeypadText
{
    public const string Marker = "[keypad]";

    // The caller's words for an entry (the keys, without the # that ended it)
    public static string Words(string entry) => $"{Marker} {entry}";

    public static bool IsTyped(string? text) => text is not null && text.StartsWith(Marker, StringComparison.Ordinal);

    // What stands for words in which the caller SAID something that is taken from the keypad only: the digits are not kept
    public const string SaidAloud = "(said the passcode aloud: not kept)";

    // These digits are among keys typed in the caller's words
    public static bool WasTyped(string? callerWords, string value)
    {
        var wanted = new string(value.Where(char.IsAsciiDigit).ToArray());
        return wanted.Length > 0 && (callerWords ?? "").Split(Marker).Skip(1)
            .Any(after => new string(after.TrimStart().TakeWhile(char.IsAsciiDigit).ToArray()).Contains(wanted, StringComparison.Ordinal));
    }

    // The same words with every key hidden; any other text is returned as it is
    public static string Masked(string? text) =>
        !IsTyped(text) ? text ?? "" : Marker + " " + new string('•', Math.Max(0, text!.Length - Marker.Length - 1));
}
