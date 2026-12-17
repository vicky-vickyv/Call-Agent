using System.Text.Json;
using Microsoft.Extensions.Options;

namespace IVRAgent.Voice.Flows;

public sealed record FlowProblem(string File, IReadOnlyList<string> Errors);

// Where the brain finds the flows (the tests and the text endpoint use fakes of this)
public interface IFlowLookup
{
    Flow? Get(string name);

    // The flow a call gets when nothing says otherwise (Agent:DefaultFlow); null when it is not loaded (a call is then not answered)
    Flow? Default { get; }

    IReadOnlyList<string> Names { get; }
}

// Loads every *.flow.json in the Flows folder, checks it (FlowValidator) and keeps the valid ones. The folder
// is watched: save a file while the app runs and the NEXT call uses the new version, no restart. A file that
// becomes invalid is not loaded; the last good version of it stays in use and the log says what is wrong.
//
//   Flows/front_desk.flow.json          one flow each
//   Flows/tracking_desk.knowledge.md    optional long text a flow points to with "knowledgeFile"
//
// A call takes its flow when it starts and keeps it (a call in progress is not changed by an edit).
public sealed class FlowStore : IFlowLookup, IDisposable
{
    public const string Suffix = ".flow.json";

    private sealed record Snapshot(IReadOnlyDictionary<string, Flow> Flows, IReadOnlyList<FlowProblem> Problems);

    private readonly string _folder;
    private readonly string _defaultName;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, (Flow Flow, string Agent)> _lastGood = new(StringComparer.OrdinalIgnoreCase);
    private volatile Snapshot _snapshot = new(new Dictionary<string, Flow>(), []);
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private bool _warnedNoDefault;
    private bool _warnedNoFolder;
    private volatile string? _agentName;   // Agent:Name: the name of every flow that sets none
    private IDisposable? _nameWatch;

    public FlowStore(IOptionsMonitor<AgentOptions> options, IWebHostEnvironment env, ILogger<FlowStore> logger)
        : this(Resolve(options.CurrentValue.FlowsFolder, env.ContentRootPath), options.CurrentValue.DefaultFlow, logger, watch: true, options.CurrentValue.Name)
    {
        // the agent's name is a setting people change: a new one reloads the flows, so the next call answers with it
        _nameWatch = options.OnChange(changed =>
        {
            if (string.Equals(changed.Name?.Trim(), _agentName?.Trim(), StringComparison.Ordinal))
                return;
            _agentName = changed.Name;
            _logger.LogInformation("FLOWS the agent's name changed (Agent:Name): reloading the flows");
            Reload();
        });
    }

    // agentName: Agent:Name
    public FlowStore(string folder, string defaultName, ILogger logger, bool watch, string? agentName = null)
    {
        _folder = folder;
        _defaultName = defaultName;
        _logger = logger;
        _agentName = agentName;
        Reload();
        if (watch && Directory.Exists(_folder))
            StartWatching();
    }

    private static string Resolve(string folder, string contentRoot) =>
        Path.IsPathRooted(folder) ? folder : Path.Combine(contentRoot, folder);

    public string Folder => _folder;
    public string DefaultName => _defaultName;
    public IReadOnlyList<FlowProblem> Problems => _snapshot.Problems;
    public IReadOnlyList<string> Names => _snapshot.Flows.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    public Flow? Get(string name) =>
        !string.IsNullOrWhiteSpace(name) && _snapshot.Flows.TryGetValue(name.Trim(), out var flow) ? flow : null;

    public Flow? Default
    {
        get
        {
            if (Get(_defaultName) is { } flow)
                return flow;
            if (!_warnedNoDefault)
            {
                _warnedNoDefault = true;
                _logger.LogError("FLOWS the default flow \"{Default}\" (Agent:DefaultFlow) is not loaded, so calls it should answer are not answered. Fix or create {Folder}\\{Default}{Suffix}",
                    _defaultName, _folder, _defaultName, Suffix);
            }
            return null;
        }
    }

    // ── loading ───────────────────────────────────────────────────────────────

