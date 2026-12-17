using System.Security.Cryptography;
using System.Text;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Application.Dashboard;

public sealed record LeadDto(string CallSid, string Status, string? HandledBy, string? Note, string? UpdatedAt);

public sealed record LeadReadResult(bool Available, string? Reason, IReadOnlyList<LeadDto> Leads);

public sealed record LeadSaveResult(LeadDto? Row, string? Error, bool Invalid);

// One saved request on a customer card. CallSid is that call, not the customer.
public sealed record LeadRequestDto(string CallSid, string Reason, string? When, string Priority, string Status);

// One customer on the leads board. Phone is masked. Id is not the phone number and is not a CallSid.
public sealed record LeadCustomerDto(
    string Id,
    string Name,
    string Phone,
    string Status,
    string OpenCallSid,
    string Priority,
    string Reason,
    string? When,
    IReadOnlyList<LeadRequestDto> Requests);

public sealed record LeadBoardResult(bool Available, string? Reason, IReadOnlyList<LeadCustomerDto> Customers);

// A qualifying call before it is grouped. Phone is the full number and stays on the server.
public sealed record LeadBoardCall(
    string CallSid,
    string? Phone,
    DateTimeOffset? StartedAt,
    string? When,
    string? CustomerName,
    string Reason,
    string Priority);

// Groups qualifying calls into one card per full phone number. A call with no usable number stays its own card.
public static class LeadBoard
{
    public static string? PhoneKey(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return null;
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        return digits.Length >= 8 ? digits : null;
    }

    // The same id the grouped board sends. A usable number hashes to one customer; anything else stays on its own call.
    public static string CustomerId(string? phoneKey, string callSid) =>
        phoneKey is null ? "s_" + callSid : "c_" + Hash(phoneKey);

    public static bool IsReviewLead(bool needsHuman, string? outcome, string? intent, string? priority) =>
        needsHuman || Contains(outcome, "callback") || Contains(intent, "callback") || string.Equals(priority?.Trim(), "high", StringComparison.OrdinalIgnoreCase);

    public static string ReasonFor(bool review, bool needsHuman, string? needsHumanReason, string? summary, string? intent, string? endFlow) =>
        review ? (needsHuman ? Blank(needsHumanReason) : null) ?? Blank(summary) ?? Nice(intent) : RequestReason(endFlow);

    public static string BadgeFor(bool review, string? priority) =>
        review ? (string.IsNullOrWhiteSpace(priority) ? "medium" : priority.Trim()) : "request";

    public static string RequestReason(string? endFlow) => (endFlow ?? "").Trim().ToLowerInvariant() switch
    {
        "demo_request" => "Demo request saved during the call",
        "callback_request" => "Callback request saved during the call",
        "satisfaction_check" => "Message for the team saved during the call",
        _ => "Request saved during the call",
    };

    public static string Nice(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Follow-up";
        var cleaned = text.Trim().Replace('_', ' ');
        return char.ToUpperInvariant(cleaned[0]) + cleaned[1..];
    }

    public static IReadOnlyList<LeadCustomerDto> Group(IEnumerable<LeadBoardCall> calls, IReadOnlyDictionary<string, string> statusByCallSid, DateTimeOffset from, DateTimeOffset to)
    {
        var rows = new List<LeadBoardCall>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.CallSid) || !seen.Add(call.CallSid))
                continue;
            rows.Add(call);
        }

        var groups = new Dictionary<string, List<LeadBoardCall>>(StringComparer.Ordinal);
        foreach (var call in rows)
        {
            var digits = PhoneKey(call.Phone);
            var key = digits is null ? "call:" + call.CallSid : "phone:" + digits;
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = [];
            list.Add(call);
        }

        var built = new List<(DateTimeOffset? At, LeadCustomerDto Card)>();
        foreach (var (key, list) in groups)
        {
            if (!list.Any(call => InRange(call.StartedAt, from, to)))
                continue;
            list.Sort((a, b) =>
            {
                var byTime = Nullable.Compare(b.StartedAt, a.StartedAt);
                return byTime != 0 ? byTime : string.Compare(b.CallSid, a.CallSid, StringComparison.Ordinal);
            });
            var requests = list.Select(call => new LeadRequestDto(
                call.CallSid,
                string.IsNullOrWhiteSpace(call.Reason) ? "Request" : call.Reason.Trim(),
                call.When,
                string.IsNullOrWhiteSpace(call.Priority) ? "medium" : call.Priority.Trim(),
                StatusOf(statusByCallSid, call.CallSid))).ToList();
            var cardStatus = requests.Any(r => r.Status == "new") ? "new" : requests.Any(r => r.Status == "contacted") ? "contacted" : "done";
            var top = requests[0];
            var rawPhone = list.Select(c => c.Phone).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && p.TrimStart().StartsWith('+'))
                ?? list.Select(c => c.Phone).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            var phone = PhoneMask.Shown(rawPhone) ?? "";
            var name = list.Select(c => c.CustomerName?.Trim()).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (string.IsNullOrWhiteSpace(name))
                name = string.IsNullOrWhiteSpace(phone) ? "Unknown caller" : phone;
            var id = CustomerId(key.StartsWith("phone:", StringComparison.Ordinal) ? key["phone:".Length..] : null, top.CallSid);
            built.Add((list[0].StartedAt, new LeadCustomerDto(id, name, phone, cardStatus, top.CallSid, top.Priority, top.Reason, top.When, requests)));
        }

        built.Sort((a, b) => Nullable.Compare(b.At, a.At));
        return built.Select(x => x.Card).ToList();
    }

    private static bool InRange(DateTimeOffset? at, DateTimeOffset from, DateTimeOffset to) => at is { } when && when >= from && when <= to;

    private static string StatusOf(IReadOnlyDictionary<string, string> statusByCallSid, string callSid) =>
        statusByCallSid.TryGetValue(callSid, out var status) && status is "contacted" or "done" ? status : "new";

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool Contains(string? text, string word) => text is not null && text.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static string Hash(string digits)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(digits));
        return Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }
}

// The column a person chose for a call (the table of Agent:Leads:Table). A call with no row is New on the board.
public interface IDashboardLeadsStore
{
    Task<LeadReadResult> ReadAsync(CancellationToken ct);
    Task<LeadSaveResult> SaveAsync(string? callSid, string? status, string handledBy, CancellationToken ct);
    Task<LeadBoardResult> ReadBoardAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

// Writes one customer and one request when a qualifying call is saved or reviewed. Safe to call again for the same call.
public interface ILeadCapture
{
    bool Enabled { get; }
    Task SyncCallAsync(string? callSid, CancellationToken ct);
    Task<LeadMigrationResult> MigrateAsync(CancellationToken ct);
}

public sealed record LeadMigrationResult(bool Ok, string? Error, int Calls, int Created, int Updated, int Skipped, int Failed);
