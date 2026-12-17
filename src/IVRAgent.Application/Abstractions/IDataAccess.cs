namespace IVRAgent.Application.Abstractions;

// The ONE common way the agent reads and writes a database. A flow says WHAT (a named, read-only SELECT with parameters; the
// table and columns of a saved request), this says HOW: it checks, binds the parameters, runs, limits and reports. Nothing in
// it knows a business: another flow, another query, no new code.
//
// The caller's words only ever travel as PARAMETER VALUES, never as part of the SQL text.
public interface IDataAccess
{
    // Runs one read-only SELECT. Never throws for a database problem: the result says what went wrong.
    // values: the value of each @parameter of the query (null = SQL NULL).
    Task<QueryResult> QueryAsync(DataQuery query, IReadOnlyDictionary<string, string?> values, string tag, CancellationToken ct);

    // Inserts ONE row. Table and column names must be plain identifiers (checked); the values are parameters.
    Task<InsertResult> InsertAsync(string connection, string table, IReadOnlyDictionary<string, object?> columns, string tag, CancellationToken ct);

    // Inserts several rows into one table in ONE transaction (all or none). Every row has the same columns. The default is one insert after another.
    async Task<InsertResult> InsertManyAsync(string connection, string table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string tag, CancellationToken ct)
    {
        long ms = 0;
        foreach (var row in rows)
        {
            var result = await InsertAsync(connection, table, row, tag, ct);
            if (!result.Ok)
                return result;
            ms += result.Ms;
        }
        return new InsertResult(true, null, ms);
    }

    // Changes the columns of the row (or rows) whose key column has this value: UPDATE table SET column = value ... WHERE keyColumn = keyValue. Names must be plain
    // identifiers (checked); every value is a parameter. Rows says how many rows it changed. The default is "not supported": a data layer says so by overriding it.
    Task<UpdateResult> UpdateAsync(string connection, string table, IReadOnlyDictionary<string, object?> set, string keyColumn, object keyValue, string tag, CancellationToken ct) =>
        Task.FromResult(new UpdateResult(false, "this data layer cannot update a row", 0, 0));

    // Changes the columns of every row that matches ALL the conditions: UPDATE table SET ... WHERE column = value AND ... (a null value in "where" means IS NULL). Rows says how many
    // rows it changed: 0 means nothing matched, which is how a caller finds out that someone else got there first (an optimistic claim). A value in "set" that is an Increment adds to
    // the column instead of replacing it. At least one condition is required (never an unconditional update). The default is "not supported".
    Task<UpdateResult> UpdateWhereAsync(string connection, string table, IReadOnlyDictionary<string, object?> set, IReadOnlyDictionary<string, object?> where, string tag, CancellationToken ct) =>
        Task.FromResult(new UpdateResult(false, "this data layer cannot update a row", 0, 0));

    // Inserts rows of SEVERAL tables of one connection in ONE transaction: all or none (a later insert may refer to an earlier one). The default is one insert after another, which
    // is not atomic: a data layer that has transactions overrides it (SqlDataAccess does) and says so with SupportsAtomicInserts.
    bool SupportsAtomicInserts => false;

    async Task<InsertResult> InsertAtomicAsync(string connection, IReadOnlyList<RowInsert> inserts, string tag, CancellationToken ct)
    {
        long ms = 0;
        foreach (var insert in inserts)
        {
            var result = await InsertAsync(connection, insert.Table, insert.Columns, tag, ct);
            if (!result.Ok)
                return result;
            ms += result.Ms;
        }
        return new InsertResult(true, null, ms);
    }

    // Deletes up to batchSize rows of the table whose date column is older than "before" (UTC): DELETE TOP (n) FROM table WHERE column < before. Rows says how many it deleted, so a
    // caller repeats until a batch comes back short. The table and the column must be plain names. The default is "not supported".
    Task<UpdateResult> DeleteOlderAsync(string connection, string table, string dateColumn, DateTimeOffset before, int batchSize, string tag, CancellationToken ct) =>
        Task.FromResult(new UpdateResult(false, "this data layer cannot delete rows", 0, 0));

    // Where a named connection leads to, for logs (never a password)
    string Describe(string connection);
}

// One row to insert into a table (see InsertAtomicAsync)
public sealed record RowInsert(string Table, IReadOnlyDictionary<string, object?> Columns);

// A value of UpdateWhereAsync's "set" that ADDS to the column instead of replacing it: [column] = [column] + By
public sealed record Increment(int By = 1);

// name: for the log. likeParameters: parameters that are matched with LIKE, so the value is wrapped in % % (and its own % _ [ escaped).
// MaxCellChars: a text longer than this is cut (with "...") because a lookup's rows are read aloud; the default suits that. A reader of whole stored documents (a saved transcript)
// asks for more.
public sealed record DataQuery(string Name, string Connection, string Sql, int MaxRows = 5, int TimeoutSeconds = 5, IReadOnlySet<string>? LikeParameters = null, int MaxCellChars = 300);

public sealed record QueryResult(bool Ok, string? Error, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows, bool Truncated, long Ms)
{
    public static QueryResult Failed(string error, long ms = 0) => new(false, error, [], [], false, ms);
}

public sealed record InsertResult(bool Ok, string? Error, long Ms);

public sealed record UpdateResult(bool Ok, string? Error, int Rows, long Ms);

// What the agent knows about this call that a flow can use as a value: {callSid}, {callerNumber}, {calledNumber}
public sealed record CallContext(string Tag, string CallSid, string? CallerNumber, string? CalledNumber)
{
    public static readonly IReadOnlyList<string> Names = ["callSid", "callerNumber", "calledNumber"];

    // Values a query may compare with but nothing may write or say: never a placeholder of a saved request, a prefill or a line (Agent:Passcode)
    public static readonly IReadOnlyList<string> SecretNames = ["sharedPasscode"];

    // The passcode every caller verifies with for now (Agent:Passcode): @sharedPasscode in a verifying query. Empty: no value, so nobody verifies with it.
    public string? SharedPasscode { get; init; }

    // The realms whose recognising queries run (Agent:RecognizeNumberFrom); empty: all of them
    public IReadOnlyList<string> RecognizeFrom { get; init; } = [];

    // A recognising query that fails or does not answer in this time is tried again, this many times in all (Agent:RecognitionTries, Agent:RecognitionTryMs).
    // An answer with no row is an answer: it is not asked again.
    public int RecognitionTries { get; init; } = 3;
    public int RecognitionTryMs { get; init; } = 1000;

    public bool Recognises(string? realm) =>
        RecognizeFrom.Count == 0 || string.IsNullOrWhiteSpace(realm) || RecognizeFrom.Contains(realm.Trim(), StringComparer.OrdinalIgnoreCase);

    public string? Value(string name) => name switch
    {
        "callSid" => CallSid,
        "callerNumber" => CallerNumber,
        "calledNumber" => CalledNumber,
        "sharedPasscode" => string.IsNullOrWhiteSpace(SharedPasscode) ? null : SharedPasscode.Trim(),
        _ => null,
    };
}
