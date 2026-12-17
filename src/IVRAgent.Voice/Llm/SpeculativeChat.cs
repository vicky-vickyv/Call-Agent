using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace IVRAgent.Voice.Llm;

// Starts GPT's answer BEFORE the caller's turn has been confirmed, to hide GPT's thinking time behind Flux's own wait.
//
//   Flux says "EagerEndOfTurn" (the caller has probably finished) -> the session calls Start() with exactly the request the
//   brain WILL make if the turn ends with these words, and the answer begins streaming into a buffer, unseen.
//   Then one of three things happens:
//     EndOfTurn with the same words    -> the brain makes that same request: StreamAsync hands it the buffered answer (and the
//                                         rest as it arrives). The caller has waited for GPT's first words only once.
//     TurnResumed, or different words  -> Cancel(): the buffered answer is thrown away. Only some tokens were spent.
//   The brain does not know any of this: it asks for a stream and gets one. Nothing is acted on (no detail saved, no request
//   submitted) until the brain reads the stream, so a speculation that is discarded has no effect at all.
//
// One instance per call. At most one speculation at a time (a newer one replaces the older).
public sealed class SpeculativeChat : IChatStreamer
{
    private sealed class Speculation
    {
        public required string Key { get; init; }
        public required string Heard { get; init; }
        public required Channel<ChatDelta> Buffer { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required long StartedAt { get; init; }
        public Task? Task { get; set; }
        public required int PromptEstimate { get; init; }
        public volatile ChatUsage? Usage;   // what the model reported, when the answer got that far
    }

    private readonly IChatStreamer _inner;
    private readonly ILogger _logger;
    private readonly string _tag;
    private readonly object _gate = new();
    private Speculation? _current;

    public SpeculativeChat(IChatStreamer inner, string tag, ILogger logger)
    {
        _inner = inner;
        _tag = tag;
        _logger = logger;
    }

    // An early answer that is thrown away is still paid for. The call is told what it cost: what the model reported, or, when it was stopped
    // before it could, the request's size estimated at four characters a token.
    public Action<ChatUsage>? ThrownAway { get; set; }

    // How many speculations were used and thrown away in this call (for the log and the tests)
    public int Used { get; private set; }
    public int Discarded { get; private set; }

    public string? Model => _inner.Model;

    public Task WarmAsync(CancellationToken ct = default) => _inner.WarmAsync(ct);

    // Begin answering a turn that has not ended yet. heard: the words it is answering (for the log).
    public void Start(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string? forceTool, string heard)
    {
        var key = KeyOf(messages, tools, forceTool);
        Speculation speculation;
        lock (_gate)
        {
            if (_current is { } existing && existing.Key == key)
                return;   // already answering exactly this
            DiscardLocked("the words changed");
            speculation = new Speculation
            {
                Key = key,
                Heard = heard,
                Buffer = Channel.CreateUnbounded<ChatDelta>(),
                Cts = new CancellationTokenSource(),
                StartedAt = Stopwatch.GetTimestamp(),
                PromptEstimate = (messages.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(c => c.ArgumentsJson.Length) ?? 0))
                    + (tools?.Sum(t => t.ParametersJsonSchema.Length) ?? 0)) / 4,
            };
            _current = speculation;
        }

        _logger.LogInformation("SPECULATE [{Tag}] the caller has probably finished (\"{Heard}\"): the answer is requested now", _tag, heard);
        speculation.Task = Task.Run(async () =>
        {
            try
            {
                await foreach (var delta in _inner.StreamAsync(messages, tools, _tag, speculation.Cts.Token, forceTool))
                {
                    if (delta is UsageDelta used)
                        speculation.Usage = used.Usage;
                    speculation.Buffer.Writer.TryWrite(delta);
                }
                speculation.Buffer.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                speculation.Buffer.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                speculation.Buffer.Writer.TryComplete(ex);   // the reader finds out when it gets that far
            }
        });
    }

    // The turn ended with these words. If they are the words of the early answer apart from capital letters, punctuation and
    // spacing (Flux often adds a full stop or a capital between the early and the final transcript), the early words are
    // returned, so the brain's request is identical and the early answer is used; otherwise the final words as they are.
    public string Resolve(string finalText)
    {
        lock (_gate)
            return _current is { } speculation && Plain(speculation.Heard) == Plain(finalText) ? speculation.Heard : finalText;
    }

    private static string Plain(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    // The speculation is not wanted (the caller went on, or the turn will not be answered)
    public void Cancel(string why)
    {
        lock (_gate)
            DiscardLocked(why);
    }

    private void DiscardLocked(string why)
    {
        if (_current is not { } speculation)
            return;
        _current = null;
        Discarded++;
        _logger.LogInformation("SPECULATE [{Tag}] discarded the early answer to \"{Heard}\": {Why}", _tag, speculation.Heard, why);
        try { speculation.Cts.Cancel(); } catch (ObjectDisposedException) { }
        ThrownAway?.Invoke(speculation.Usage ?? new ChatUsage(speculation.PromptEstimate, 0, 0, _inner.Model));
    }

    public async IAsyncEnumerable<ChatDelta> StreamAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string tag,
        [EnumeratorCancellation] CancellationToken ct = default, string? forceTool = null)
    {
        Speculation? mine = null;
        lock (_gate)
        {
            if (_current is { } speculation)
            {
                if (speculation.Key == KeyOf(messages, tools, forceTool))
                {
                    mine = speculation;
                    _current = null;
                }
                else
                    DiscardLocked("the words changed before the turn ended");
            }
        }

        if (mine is null)
        {
            await foreach (var delta in _inner.StreamAsync(messages, tools, tag, ct, forceTool).WithCancellation(ct))
                yield return delta;
            yield break;
        }

        var leadMs = (long)Stopwatch.GetElapsedTime(mine.StartedAt).TotalMilliseconds;
        Used++;
        _logger.LogInformation("SPECULATE [{Tag}] used the early answer to \"{Heard}\" (requested {Lead} ms before the turn was confirmed)", _tag, mine.Heard, leadMs);

        var reader = mine.Buffer.Reader;
        var any = false;
        var failed = false;
        using var registration = ct.Register(() => mine.Cts.Cancel());
        while (true)
        {
            ChatDelta? item = null;
            try
            {
                if (!await reader.WaitToReadAsync(ct))
                    break;
                if (!reader.TryRead(out item))
                    continue;
            }
            catch (Exception ex) when (!any && ex is not OperationCanceledException)
            {
                failed = true;   // the early request failed before it gave anything: ask again, as if nothing had happened
                _logger.LogWarning("SPECULATE [{Tag}] the early answer failed ({Error}): asking again", _tag, ex.Message);
                break;
            }
            any = true;
            yield return item!;
        }

        if (failed)
            await foreach (var delta in _inner.StreamAsync(messages, tools, tag, ct, forceTool).WithCancellation(ct))
                yield return delta;
    }

    // What makes two requests the same request: the conversation, the tools and the forced function
    private static string KeyOf(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string? forceTool)
    {
        var text = JsonSerializer.Serialize(new
        {
            messages = messages.Select(m => new { m.Role, m.Content, calls = m.ToolCalls?.Select(c => new { c.Id, c.Name, c.ArgumentsJson }), m.ToolCallId }),
            tools = tools?.Select(t => new { t.Name, t.ParametersJsonSchema }),
            forceTool,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