    public void Reload()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_folder))
            {
                if (!_warnedNoFolder)
                    _logger.LogWarning("FLOWS the folder {Folder} does not exist: no flows loaded", _folder);
                _warnedNoFolder = true;
                _snapshot = new Snapshot(new Dictionary<string, Flow>(), []);
                return;
            }
            _warnedNoFolder = false;

            var candidates = new Dictionary<string, (Flow Flow, string File)>(StringComparer.OrdinalIgnoreCase);
            var problems = new List<FlowProblem>();
            var files = Directory.GetFiles(_folder, "*" + Suffix).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var path in files)
            {
                var file = Path.GetFileName(path);
                var errors = new List<string>();
                var flow = Load(path, file, errors);
                if (flow is not null)
                {
                    if (candidates.TryGetValue(flow.Agent, out var other))
                        errors.Add($"the name \"{flow.Agent}\" is already used by {other.File}");
                    else
                        candidates[flow.Agent] = (flow, file);
                }
                if (errors.Count > 0)
                    problems.Add(new FlowProblem(file, errors));
            }

            // hand-offs must lead somewhere: drop what points at nothing, and what pointed at what was dropped
            bool dropped;
            do
            {
                dropped = false;
                var all = candidates.ToDictionary(c => c.Key, c => c.Value.Flow, StringComparer.OrdinalIgnoreCase);
                foreach (var (agent, entry) in candidates.ToList())
                {
                    var linkErrors = FlowValidator.ValidateLinks(entry.Flow, all);
                    if (linkErrors.Count == 0)
                        continue;
                    candidates.Remove(agent);
                    problems.Add(new FlowProblem(entry.File, linkErrors));
                    dropped = true;
                }
            }
            while (dropped);

            // a file that is invalid now keeps the version that last worked
            var current = candidates.Values.Select(c => c.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var problem in problems)
            {
                if (current.Contains(problem.File) || !_lastGood.TryGetValue(problem.File, out var previous) || candidates.ContainsKey(previous.Agent))
                    continue;
                candidates[previous.Agent] = (previous.Flow, problem.File);
                _logger.LogWarning("FLOWS {File} cannot be used, so the previous version of \"{Agent}\" stays in use", problem.File, previous.Agent);
            }

            foreach (var key in _lastGood.Keys.Where(k => !files.Any(f => Path.GetFileName(f).Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
                _lastGood.Remove(key);   // the file was deleted
            foreach (var (agent, entry) in candidates)
                if (!problems.Any(p => p.File.Equals(entry.File, StringComparison.OrdinalIgnoreCase)))
                    _lastGood[entry.File] = (entry.Flow, agent);

            foreach (var problem in problems)
                foreach (var error in problem.Errors)
                    _logger.LogError("FLOWS {File} cannot be used: {Error}", problem.File, error);

            _snapshot = new Snapshot(candidates.ToDictionary(c => c.Key, c => c.Value.Flow, StringComparer.OrdinalIgnoreCase), problems);
            _logger.LogInformation("FLOWS loaded {Count}: {Names} (default: {Default}){Invalid}",
                candidates.Count, string.Join(", ", Names), _defaultName,
                problems.Count == 0 ? "" : $"; {problems.Count} file(s) with problems, see the lines above");
        }
    }

    private Flow? Load(string path, string file, List<string> errors)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (IOException ex)
        {
            errors.Add($"the file cannot be read right now: {ex.Message}");
            return null;
        }

        Flow flow;
        try
        {
            flow = Flow.Parse(json, _agentName);
        }
        catch (JsonException ex)
        {
            errors.Add($"this is not a valid flow: {ex.Message}");
            return null;
        }

        // a longer text can live in a file next to the flow
        if (!string.IsNullOrWhiteSpace(flow.KnowledgeFile))
        {
            var folder = Path.GetFullPath(_folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(_folder, flow.KnowledgeFile));
            if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                errors.Add($"knowledgeFile \"{flow.KnowledgeFile}\" must be inside the Flows folder");
            else if (!File.Exists(full))
                errors.Add($"knowledgeFile \"{flow.KnowledgeFile}\" does not exist");
            else
            {
                try
                {
                    flow.Knowledge = $"{flow.Knowledge}\n{File.ReadAllText(full)}".Trim();
                }
                catch (IOException ex)
                {
                    errors.Add($"knowledgeFile \"{flow.KnowledgeFile}\" cannot be read right now: {ex.Message}");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(flow.Knowledge) && errors.Count == 0)
            errors.Add("there is no information: write it in \"knowledge\" or \"knowledgeFile\" (the agent says nothing beyond it)");

        errors.AddRange(FlowValidator.Validate(flow, file[..^Suffix.Length]));
        var distinct = errors.Distinct().ToList();
        errors.Clear();
        errors.AddRange(distinct);
        return errors.Count == 0 ? flow : null;
    }

    // ── watching ──────────────────────────────────────────────────────────────

    private void StartWatching()
    {
        _debounce = new Timer(_ =>
        {
            try
            {
                Reload();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FLOWS reloading failed");
            }
        });

        _watcher = new FileSystemWatcher(_folder)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        // editors save in several steps: wait until the folder has been quiet for a moment
        FileSystemEventHandler changed = (_, _) => _debounce.Change(400, Timeout.Infinite);
        _watcher.Changed += changed;
        _watcher.Created += changed;
        _watcher.Deleted += changed;
        _watcher.Renamed += (_, _) => _debounce.Change(400, Timeout.Infinite);
    }

    public void Dispose()
    {
        _nameWatch?.Dispose();
        _watcher?.Dispose();
        _debounce?.Dispose();
    }
}
