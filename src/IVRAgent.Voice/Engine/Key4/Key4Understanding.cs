using System.Text.Json;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key4;

// What the caller asked about the quotes, as the code uses it. The model never answers and never chooses a lookup.
public sealed record QuoteAsk(
    string Intent = "chat",   // count, list, newest, breakdown, detail, who_quoted, top_vendors, without_vendor, price, change, message, bye, chat
    string About = "",        // quotes, vendor_quotes; empty = what was last talked about
    int Number = 0,           // a quote's number
    string Status = "",
    string Client = "",
    string Equipment = "",
    string Vendor = "",
    string Message = "");

public static class Key4Understanding
{
    private const string Prompt =
        """
        You read one thing a caller said on a phone line about their company's QUOTES, and report what they asked by calling the function.
        Never answer. Report only what their LAST message asks; the line before it is what they are replying to.
        A "quote" is a request being priced. A "vendor quote" is one vendor's answer to a quote.
        intent: count (how many), list (show or read them, which ones), newest (the latest or most recent), breakdown (how many in each status),
        detail (about one quote), who_quoted (which vendors quoted ONE quote, or when it was sent or accepted), top_vendors (which vendors have the most, or which vendors there are),
        without_vendor (with no vendor yet, or not quoted by anyone), price (cost, amount, total), change (asks you to change, add, delete or send),
        message (wants a message passed to the team), bye (finished), chat (greeting, anything else).
        about: quotes, or vendor_quotes (the vendors' quotes, or when they speak of what vendors sent); same_as_before when they name neither.
        number: the quote number they say, as a number; otherwise 0.
        status: only a status they name: created or submitted (quotes); sent, created, accepted, approved or completed (vendor quotes). Otherwise empty.
        client: the customer they name. equipment: a piece of equipment or kind of service they name. vendor: the vendor they name.
        message: what they want passed on. Leave a field empty when they do not say it.
        """;

    private static readonly ToolDefinition Tool = new("quotes", "What the caller asked.",
        """
        {"type":"object","additionalProperties":false,
         "required":["intent","about","number","status","client","equipment","vendor","message"],
         "properties":{
           "intent":{"type":"string","enum":["count","list","newest","breakdown","detail","who_quoted","top_vendors","without_vendor","price","change","message","bye","chat"]},
           "about":{"type":"string","enum":["quotes","vendor_quotes","same_as_before"]},
           "number":{"type":"integer"},"status":{"type":"string"},"client":{"type":"string"},"equipment":{"type":"string"},
           "vendor":{"type":"string"},"message":{"type":"string"}}}
        """, Strict: true);

    public static EngineRequest Request(string askedBefore, string agentSaidLast, string words)
    {
        List<ChatMessage> messages = [ChatMessage.System(Prompt)];
        if (askedBefore.Length > 0)
            messages.Add(ChatMessage.User(askedBefore));
        messages.AddRange([ChatMessage.Assistant(agentSaidLast), ChatMessage.User(words)]);
        return new(messages, [Tool], Tool.Name);
    }

    public static async Task<QuoteAsk> ReadAsync(IChatStreamer model, string askedBefore, string agentSaidLast, string words, string tag, CancellationToken ct)
    {
        var request = Request(askedBefore, agentSaidLast, words);
        await foreach (var delta in model.StreamAsync(request.Messages, request.Tools, tag, ct, request.ForceTool))
            if (delta is ToolCallsDelta { Calls.Count: > 0 } made)
                return Parse(made.Calls[0].ArgumentsJson);
        return new QuoteAsk();
    }

    private sealed record Form(string? Intent, string? About, int Number, string? Status, string? Client, string? Equipment, string? Vendor, string? Message);

    public static QuoteAsk Parse(string json)
    {
        var f = JsonSerializer.Deserialize<Form>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        return f is null ? new QuoteAsk() : new QuoteAsk(f.Intent ?? "chat", f.About is null or "same_as_before" ? "" : f.About, f.Number,
            f.Status?.Trim() ?? "", f.Client?.Trim() ?? "", f.Equipment?.Trim() ?? "", f.Vendor?.Trim() ?? "", f.Message?.Trim() ?? "");
    }
}
