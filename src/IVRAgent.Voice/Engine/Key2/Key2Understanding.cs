using System.Text.Json;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key2;

// What the caller said, as the code uses it. The model never answers, never picks a time and never books.
public sealed record Said(
    string Kind = "other",   // detail, yes, no, cancel, message, question, bye, other
    string Name = "",
    string Company = "",
    string Day = "",         // yyyy-MM-dd
    string Time = "",        // HH:mm
    string Part = "",        // morning, afternoon, evening, any
    int Pick = 0,            // which of the offered times, 1 to 3
    string Message = "",
    string When = "");       // a call back only: the caller's own words for when to ring

public static class Key2Understanding
{
    private const string Prompt =
        """
        You read one thing a caller said on a phone line while asking for a product demo, and report it by calling the function.
        Never answer. Report only what is in their LAST message; the line before it is what they are replying to.
        kind: detail (gives or changes their name, company, a day or a time, or chooses an offered time), yes, no, cancel (does not want the demo
        any more), message (wants something passed on to the team), question (asks something), bye (finished), other (hello, hmm, unclear).
        name: the caller's own name, only if they give it now. company: the company they say they are from, only if they give it now. A day, a time,
        yes or no is never a name or a company. Keep the spelling as heard.
        day: YYYY-MM-DD, taken from the list of coming days below, only if they name or imply a day. time: HH:MM in 24 hours, only if they name an hour.
        part: morning, afternoon, evening or any, only when they give no exact hour. pick: when they choose one of the offered times, by its place or by
        its words, its number (1, 2 or 3); otherwise 0. message: what they want passed on, in their words; otherwise empty.
        """;

    // a call back is not checked against a calendar: only the caller's own words for when are kept
    private const string CallBack =
        """

        This caller is not asking for a demo: they are asking to be called back by the team.
        when: only the words that say when they want that call ("this afternoon", "after four tomorrow", "any time"), exactly as they said them;
        otherwise empty.
        """;

    private static ToolDefinition ForCallBack => new("callback", Tool.Description,
        Tool.ParametersJsonSchema.Replace("\"pick\",\"message\"]", "\"pick\",\"message\",\"when\"]").Replace("\"message\":{\"type\":\"string\"}", "\"message\":{\"type\":\"string\"},\"when\":{\"type\":\"string\"}"),
        Strict: true);

    private static readonly ToolDefinition Tool = new("demo", "What the caller said.",
        """
        {"type":"object","additionalProperties":false,
         "required":["kind","name","company","day","time","part","pick","message"],
         "properties":{
           "kind":{"type":"string","enum":["detail","yes","no","cancel","message","question","bye","other"]},
           "name":{"type":"string"},"company":{"type":"string"},"day":{"type":"string"},"time":{"type":"string"},
           "part":{"type":"string","enum":["","morning","afternoon","evening","any"]},
           "pick":{"type":"integer"},"message":{"type":"string"}}}
        """, Strict: true);

    // context: today, the coming days and the times on offer
    public static EngineRequest Request(string context, string agentSaidLast, string words, bool callBack)
    {
        var tool = callBack ? ForCallBack : Tool;
        return new([ChatMessage.System($"{Prompt}{(callBack ? CallBack : "")}\n{context}"), ChatMessage.Assistant(agentSaidLast), ChatMessage.User(words)], [tool], tool.Name);
    }

    public static async Task<Said> ReadAsync(IChatStreamer model, string context, string agentSaidLast, string words, string tag, CancellationToken ct,
        bool callBack = false)
    {
        var request = Request(context, agentSaidLast, words, callBack);
        await foreach (var delta in model.StreamAsync(request.Messages, request.Tools, tag, ct, request.ForceTool))
            if (delta is ToolCallsDelta { Calls.Count: > 0 } made)
                return Parse(made.Calls[0].ArgumentsJson);
        return new Said();
    }

    private sealed record Form(string? Kind, string? Name, string? Company, string? Day, string? Time, string? Part, int Pick, string? Message, string? When);

    public static Said Parse(string json)
    {
        var f = JsonSerializer.Deserialize<Form>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        return f is null ? new Said() : new Said(f.Kind ?? "other", f.Name?.Trim() ?? "", f.Company?.Trim() ?? "", f.Day?.Trim() ?? "",
            f.Time?.Trim() ?? "", f.Part?.Trim() ?? "", f.Pick, f.Message?.Trim() ?? "", f.When?.Trim() ?? "");
    }
}
