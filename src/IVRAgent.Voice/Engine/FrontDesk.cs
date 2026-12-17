using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine;

public enum Desk { ProjectDetails = 1, Demo = 2, Marketing = 3, Quotes = 4, Support = 5 }

// The start of a call: a key or the caller's own words pick one of the five desks. Anything else: offer to take a
// message for the team; take it if they want to, end the call if they don't.
public sealed class FrontDesk(IChatStreamer model, ISubmissionStore messages, string callSid)
{
    private const string Menu = "Press 1 for project details, 2 for a demo, 3 for marketing, 4 for quotes, 5 for app support, or just tell me.";
    private const string CantDoThat = "Sorry, I can't help with that here. Would you like to leave a message for the team?";
    private const string Bye = "No problem. Thanks for calling. Goodbye.";

    private enum Step { Choosing, Offered, Taking }

    private Step _step = Step.Choosing;
    private int _failures;   // turns running in which the model failed
    private string _said = Menu;

    public Desk? Chosen { get; private set; }
    public bool Ended { get; private set; }
    public int Saved { get; private set; }   // messages saved
    public string Opening => $"Hi, thanks for calling. {Menu}";

    public async Task<string> HandleAsync(string words, CancellationToken ct = default) => _said = await Reply(words.Trim(), ct);

    private async Task<string> Reply(string words, CancellationToken ct)
    {
        // a key press needs no model
        var key = words.TrimEnd('#');
        if (key.Length == 1 && char.IsAsciiDigit(key[0]))
            return key[0] switch
            {
                >= '1' and <= '5' => Go((Desk)(key[0] - '0')),
                '0' => Menu,
                _ => $"That's not on the menu. {Menu}",
            };

        // after "go ahead", whatever they say is the message
        if (_step == Step.Taking)
            return Regex.IsMatch(words, @"^(no|never ?mind|cancel|forget it|nothing)( thanks| thank you)?\W*$", RegexOptions.IgnoreCase) ? End(Bye) : Take(words);

        // a message offered because the model keeps failing: the answer is read without it
        if (_step == Step.Offered && _failures >= 2)
        {
            if (Regex.IsMatch(words, KeepsFailing.Yes, RegexOptions.IgnoreCase))
                return GoAhead();
            if (Regex.IsMatch(words, KeepsFailing.No, RegexOptions.IgnoreCase))
                return End(Bye);
        }

        string choice, message, reply;
        try
        {
            (choice, message, reply) = await Understand(words, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // the model could not be reached: never leave the caller in silence
            if (++_failures < 2)
                return $"Sorry, I didn't catch that. Say it again, or use the keypad. {Menu}";
            _step = Step.Offered;
            return KeepsFailing.Offer;
        }
        _failures = 0;
        switch (choice)
        {
            case "project_details": return Go(Desk.ProjectDetails);
            case "demo": return Go(Desk.Demo);
            case "marketing": return Go(Desk.Marketing);
            case "quotes": return Go(Desk.Quotes);
            case "app_support": return Go(Desk.Support);
            case "goodbye": return End(Bye);
            case "repeat_menu": return Menu;
            // they asked, in so many words, for a message to be left
            case "leave_message": return message.Length > 0 ? Take(message) : GoAhead();
        }
        if (_step == Step.Offered)
        {
            if (choice == "no")
                return End(Bye);
            // "yes, tell them to call me": the message came with the yes
            if (choice == "yes")
                return message.Length > 0 ? Take(message) : GoAhead();
            return "Would you like me to take a message for the team? Yes or no?";
        }
        // never saved without asking: a question or a complaint is not yet a message
        if (choice == "something_else")
        {
            _step = Step.Offered;
            return CantDoThat;
        }
        return reply.Length > 0 ? reply : Menu;
    }

    private string Go(Desk desk)
    {
        Chosen = desk;
        return desk switch
        {
            Desk.ProjectDetails => "Sure, your project details.",
            Desk.Demo => "Sure, let's set up a demo request.",
            Desk.Marketing => "Connecting you to our marketing team, please hold.",
            Desk.Support => "Sure, app support.",
            _ => "Sure, the quotes.",
        };
    }

    private string GoAhead()
    {
        _step = Step.Taking;
        return "Sure, go ahead with your message.";
    }

    private string Take(string message)
    {
        try
        {
            messages.Save("message", "front_desk", callSid, new Dictionary<string, string>(), message);
        }
        catch (Exception)
        {
            return End("Sorry, I couldn't save your message. Goodbye.");
        }
        Saved++;
        return End("Thanks, I've passed your message to the team. Goodbye.");
    }

    private string End(string line)
    {
        Ended = true;
        return line;
    }

    private const string Prompt =
        """
        You are the front desk on a live phone call. Work out what the caller wants and call the function.
        choice: project_details (their projects, equipment, assets, tests or issues, or a site asked about by name);
        demo (a demo, or to see how the product works); marketing (to speak to a person, sales or marketing); quotes (quotes, vendors' quotes, a quote's status);
        app_support (the app, software or website itself crashes, shows an error or does not work, and they want to report it);
        greeting (hello, how are you, or too unclear to tell); repeat_menu; yes; no; goodbye;
        leave_message (they ask to leave a message or to have the team told something);
        something_else (any other request or statement, such as the weather, billing or a complaint).
        message: only what they asked to have passed on ("tell them ...", "yes, say that ..."). A question or a complaint on its own is not a message: leave it empty.
        reply: only when choice is greeting: one short friendly spoken sentence that answers them and asks whether they want project details, a demo,
        marketing, quotes or app support. Otherwise empty.
        """;

    private static readonly ToolDefinition Tool = new("route", "What the caller wants.",
        """
        {"type":"object","additionalProperties":false,"required":["choice","message","reply"],
         "properties":{"choice":{"type":"string","enum":["project_details","demo","marketing","quotes","app_support","greeting","repeat_menu","yes","no","goodbye","leave_message","something_else"]},
         "message":{"type":"string"},"reply":{"type":"string"}}}
        """, Strict: true);

    private async Task<(string Choice, string Message, string Reply)> Understand(string words, CancellationToken ct)
    {
        ChatMessage[] chat = [ChatMessage.System(Prompt), ChatMessage.Assistant(_said), ChatMessage.User(words)];
        await foreach (var delta in model.StreamAsync(chat, [Tool], callSid, ct, Tool.Name))
            if (delta is ToolCallsDelta { Calls.Count: > 0 } made)
            {
                var a = JsonDocument.Parse(made.Calls[0].ArgumentsJson).RootElement;
                return (a.GetProperty("choice").GetString() ?? "", a.GetProperty("message").GetString() ?? "", a.GetProperty("reply").GetString() ?? "");
            }
        return ("greeting", "", "");
    }
}
