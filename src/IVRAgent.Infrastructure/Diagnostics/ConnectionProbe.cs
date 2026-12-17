using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace IVRAgent.Infrastructure.Diagnostics;

// One connection of ConnectionStrings as the probe found it: whether it opened, how long that took, which database it is, and whether this login may write in it.
// Never holds the connection string or its credentials.
public sealed record ConnectionProbeResult(string Name, bool Reachable, long Ms, string Database, bool? CanWrite, string Detail);

// Opens each named connection once at start-up and says so in the log (one CONNECTION line each), so a wrong or unreachable database is the first thing seen and not a
// failed lookup in the middle of a call. A connection that is not set is not listed (ConfigCheck says that). Nothing is read from a table: the probe asks the server
// only for the database name and for the login's permission to write there. The application only READS a client's database (ConnectionStrings:Projects); a login that can write
// is allowed but said, because a read-only login is the safer one.
public sealed class ConnectionProbe
{
    private readonly IConfiguration _config;
    private readonly ILogger<ConnectionProbe> _logger;

    public ConnectionProbe(IConfiguration config, ILogger<ConnectionProbe> logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ConnectionProbeResult>> RunAsync(CancellationToken ct = default)
    {
        var entries = _config.GetSection("ConnectionStrings").GetChildren().Where(c => !string.IsNullOrWhiteSpace(c.Value)).ToList();
        var results = await Task.WhenAll(entries.Select(e => ProbeAsync(e.Key, e.Value!, ct)));   // an unreachable one must not hold the others up
        return results.Select(Log).ToList();
    }

    private static async Task<ConnectionProbeResult> ProbeAsync(string name, string connectionString, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("SELECT DB_NAME(), CAST(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT') AS int)", connection) { CommandTimeout = 5 };
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var database = reader.IsDBNull(0) ? builder.InitialCatalog : reader.GetString(0);
            var canWrite = !reader.IsDBNull(1) && reader.GetInt32(1) == 1;
            return new ConnectionProbeResult(name, true, watch.ElapsedMilliseconds, $"{database} on {builder.DataSource}", canWrite, "");
        }
        catch (Exception ex) when (ex is SqlException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            // the first line of the message only: it names the problem (login failed, server not found), never the connection string
            var first = ex.Message.Split('\n')[0].Trim();
            return new ConnectionProbeResult(name, false, watch.ElapsedMilliseconds, "", null, first.Length <= 200 ? first : first[..200]);
        }
    }

    private ConnectionProbeResult Log(ConnectionProbeResult r)
    {
        if (!r.Reachable)
            _logger.LogWarning("CONNECTION {Name} is not reachable ({Ms} ms): {Detail}", r.Name, r.Ms, r.Detail);
        else
            _logger.LogInformation("CONNECTION {Name} is reachable: database {Database} ({Ms} ms), this login {Writes}", r.Name, r.Database, r.Ms,
                r.CanWrite == true ? "can write there" : "can only read there");
        return r;
    }
}
