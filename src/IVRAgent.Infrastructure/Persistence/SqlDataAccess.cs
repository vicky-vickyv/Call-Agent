using System.Diagnostics;
using System.Globalization;
using IVRAgent.Application.Abstractions;
using Microsoft.Data.SqlClient;

namespace IVRAgent.Infrastructure.Persistence;

// SQL Server behind IDataAccess. A connection is NAMED (ConnectionStrings:<name> in the settings); a flow only ever says the name.
public sealed class SqlDataAccess : IDataAccess
{
    private readonly IConfiguration _config;
    private readonly ILogger _logger;

    public SqlDataAccess(IConfiguration config, ILogger<SqlDataAccess> logger)
    {
        _config = config;
        _logger = logger;
    }

    public string Describe(string connection)
    {
        var text = _config.GetConnectionString(connection);
        if (string.IsNullOrWhiteSpace(text))
            return $"connection \"{connection}\" (not set)";
        try
        {
            var builder = new SqlConnectionStringBuilder(text);
            return $"database {builder.InitialCatalog} on {builder.DataSource}";
        }
        catch (ArgumentException)
        {
            return $"connection \"{connection}\"";
        }
    }

    public async Task<QueryResult> QueryAsync(DataQuery query, IReadOnlyDictionary<string, string?> values, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var problems = SqlGuard.CheckSelect(query.Sql);
        if (problems.Count > 0)
            return Fail(tag, query, $"the query is not allowed: {problems[0]}", watch);   // checked again here: nothing unchecked ever runs
        if (_config.GetConnectionString(query.Connection) is not { Length: > 0 } connectionString)
            return Fail(tag, query, $"there is no connection named \"{query.Connection}\" (ConnectionStrings:{query.Connection})", watch);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(query.Sql, connection) { CommandTimeout = Math.Clamp(query.TimeoutSeconds, 1, 60) };
            var given = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
            foreach (var name in SqlGuard.Parameters(query.Sql))
            {
                if (!given.TryGetValue(name, out var value))
                    return Fail(tag, query, $"no value was given for @{name}", watch);
                var like = query.LikeParameters?.Contains(name) == true;
                command.Parameters.Add(new SqlParameter("@" + name, System.Data.SqlDbType.NVarChar, 4000)
                {
                    Value = value is null ? DBNull.Value : like ? "%" + EscapeLike(value.Trim()) + "%" : value,
                });
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<IReadOnlyDictionary<string, string?>>();
            var truncated = false;
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count >= query.MaxRows)
                {
                    truncated = true;
                    break;
                }
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < columns.Count; i++)
                    row[columns[i]] = reader.IsDBNull(i) ? null : Format(reader.GetValue(i), Math.Clamp(query.MaxCellChars, 20, 1_000_000));
                rows.Add(row);
            }

            _logger.LogInformation("DATA [{Tag}] query {Name}: {Rows} row(s){More} in {Ms} ms", tag, query.Name, rows.Count, truncated ? " (more exist)" : "", watch.ElapsedMilliseconds);
            return new QueryResult(true, null, columns, rows, truncated, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(tag, query, ex.Message, watch);
        }
    }

    public async Task<InsertResult> InsertAsync(string connection, string table, IReadOnlyDictionary<string, object?> columns, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!SqlGuard.IsTableName(table) || columns.Count == 0 || !columns.Keys.All(SqlGuard.IsIdentifier))
            return FailInsert(tag, table, "the table or a column name is not a plain name", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailInsert(tag, table, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            var names = columns.Keys.ToList();
            var sql = $"INSERT INTO {SqlGuard.QuoteTable(table)} ({string.Join(", ", names.Select(n => $"[{n}]"))}) VALUES ({string.Join(", ", names.Select((_, i) => "@p" + i))})";
            await using var command = new SqlCommand(sql, cn) { CommandTimeout = 10 };
            for (var i = 0; i < names.Count; i++)
                command.Parameters.AddWithValue("@p" + i, columns[names[i]] ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(ct);

            _logger.LogInformation("DATA [{Tag}] saved a row in {Table} ({Columns} columns) in {Ms} ms", tag, table, names.Count, watch.ElapsedMilliseconds);
            return new InsertResult(true, null, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailInsert(tag, table, ex.Message, watch);
        }
    }

    public async Task<InsertResult> InsertManyAsync(string connection, string table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (rows.Count == 0)
            return new InsertResult(true, null, 0);
        var names = rows[0].Keys.ToList();
        if (!SqlGuard.IsTableName(table) || names.Count == 0 || !names.All(SqlGuard.IsIdentifier) || rows.Any(r => r.Count != names.Count || !names.All(r.ContainsKey)))
            return FailInsert(tag, table, "the table or a column name is not a plain name, or the rows do not have the same columns", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailInsert(tag, table, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            await using var transaction = (SqlTransaction)await cn.BeginTransactionAsync(ct);
            var sql = $"INSERT INTO {SqlGuard.QuoteTable(table)} ({string.Join(", ", names.Select(n => $"[{n}]"))}) VALUES ({string.Join(", ", names.Select((_, i) => "@p" + i))})";
            foreach (var row in rows)
            {
                await using var command = new SqlCommand(sql, cn, transaction) { CommandTimeout = 10 };
                for (var i = 0; i < names.Count; i++)
                    command.Parameters.AddWithValue("@p" + i, row[names[i]] ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);

            _logger.LogInformation("DATA [{Tag}] saved {Rows} rows in {Table} ({Columns} columns) in {Ms} ms", tag, rows.Count, table, names.Count, watch.ElapsedMilliseconds);
            return new InsertResult(true, null, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailInsert(tag, table, ex.Message, watch);
        }
    }

    public async Task<UpdateResult> UpdateAsync(string connection, string table, IReadOnlyDictionary<string, object?> set, string keyColumn, object keyValue, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!SqlGuard.IsTableName(table) || set.Count == 0 || !set.Keys.All(SqlGuard.IsIdentifier) || !SqlGuard.IsIdentifier(keyColumn) || set.ContainsKey(keyColumn))
            return FailUpdate(tag, table, "the table or a column name is not a plain name, or nothing is set", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailUpdate(tag, table, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            var names = set.Keys.ToList();
            var sql = $"UPDATE {SqlGuard.QuoteTable(table)} SET {string.Join(", ", names.Select((n, i) => $"[{n}] = @p{i}"))} WHERE [{keyColumn}] = @key";
            await using var command = new SqlCommand(sql, cn) { CommandTimeout = 10 };
            for (var i = 0; i < names.Count; i++)
                command.Parameters.AddWithValue("@p" + i, set[names[i]] ?? DBNull.Value);
            command.Parameters.AddWithValue("@key", keyValue);
            var rows = await command.ExecuteNonQueryAsync(ct);

            _logger.LogInformation("DATA [{Tag}] changed {Rows} row(s) in {Table} ({Columns} columns) in {Ms} ms", tag, rows, table, names.Count, watch.ElapsedMilliseconds);
            return new UpdateResult(true, null, rows, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailUpdate(tag, table, ex.Message, watch);
        }
    }

    public async Task<UpdateResult> UpdateWhereAsync(string connection, string table, IReadOnlyDictionary<string, object?> set, IReadOnlyDictionary<string, object?> where, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!SqlGuard.IsTableName(table) || set.Count == 0 || where.Count == 0 || !set.Keys.All(SqlGuard.IsIdentifier) || !where.Keys.All(SqlGuard.IsIdentifier))
            return FailUpdate(tag, table, "the table or a column name is not a plain name, or nothing is set, or there is no condition", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailUpdate(tag, table, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            var setNames = set.Keys.ToList();
            var whereNames = where.Keys.ToList();
            var sql = $"UPDATE {SqlGuard.QuoteTable(table)} SET {string.Join(", ", setNames.Select((n, i) => set[n] is Increment ? $"[{n}] = [{n}] + @s{i}" : $"[{n}] = @s{i}"))} "
                    + $"WHERE {string.Join(" AND ", whereNames.Select((n, i) => where[n] is null ? $"[{n}] IS NULL" : $"[{n}] = @w{i}"))}";
            await using var command = new SqlCommand(sql, cn) { CommandTimeout = 10 };
            for (var i = 0; i < setNames.Count; i++)
                command.Parameters.Add(Param("@s" + i, set[setNames[i]] is Increment add ? add.By : set[setNames[i]]));
            for (var i = 0; i < whereNames.Count; i++)
                if (where[whereNames[i]] is { } value)
                    command.Parameters.Add(Param("@w" + i, value));
            var rows = await command.ExecuteNonQueryAsync(ct);

            _logger.LogDebug("DATA [{Tag}] changed {Rows} row(s) in {Table} where {Where} in {Ms} ms", tag, rows, table, string.Join(", ", whereNames), watch.ElapsedMilliseconds);
            return new UpdateResult(true, null, rows, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailUpdate(tag, table, ex.Message, watch);
        }
    }

    public async Task<UpdateResult> DeleteOlderAsync(string connection, string table, string dateColumn, DateTimeOffset before, int batchSize, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!SqlGuard.IsTableName(table) || !SqlGuard.IsIdentifier(dateColumn) || batchSize < 1)
            return FailUpdate(tag, table, "the table or the date column is not a plain name, or the batch is empty", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailUpdate(tag, table, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            await using var command = new SqlCommand($"DELETE TOP (@n) FROM {SqlGuard.QuoteTable(table)} WHERE [{dateColumn}] < @before", cn) { CommandTimeout = 60 };
            command.Parameters.Add(Param("@n", batchSize));
            command.Parameters.Add(Param("@before", before));
            var rows = await command.ExecuteNonQueryAsync(ct);
            _logger.LogInformation("DATA [{Tag}] deleted {Rows} row(s) of {Table} older than {Before:u} in {Ms} ms", tag, rows, table, before, watch.ElapsedMilliseconds);
            return new UpdateResult(true, null, rows, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailUpdate(tag, table, ex.Message, watch);
        }
    }

    public bool SupportsAtomicInserts => true;

    public async Task<InsertResult> InsertAtomicAsync(string connection, IReadOnlyList<RowInsert> inserts, string tag, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var tables = string.Join(" + ", inserts.Select(i => i.Table));
        if (inserts.Count == 0)
            return new InsertResult(true, null, 0);
        if (inserts.Any(i => !SqlGuard.IsTableName(i.Table) || i.Columns.Count == 0 || !i.Columns.Keys.All(SqlGuard.IsIdentifier)))
            return FailInsert(tag, tables, "a table or a column name is not a plain name", watch);
        if (_config.GetConnectionString(connection) is not { Length: > 0 } connectionString)
            return FailInsert(tag, tables, $"there is no connection named \"{connection}\" (ConnectionStrings:{connection})", watch);

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            await using var transaction = (SqlTransaction)await cn.BeginTransactionAsync(ct);
            foreach (var insert in inserts)
            {
                var names = insert.Columns.Keys.ToList();
                var sql = $"INSERT INTO {SqlGuard.QuoteTable(insert.Table)} ({string.Join(", ", names.Select(n => $"[{n}]"))}) VALUES ({string.Join(", ", names.Select((_, i) => "@p" + i))})";
                await using var command = new SqlCommand(sql, cn, transaction) { CommandTimeout = 10 };
                for (var i = 0; i < names.Count; i++)
                    command.Parameters.Add(Param("@p" + i, insert.Columns[names[i]]));
                await command.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);

            _logger.LogInformation("DATA [{Tag}] saved {Rows} rows together in {Tables} in {Ms} ms", tag, inserts.Count, tables, watch.ElapsedMilliseconds);
            return new InsertResult(true, null, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailInsert(tag, tables, ex.Message, watch);
        }
    }

    // A parameter with the type the value has (a DateTime is a datetime2, not the old datetime that AddWithValue would pick)
    private static SqlParameter Param(string name, object? value) => value switch
    {
        null => new SqlParameter(name, DBNull.Value),
        DateTime d => new SqlParameter(name, System.Data.SqlDbType.DateTime2) { Value = d },
        DateTimeOffset o => new SqlParameter(name, System.Data.SqlDbType.DateTimeOffset) { Value = o },
        _ => new SqlParameter(name, value),
    };

    private UpdateResult FailUpdate(string tag, string table, string error, Stopwatch watch)
    {
        _logger.LogError("DATA [{Tag}] changing a row in {Table} failed: {Error}", tag, table, error);
        return new UpdateResult(false, error, 0, watch.ElapsedMilliseconds);
    }

    private QueryResult Fail(string tag, DataQuery query, string error, Stopwatch watch)
    {
        _logger.LogError("DATA [{Tag}] query {Name} failed: {Error}", tag, query.Name, error);
        return QueryResult.Failed(error, watch.ElapsedMilliseconds);
    }

    private InsertResult FailInsert(string tag, string table, string error, Stopwatch watch)
    {
        _logger.LogError("DATA [{Tag}] saving a row in {Table} failed: {Error}", tag, table, error);
        return new InsertResult(false, error, watch.ElapsedMilliseconds);
    }

    private static string EscapeLike(string value) => SqlGuard.EscapeLike(value);

    // A cell as the agent may read it aloud: dates without seconds, yes/no, short text
    private static string Format(object value, int maxChars)
    {
        var text = value switch
        {
            DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            bool b => b ? "yes" : "no",
            byte[] => "(binary)",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        text = text.Trim();
        return text.Length <= maxChars ? text : text[..maxChars] + "...";
    }
}
