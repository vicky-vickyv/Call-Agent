using System.Diagnostics;
using System.Runtime.CompilerServices;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// What the new engine does is put down in the call's record as the old path does it: every request to the model with its tokens (the call's
// cost is worked out from these) and every database lookup. The engine knows nothing of this: it is given a model and a database that note it.
public sealed partial class ConversationBrain
{
    private BrainReply? _engineReply;   // the reply being made now

    private sealed class RecordedChat(ConversationBrain brain) : IChatStreamer
    {
        public string? Model => brain._chat.Model;
        public Task WarmAsync(CancellationToken ct = default) => brain._chat.WarmAsync(ct);

        public async IAsyncEnumerable<ChatDelta> StreamAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string tag,
            [EnumeratorCancellation] CancellationToken ct = default, string? forceTool = null)
        {
            var reply = brain._engineReply;
            var started = Stopwatch.GetTimestamp();
            long first = -1;
            ChatUsage? usage = null;
            var finished = false;
            try
            {
                await foreach (var delta in brain._chat.StreamAsync(messages, tools, tag, ct, forceTool))
                {
                    if (delta is UsageDelta used)
                        usage = used.Usage;
                    else if (first < 0)
                        first = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (delta is ToolCallsDelta)
                        finished = true;   // the engine reads no further than the call it asked for
                    yield return delta;
                }
                finished = true;
            }
            finally
            {
                if (reply is not null)
                {
                    brain.AddRequestStep(reply, reply.Rounds, started, first, usage, finished);
                    reply.Rounds++;
                }
            }
        }
    }

    private sealed class RecordedData(ConversationBrain brain, IDataAccess inner) : IDataAccess
    {
        public async Task<QueryResult> QueryAsync(DataQuery query, IReadOnlyDictionary<string, string?> values, string tag, CancellationToken ct)
        {
            var reply = brain._engineReply;
            var started = Stopwatch.GetTimestamp();
            var result = await inner.QueryAsync(query, values, tag, ct);
            if (reply is not null)
            {
                var line = $"lookup {query.Name}: {(result.Ok ? $"{result.Rows.Count} row(s)" : "failed")}";
                reply.AddStep(new BrainStep("lookup", started, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, line, Rows: result.Ok ? result.Rows.Count : null));
                // only the query's name is kept: the values may be a caller's own words and the rows are the client's data
                lock (reply.Tools)
                    reply.Tools.Add(new ToolTrace("lookup", BrainTools.Json(new { query = query.Name }), "{}", line));
            }
            return result;
        }

        public Task<InsertResult> InsertAsync(string connection, string table, IReadOnlyDictionary<string, object?> columns, string tag, CancellationToken ct) =>
            inner.InsertAsync(connection, table, columns, tag, ct);
        public string Describe(string connection) => inner.Describe(connection);
    }
}
