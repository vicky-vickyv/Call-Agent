using System.Text.RegularExpressions;

namespace IVRAgent.Application.Options;

public sealed class TransferOptions
{
    private static readonly Regex E164 = new(@"^\+[1-9]\d{6,14}$");

    // The person's phone, international format (+ and digits). Empty: nobody to ring.
    public string Number { get; set; } = "";

    // Its name in the logs and in the call history (never the number)
    public string Label { get; set; } = "";

    // How long the phone rings before the caller is taken back
    public int RingSeconds { get; set; } = 25;

    // The number the person's phone shows. Empty: our own Twilio number, which Twilio always allows.
    public string? CallerId { get; set; }

    // When someone is there (all optional): hours "09:00" to "17:00" (an overnight range is allowed), days like "Mon-Fri" or "Mon,Wed,Fri", and the time zone of both
    public string? OpenFrom { get; set; }
    public string? OpenTo { get; set; }
    public string? OpenDays { get; set; }
    public string? TimeZone { get; set; }

    public bool Ready => E164.IsMatch((Number ?? "").Trim());

    // Why nobody can be rung, for the log (the number itself is never logged)
    public string? NotReady => Ready ? null : string.IsNullOrWhiteSpace(Number) ? "no number is set" : "the number is not in international format (+ and digits)";

    public string LabelOr(string name) => string.IsNullOrWhiteSpace(Label) ? name : Label.Trim();

    // Whether someone is there at this moment. No hours and no days set: always.
    public bool IsOpen(DateTimeOffset now)
    {
        var local = Local(now);
        if (!string.IsNullOrWhiteSpace(OpenDays) && !Days(OpenDays).Contains(local.DayOfWeek))
            return false;
        if (!TimeSpan.TryParse(OpenFrom, out var from) || !TimeSpan.TryParse(OpenTo, out var to) || from == to)
            return true;
        var time = local.TimeOfDay;
        return from < to ? time >= from && time < to : time >= from || time < to;
    }

    private DateTime Local(DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(TimeZone))
        {
            try
            {
                return TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(TimeZone.Trim())).DateTime;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // an unknown zone is read as the machine's own
            }
        }
        return now.ToLocalTime().DateTime;
    }

    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    private static HashSet<DayOfWeek> Days(string text)
    {
        var days = new HashSet<DayOfWeek>();
        foreach (var part in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ends = part.Split('-', StringSplitOptions.TrimEntries);
            var first = Array.IndexOf(DayNames, ends[0].Length >= 3 ? ends[0][..3].ToLowerInvariant() : "");
            var last = ends.Length > 1 ? Array.IndexOf(DayNames, ends[1].Length >= 3 ? ends[1][..3].ToLowerInvariant() : "") : first;
            if (first < 0 || last < 0)
                continue;
            for (var d = first; ; d = (d + 1) % 7)
            {
                days.Add((DayOfWeek)d);
                if (d == last)
                    break;
            }
        }
        return days;
    }
}