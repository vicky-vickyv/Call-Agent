using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Engine.Key1;

// Everything the call remembers, in one place. Code alone reads and changes it; the model is never asked what was said before.
public sealed class Key1State
{
    public bool Verified;
    public int Tries;                   // wrong passcodes so far
    public bool Locked;                 // too many: no more passcodes, only a message
    public Project? Project;            // the project in hand; null = all of them
    public string About = "equipment";  // what was last talked about
    public Ask? Question;               // the last question about the data, with its filters: "list them", "and Riverbend?"
    public IReadOnlyList<IReadOnlyDictionary<string, string?>> Listed = []; // the rows last read out, for "the second one"
    public int Shown;                   // how far down the list the caller has heard
    public bool HasMore;                // the list goes on
    public Ask? CountedFew;             // a count of one kind or one month was just given: reading those out comes next
    public IReadOnlyDictionary<string, string?>? Piece; // the one piece just told about: "what level is it?"
    public bool OfferedMessage;         // "Would you like to leave a message?" is waiting for yes or no
    public bool TakingMessage;          // whatever is said next is the message
    public Project? IssueOn;            // an issue was just read out: the project it is on comes next
    public string IssueRaised = "";     // and the day it was raised, for "when was it raised?"
    public string IssueMore = "";       // and its category and the day to resolve it by
    public string? Answered;            // what this turn answered from data: the follow-up is chosen from it
    public Project? Suggested;          // "Did you mean ...?"
    public Key1FollowUps.Offer? Offer;  // the follow-up just asked
    public string Said = "";            // the last reply, for "say that again"
    public string AskedBefore = "";     // the last question the model read, so "which project is it on?" has something to refer to
    public Key1FollowUps FollowUps { get; } = new();

    // a new question: whatever was waiting for a yes or a no is dropped
    public void NewTurn()
    {
        Suggested = null;
        Offer = null;
        HasMore = false;
        CountedFew = null;
        Piece = null;
        IssueOn = null;
        Answered = null;
    }

    // "how many of those were added in October": "those" keeps the filters of the question before.
    // Only the same subject keeps them, and nothing the caller said now is overwritten.
    public Ask CarryOver(Ask ask, string words)
    {
        if (Question is not { } before || !Regex.IsMatch(words, @"\b(those|them|these)\b", RegexOptions.IgnoreCase))
            return ask;
        if (ask.About != "none" && ask.About != before.About)
            return ask;
        var narrowed = ask.State.Length > 0 || ask.Level > 0;
        return ask with
        {
            Type = ask.Type.Length > 0 ? ask.Type : before.Type,
            Month = ask.When is not null ? 0 : ask.Month > 0 ? ask.Month : before.Month,
            When = ask.When ?? (ask.Month > 0 ? null : before.When),
            State = narrowed ? ask.State : before.State,
            Kind = ask.Kind.Length > 0 ? ask.Kind : before.Kind,
            Level = narrowed ? ask.Level : before.Level,
        };
    }
}
