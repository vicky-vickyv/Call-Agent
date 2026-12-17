namespace IVRAgent.Voice.Brain;

// What belongs to the CALL, whichever flow it is in: what the number says about the caller (known, never verified), how many times each verifying
// query missed (a new flow gives no new tries), and the words the speech recogniser listens for. Nothing a flow looked up or verified is here.
public sealed class CallIdentity
{
    internal readonly object Gate = new();
    internal readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string, int> Misses = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> Keyterms = [];

    public event Action<IReadOnlyList<string>>? KeytermsChanged;

    // The number is on file somewhere (for the call's record)
    internal bool AnyKnown
    {
        get
        {
            lock (Gate)
                return Known.Count > 0;
        }
    }

    // The named values, for the application's own lines
    internal Dictionary<string, string> Values(IReadOnlySet<string> names)
    {
        lock (Gate)
            return Known.Where(k => names.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
    }

    internal void RaiseKeyterms(IReadOnlyList<string> all) => KeytermsChanged?.Invoke(all);

    internal void Clear()
    {
        lock (Gate)
        {
            Known.Clear();
            Misses.Clear();
            Keyterms.Clear();
        }
    }
}

// What the lookups of ONE FLOW in one call have learned: the values its verifying query remembered, the rows, the figures and names it may say, and what is
// in hand. The call's own (CallIdentity) is shared with the other flows' states. Used from the reply task and the event loop.
public sealed class LookupState(CallIdentity? identity = null)
{
    private readonly Dictionary<string, string> _held = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly CallIdentity _call = identity ?? new CallIdentity();
    private readonly Dictionary<string, string> _remembered = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string> Remembered
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, string>(_remembered, StringComparer.OrdinalIgnoreCase);
        }
    }

    // The names of the call's identity this flow may use (null: all). Set by the application from the flow's definition, never by a model.
    internal IReadOnlySet<string>? Scope { get; set; }

    private bool InScope(string name) => Scope is null || Scope.Contains(name);

    // What the call recognised the caller by (the number), as far as it is this flow's: known, not verified
    public IReadOnlyDictionary<string, string> Known
    {
        get
        {
            lock (_call.Gate)
                return _call.Known.Where(k => InScope(k.Key)).ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
        }
    }

    // What the call is about (a flow query's "holds": the quote the caller asked about): the value of an argument of the last lookup that found something. Shown to the model as "in hand".
    public IReadOnlyDictionary<string, string> Held
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, string>(_held, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Hold(string key, string value)
    {
        var clean = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0)
            return;
        lock (_gate)
            _held[key] = clean.Length <= 60 ? clean : clean[..60];
    }

    // A value a verifying query remembered, else one the call recognised
    public bool TryGet(string name, out string value)
    {
        lock (_gate)
            if (_remembered.TryGetValue(name, out value!))
                return true;
        lock (_call.Gate)
        {
            if (InScope(name))
                return _call.Known.TryGetValue(name, out value!);
            value = null!;
            return false;
        }
    }

    public void SetKnown(IEnumerable<KeyValuePair<string, string>> values)
    {
        lock (_call.Gate)
            foreach (var (key, value) in values)
                _call.Known[key] = value;
    }

    public void Remember(IEnumerable<KeyValuePair<string, string>> values)
    {
        lock (_gate)
            foreach (var (key, value) in values)
                _remembered[key] = value;
    }

    public int Misses(string query)
    {
        lock (_call.Gate)
            return _call.Misses.GetValueOrDefault(query);
    }

    // What this call's lookups have answered, by query and values: the same lookup asked again is answered from here (no database, no wait), and the rows are kept in the
    // model's prompt for the rest of the call. Latest first when the prompt is filled.
    public sealed record LookedUp(string Name, string RowsJson, string ResultJson)
    {
        // The rows as the prompt shows them: the column names once, then each row's values. A list of objects repeats every name on every row, about twice as long: key 1's
        // seven prefetched results did not fit in PromptChars, the oldest (the issues) was dropped and the model said "0 issues" (live test, 2026-11-13).
        public string PromptRows { get; } = Compact(RowsJson);

        private static string Compact(string rowsJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(rowsJson);
                var rows = doc.RootElement;
                if (rows.ValueKind != System.Text.Json.JsonValueKind.Array || rows.GetArrayLength() == 0 || rows[0].ValueKind != System.Text.Json.JsonValueKind.Object)
                    return rowsJson;
                var columns = rows[0].EnumerateObject().Select(p => p.Name).ToList();
                var values = new List<List<string?>>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != System.Text.Json.JsonValueKind.Object || !row.EnumerateObject().Select(p => p.Name).SequenceEqual(columns))
                        return rowsJson;   // rows of different shapes: kept as they are
                    values.Add(row.EnumerateObject().Select(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Null ? null : p.Value.ToString()).ToList());
                }
                return System.Text.Json.JsonSerializer.Serialize(new { columns, rows = values });
            }
            catch (System.Text.Json.JsonException)
            {
                return rowsJson;
            }
        }
    }

    public const int PromptChars = 9000;

    // A query without arguments whose rows the prompt already holds: it is not offered to the model again (the schema and the prompt's list both say so)
    public static bool Holds(IReadOnlyList<LookedUp> held, Flows.FlowQuery query) =>
        query.Args.Count == 0 && held.Any(l => l.Name.Equals(query.Name, StringComparison.OrdinalIgnoreCase));   // how much of these rows is kept in the prompt (the oldest go first)

    // A query that needs a value only a recognised number gives (a "know" of the flow's queries, known_user_id) which this call does not have: it can never run in
    // this call, so it is not offered (schema and prompt). Seen live on key 1: an unknown number was asked "Please say your passcode" for a check that could not work.
    public static bool NeedsUnknown(Flows.Flow flow, Flows.FlowQuery query, IReadOnlyDictionary<string, string>? known)
    {
        var knowable = flow.Queries.SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return IVRAgent.Application.Abstractions.SqlGuard.Parameters(query.Sql).Any(p => knowable.Contains(p) && (known is null || !known.ContainsKey(p)));
    }

    // A query that can never run in this call: it needs a value only a recognised number gives, or a value only a verification gives when that verification
    // itself needs such a number (a stranger on key 1 or key 4: every lookup of the caller's data). It is not offered (schema and prompt).
    public static bool CannotRun(Flows.Flow flow, Flows.FlowQuery query, IReadOnlyDictionary<string, string>? known, IReadOnlyDictionary<string, string>? remembered)
    {
        if (NeedsUnknown(flow, query, known))
            return true;
        foreach (var p in IVRAgent.Application.Abstractions.SqlGuard.Parameters(query.Sql))
            if ((remembered is null || !remembered.ContainsKey(p))
                && flow.Queries.FirstOrDefault(v => !ReferenceEquals(v, query) && v.Remember.ContainsKey(p)) is { } verifier && NeedsUnknown(flow, verifier, known))
                return true;
        return false;
    }

    // A verifying query (one that remembers values) whose values the call already holds: the caller is verified, so it is no longer offered (schema and prompt)
    public static bool Verified(Flows.FlowQuery query, IReadOnlyDictionary<string, string>? remembered) =>
        query.Remember.Count > 0 && remembered is { Count: > 0 } && query.Remember.Keys.All(remembered.ContainsKey);

    private readonly Dictionary<string, LookedUp> _results = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _resultOrder = [];

    public void PutResult(string key, string name, string rowsJson, string resultJson)
    {
        lock (_gate)
        {
            if (!_results.ContainsKey(key))
                _resultOrder.Add(key);
            _results[key] = new LookedUp(name, rowsJson, resultJson);
        }
    }

    // Every row this call's lookups of that query gave (prefetched or asked for), oldest first: for ListFollowUps, which reads the ranked lists they hold
    public IReadOnlyList<IReadOnlyDictionary<string, string?>> RowsOf(string name)
    {
        var rows = new List<IReadOnlyDictionary<string, string?>>();
        lock (_gate)
            foreach (var key in _resultOrder.Where(k => _results[k].Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (System.Text.Json.JsonSerializer.Deserialize<List<Dictionary<string, string?>>>(_results[key].RowsJson) is { } parsed)
                        rows.AddRange(parsed);
                }
                catch (System.Text.Json.JsonException)
                {
                    // rows of another shape: not a list this can read
                }
            }
        return rows;
    }

    public bool TryGetResult(string key, out LookedUp result)
    {
        lock (_gate)
            return _results.TryGetValue(key, out result!);
    }

    // The rows to keep in the prompt: the newest of each query, newest last, as many as fit in maxChars (the oldest are dropped first)
    public IReadOnlyList<LookedUp> ForPrompt(int maxChars)
    {
        lock (_gate)
        {
            var latest = new List<LookedUp>();
            foreach (var key in Enumerable.Reverse(_resultOrder))
                if (!latest.Any(l => l.Name.Equals(_results[key].Name, StringComparison.OrdinalIgnoreCase)))
                    latest.Insert(0, _results[key]);
            while (latest.Count > 0 && latest.Sum(l => l.Name.Length + l.PromptRows.Length + 6) > maxChars)
                latest.RemoveAt(0);
            return latest;
        }
    }

    // The lookups this call has answered whose rows did NOT fit in the prompt (ForPrompt dropped them): the prompt names them, so the model asks for them again
    // instead of taking their absence for "none"
    public IReadOnlyList<string> NotInPrompt(int maxChars)
    {
        var shown = ForPrompt(maxChars).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
            return _results.Values.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !shown.Contains(n)).ToList();
    }

    // The figures the lookups of this flow have given (every number in their rows): what the agent may say about a caller's data. Kept for the whole call.
    private readonly HashSet<decimal> _facts = [];

    public void AddFacts(IEnumerable<decimal> numbers)
    {
        lock (_gate)
            foreach (var number in numbers)
                _facts.Add(number);
    }

    // The words of those same lookups (lower case): the names the agent may say about the data (NameWatch)
    private readonly HashSet<string> _words = [];

    public void AddWords(IEnumerable<string> words)
    {
        lock (_gate)
            foreach (var word in words)
                _words.Add(word);
    }

    public IReadOnlySet<string> Words
    {
        get
        {
            lock (_gate)
                return _words.ToHashSet();
        }
    }

    public IReadOnlyCollection<decimal> Facts
    {
        get
        {
            lock (_gate)
                return _facts.ToList();
        }
    }

    // Words from the rows of this call's lookups that the speech recogniser should listen for (a flow query's "keyterms": the project names, say). Raised with all of them
    // each time a new one is added, outside the lock.
    public void AddKeyterms(IEnumerable<string> terms)
    {
        List<string> all;
        lock (_call.Gate)
        {
            var added = false;
            foreach (var term in terms.Select(t => t.Trim()).Where(t => t.Length > 0))
                if (!_call.Keyterms.Contains(term, StringComparer.OrdinalIgnoreCase))
                {
                    _call.Keyterms.Add(term);
                    added = true;
                }
            if (!added)
                return;
            all = [.. _call.Keyterms];
        }
        _call.RaiseKeyterms(all);
    }

    public event Action<IReadOnlyList<string>>? KeytermsChanged
    {
        add => _call.KeytermsChanged += value;
        remove => _call.KeytermsChanged -= value;
    }

    // The call is over: nothing this flow learned is kept
    internal void Clear()
    {
        lock (_gate)
        {
            _remembered.Clear();
            _held.Clear();
            _results.Clear();
            _resultOrder.Clear();
            _facts.Clear();
            _words.Clear();
        }
    }

    // Wrong verification attempts in all, for the call's history (a count)
    public int TotalMisses
    {
        get
        {
            lock (_call.Gate)
                return _call.Misses.Values.Sum();
        }
    }

    public int AddMiss(string query)
    {
        lock (_call.Gate)
            return _call.Misses[query] = _call.Misses.GetValueOrDefault(query) + 1;
    }
}
