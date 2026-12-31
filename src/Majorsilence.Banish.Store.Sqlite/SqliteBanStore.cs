using System.Globalization;
using Majorsilence.Banish.Core;
using Microsoft.Data.Sqlite;

namespace Majorsilence.Banish.Store.Sqlite;

/// <summary>
/// IBanStore over a SQLite file with plain SQL. It behaves like the EF Core store and uses the same schema and
/// value formats, but needs no run-time code generation, so it works in native (AOT) builds.
/// </summary>
public sealed class SqliteBanStore : IBanStore, IPrunable, ISchemaStore
{
    private const string Active = "\"RemovedUtc\" IS NULL AND (\"ExpiresUtc\" IS NULL OR \"ExpiresUtc\" > $now)";
    private const string BanColumns = "\"Id\", \"Address\", \"Reason\", \"Source\", \"RuleId\", \"CreatedUtc\", \"UpdatedUtc\", \"ExpiresUtc\", \"RemovedUtc\", \"RemovedBy\", \"MachineName\", \"CreatedBy\", \"Hits\"";

    private readonly string _connectionString;
    private readonly string _machineName;
    private readonly TimeProvider _time;

    public SqliteBanStore(string connectionString, string machineName, TimeProvider? time = null)
    {
        _connectionString = connectionString;
        _machineName = machineName;
        _time = time ?? TimeProvider.System;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // As EF Core does for a new database: readers and the writer do not block each other. It cannot be changed in a transaction.
        await using (var wal = Command(db, null, "PRAGMA journal_mode = 'wal'"))
        {
            await wal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var tx = db.BeginTransaction();
        await ExecuteAsync(db, tx, SqliteSchema.History, cancellationToken).ConfigureAwait(false);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var select = Command(db, tx, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\""))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                applied.Add(reader.GetString(0));
            }
        }

        // Version 0.1.x made the tables without a history; record them as being at the first migration.
        bool legacy = applied.Count == 0
            && await ScalarAsync(db, tx, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Bans'", cancellationToken).ConfigureAwait(false) > 0;
        foreach (var (id, sql) in SqliteSchema.Migrations)
        {
            if (applied.Contains(id))
            {
                continue;
            }

            if (!legacy)
            {
                await ExecuteAsync(db, tx, sql, cancellationToken).ConfigureAwait(false);
            }

            legacy = false;
            await ExecuteAsync(db, tx, "INSERT INTO \"__EFMigrationsHistory\" VALUES ($id, $version)", cancellationToken,
                ("$id", id), ("$version", "banish-sqlite")).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PruneResult> PruneAsync(DateTime? bansEndedBeforeUtc, DateTime? eventsBeforeUtc, bool dryRun, CancellationToken cancellationToken)
    {
        // Ended = lifted before the cut-off, or never lifted and expired before it. Active bans are never matched.
        const string ended = "FROM \"Bans\" WHERE \"RemovedUtc\" < $cutoff OR (\"RemovedUtc\" IS NULL AND \"ExpiresUtc\" < $cutoff)";
        const string old = "FROM \"BanEvents\" WHERE \"TimestampUtc\" < $cutoff";
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);

        async Task<int> Pass(string from, DateTime? cutoff) =>
            cutoff is null ? 0
            : dryRun ? (int)await ScalarAsync(db, null, "SELECT COUNT(*) " + from, cancellationToken, ("$cutoff", cutoff)).ConfigureAwait(false)
            : await ExecuteAsync(db, null, "DELETE " + from, cancellationToken, ("$cutoff", cutoff)).ConfigureAwait(false);

        return new PruneResult(await Pass(ended, bansEndedBeforeUtc).ConfigureAwait(false), await Pass(old, eventsBeforeUtc).ConfigureAwait(false));
    }

    public async Task<Ban> AddAsync(Ban ban, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = db.BeginTransaction();
        var now = Now;
        var existing = (await ReadBansAsync(db, tx, $"WHERE \"Address\" = $address AND {Active} ORDER BY \"CreatedUtc\" LIMIT 1", cancellationToken,
            ("$address", ban.Address), ("$now", now)).ConfigureAwait(false)).FirstOrDefault();
        if (existing is not null)
        {
            // Extend rather than duplicate: keep the later expiry (permanent wins).
            existing.ExpiresUtc = existing.ExpiresUtc is null || ban.ExpiresUtc is null
                ? null
                : (existing.ExpiresUtc > ban.ExpiresUtc ? existing.ExpiresUtc : ban.ExpiresUtc);
            existing.Hits += ban.Hits;
            existing.UpdatedUtc = now;
            await ExecuteAsync(db, tx, "UPDATE \"Bans\" SET \"ExpiresUtc\" = $expires, \"Hits\" = $hits, \"UpdatedUtc\" = $now WHERE \"Id\" = $id", cancellationToken,
                ("$expires", existing.ExpiresUtc), ("$hits", existing.Hits), ("$now", now), ("$id", existing.Id)).ConfigureAwait(false);
            await InsertEventAsync(db, tx, existing, BanEventKinds.Extended, ban.CreatedBy, ban.Reason, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing;
        }

        Prepare(ban, now);
        await InsertBanAsync(db, tx, ban, cancellationToken).ConfigureAwait(false);
        await InsertEventAsync(db, tx, ban, BanEventKinds.Banned, ban.CreatedBy, ban.Reason, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ban;
    }

    public async Task<int> AddRangeAsync(IReadOnlyCollection<Ban> bans, CancellationToken cancellationToken)
    {
        int added = 0;
        var now = Now;
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var batch in bans.Chunk(1000))
        {
            await using var tx = db.BeginTransaction();
            foreach (var ban in batch)
            {
                // Also skips an address that is twice in the list: the first one is active by now.
                if (await ScalarAsync(db, tx, $"SELECT EXISTS (SELECT 1 FROM \"Bans\" WHERE \"Address\" = $address AND {Active})", cancellationToken,
                    ("$address", ban.Address), ("$now", now)).ConfigureAwait(false) != 0)
                {
                    continue;
                }

                ban.Id = Guid.NewGuid();
                Prepare(ban, now);
                await InsertBanAsync(db, tx, ban, cancellationToken).ConfigureAwait(false);
                added++;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return added;
    }

    public Task<int> RemoveAsync(string address, string removedBy, CancellationToken cancellationToken) =>
        LiftAsync("\"Address\"", address, null, removedBy, null, cancellationToken);

    public Task<int> RemoveBySourceAsync(string source, IReadOnlyCollection<string> except, string removedBy, CancellationToken cancellationToken) =>
        LiftAsync("\"Source\"", source, except.ToHashSet(StringComparer.Ordinal), removedBy, "no longer on list", cancellationToken);

    public async Task<IReadOnlyList<Ban>> GetActiveAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadBansAsync(db, null, "WHERE " + Active, cancellationToken, ("$now", Now)).ConfigureAwait(false);
    }

    public async Task<Ban?> GetActiveByAddressAsync(string address, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return (await ReadBansAsync(db, null, $"WHERE \"Address\" = $address AND {Active} LIMIT 1", cancellationToken,
            ("$address", address), ("$now", Now)).ConfigureAwait(false)).FirstOrDefault();
    }

    public async Task<int> CountPriorAsync(string address, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return (int)await ScalarAsync(db, null, "SELECT COUNT(*) FROM \"Bans\" WHERE \"Address\" = $address", cancellationToken, ("$address", address)).ConfigureAwait(false);
    }

    public async Task<PagedResult<Ban>> QueryAsync(BanQuery query, CancellationToken cancellationToken)
    {
        var parameters = new List<(string, object?)>();
        var where = new List<string>();
        void Add(string clause, string name, object value)
        {
            where.Add(clause);
            parameters.Add((name, value));
        }

        switch (query.State.ToLowerInvariant())
        {
            case "removed":
                where.Add("\"RemovedUtc\" IS NOT NULL");
                break;
            case "expired":
                Add("\"RemovedUtc\" IS NULL AND \"ExpiresUtc\" <= $now", "$now", Now);
                break;
            case "all":
                break;
            default:
                Add(Active, "$now", Now);
                break;
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            Add("(instr(\"Address\", $term) > 0 OR instr(\"Reason\", $term) > 0)", "$term", query.Search.Trim());
        }

        if (!string.IsNullOrEmpty(query.Source))
        {
            Add("\"Source\" = $source", "$source", query.Source);
        }

        if (!string.IsNullOrEmpty(query.RuleId))
        {
            Add("\"RuleId\" = $rule", "$rule", query.RuleId);
        }

        if (!string.IsNullOrEmpty(query.MachineName))
        {
            Add("\"MachineName\" = $machine", "$machine", query.MachineName);
        }

        string filter = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where.Select(w => $"({w})"));
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        int total = (int)await ScalarAsync(db, null, "SELECT COUNT(*) FROM \"Bans\" " + filter, cancellationToken, [.. parameters]).ConfigureAwait(false);
        parameters.Add(("$take", Math.Clamp(query.Take, 1, 500)));
        parameters.Add(("$skip", Math.Max(0, query.Skip)));
        var items = await ReadBansAsync(db, null, filter + " ORDER BY \"CreatedUtc\" DESC LIMIT $take OFFSET $skip", cancellationToken, [.. parameters]).ConfigureAwait(false);
        return new PagedResult<Ban>(items, total);
    }

    public async Task<IReadOnlyList<BanEvent>> GetEventsAsync(int take, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(db, null,
            "SELECT \"Id\", \"BanId\", \"Address\", \"Kind\", \"Actor\", \"MachineName\", \"TimestampUtc\", \"Detail\" FROM \"BanEvents\" ORDER BY \"Id\" DESC LIMIT $take",
            r => new BanEvent
            {
                Id = r.GetInt64(0),
                BanId = r.GetGuid(1),
                Address = r.GetString(2),
                Kind = r.GetString(3),
                Actor = Text(r, 4),
                MachineName = r.GetString(5),
                TimestampUtc = Utc(r, 6),
                Detail = Text(r, 7),
            },
            cancellationToken, ("$take", Math.Clamp(take, 1, 1000))).ConfigureAwait(false);
    }

    public async Task<BanStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var now = Now;
        int total = (int)await ScalarAsync(db, null, "SELECT COUNT(*) FROM \"Bans\"", cancellationToken).ConfigureAwait(false);
        int last24 = (int)await ScalarAsync(db, null, "SELECT COUNT(*) FROM \"Bans\" WHERE \"CreatedUtc\" >= $since", cancellationToken, ("$since", now.AddHours(-24))).ConfigureAwait(false);

        var weekAgo = now.Date.AddDays(-6);
        var recent = await ReadAsync(db, null, "SELECT \"CreatedUtc\" FROM \"Bans\" WHERE \"CreatedUtc\" >= $since", r => Utc(r, 0), cancellationToken, ("$since", weekAgo)).ConfigureAwait(false);
        var perDay = Enumerable.Range(0, 7).Select(i => weekAgo.AddDays(i))
            .Select(day => new DayCount(day, recent.Count(r => r.Date == day)))
            .ToList();

        var active = await ReadBansAsync(db, null, "WHERE " + Active, cancellationToken, ("$now", now)).ConfigureAwait(false);
        var agents = await ReadAsync(db, null,
            "SELECT \"MachineName\", \"Os\", \"Version\", \"Firewall\", \"AppliedBans\", \"StartedUtc\", \"LastSeenUtc\" FROM \"Agents\" ORDER BY \"MachineName\"",
            r => new AgentInfo
            {
                MachineName = r.GetString(0),
                Os = r.GetString(1),
                Version = r.GetString(2),
                Firewall = r.GetString(3),
                AppliedBans = r.GetInt32(4),
                StartedUtc = Utc(r, 5),
                LastSeenUtc = Utc(r, 6),
            },
            cancellationToken).ConfigureAwait(false);

        return new BanStats(
            active.Count, total, last24, active.Count(b => b.ExpiresUtc is null), perDay,
            Top(active.Select(b => b.RuleId ?? "(none)")),
            Top(active.Select(b => b.Source)),
            active.OrderByDescending(b => b.Hits).Take(10).Select(b => new CountItem(b.Address, b.Hits)).ToList(),
            Top(active.Select(b => string.IsNullOrEmpty(b.MachineName) ? "(unknown)" : b.MachineName)),
            agents);
    }

    public async Task<IReadOnlyList<AllowEntry>> GetAllowlistAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAllowAsync(db, null, "ORDER BY \"Address\"", cancellationToken).ConfigureAwait(false);
    }

    public async Task<AllowEntry> AddAllowAsync(AllowEntry entry, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = db.BeginTransaction();
        var existing = (await ReadAllowAsync(db, tx, "WHERE \"Address\" = $address", cancellationToken, ("$address", entry.Address)).ConfigureAwait(false)).FirstOrDefault();
        if (existing is not null)
        {
            existing.Note = entry.Note ?? existing.Note;
            await ExecuteAsync(db, tx, "UPDATE \"Allowlist\" SET \"Note\" = $note WHERE \"Id\" = $id", cancellationToken, ("$note", existing.Note), ("$id", existing.Id)).ConfigureAwait(false);
        }
        else
        {
            entry.CreatedUtc = entry.CreatedUtc == default ? Now : entry.CreatedUtc;
            await ExecuteAsync(db, tx,
                "INSERT INTO \"Allowlist\" (\"Id\", \"Address\", \"Note\", \"CreatedUtc\", \"CreatedBy\") VALUES ($id, $address, $note, $created, $by)", cancellationToken,
                ("$id", entry.Id), ("$address", entry.Address), ("$note", entry.Note), ("$created", entry.CreatedUtc), ("$by", entry.CreatedBy)).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return existing ?? entry;
    }

    public async Task<bool> RemoveAllowAsync(string address, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ExecuteAsync(db, null, "DELETE FROM \"Allowlist\" WHERE \"Address\" = $address", cancellationToken, ("$address", address)).ConfigureAwait(false) > 0;
    }

    public async Task HeartbeatAsync(AgentInfo agent, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(db, null,
            """
            INSERT INTO "Agents" ("MachineName", "Os", "Version", "Firewall", "AppliedBans", "StartedUtc", "LastSeenUtc")
            VALUES ($machine, $os, $version, $firewall, $applied, $started, $seen)
            ON CONFLICT ("MachineName") DO UPDATE SET "Os" = excluded."Os", "Version" = excluded."Version", "Firewall" = excluded."Firewall",
                "AppliedBans" = excluded."AppliedBans", "StartedUtc" = excluded."StartedUtc", "LastSeenUtc" = excluded."LastSeenUtc"
            """,
            cancellationToken,
            ("$machine", agent.MachineName), ("$os", agent.Os), ("$version", agent.Version), ("$firewall", agent.Firewall),
            ("$applied", agent.AppliedBans), ("$started", agent.StartedUtc), ("$seen", agent.LastSeenUtc)).ConfigureAwait(false);
    }

    private async Task<int> LiftAsync(string column, string value, HashSet<string>? except, string removedBy, string? detail, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = db.BeginTransaction();
        var now = Now;
        var bans = await ReadBansAsync(db, tx, $"WHERE {column} = $value AND {Active}", ct, ("$value", value), ("$now", now)).ConfigureAwait(false);
        int lifted = 0;
        foreach (var ban in bans.Where(b => except is null || !except.Contains(b.Address)))
        {
            await ExecuteAsync(db, tx, "UPDATE \"Bans\" SET \"RemovedUtc\" = $now, \"RemovedBy\" = $by, \"UpdatedUtc\" = $now WHERE \"Id\" = $id", ct,
                ("$now", now), ("$by", removedBy), ("$id", ban.Id)).ConfigureAwait(false);
            await InsertEventAsync(db, tx, ban, BanEventKinds.Unbanned, removedBy, detail, ct).ConfigureAwait(false);
            lifted++;
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return lifted;
    }

    private void Prepare(Ban ban, DateTime now)
    {
        ban.CreatedUtc = ban.CreatedUtc == default ? now : ban.CreatedUtc;
        ban.UpdatedUtc = now;
        if (string.IsNullOrEmpty(ban.MachineName))
        {
            ban.MachineName = _machineName;
        }
    }

    private static Task InsertBanAsync(SqliteConnection db, SqliteTransaction tx, Ban ban, CancellationToken ct) =>
        ExecuteAsync(db, tx,
            $"INSERT INTO \"Bans\" ({BanColumns}) VALUES ($id, $address, $reason, $source, $rule, $created, $updated, $expires, $removed, $removedBy, $machine, $createdBy, $hits)", ct,
            ("$id", ban.Id), ("$address", ban.Address), ("$reason", ban.Reason), ("$source", ban.Source), ("$rule", ban.RuleId),
            ("$created", ban.CreatedUtc), ("$updated", ban.UpdatedUtc), ("$expires", ban.ExpiresUtc), ("$removed", ban.RemovedUtc),
            ("$removedBy", ban.RemovedBy), ("$machine", ban.MachineName), ("$createdBy", ban.CreatedBy), ("$hits", ban.Hits));

    private Task InsertEventAsync(SqliteConnection db, SqliteTransaction tx, Ban ban, string kind, string? actor, string? detail, CancellationToken ct) =>
        ExecuteAsync(db, tx,
            "INSERT INTO \"BanEvents\" (\"BanId\", \"Address\", \"Kind\", \"Actor\", \"MachineName\", \"TimestampUtc\", \"Detail\") VALUES ($ban, $address, $kind, $actor, $machine, $at, $detail)", ct,
            ("$ban", ban.Id), ("$address", ban.Address), ("$kind", kind), ("$actor", actor), ("$machine", _machineName), ("$at", Now),
            ("$detail", detail is { Length: > 512 } ? detail[..512] : detail));

    private static Task<List<Ban>> ReadBansAsync(SqliteConnection db, SqliteTransaction? tx, string tail, CancellationToken ct, params (string, object?)[] parameters) =>
        ReadAsync(db, tx, $"SELECT {BanColumns} FROM \"Bans\" {tail}", r => new Ban
        {
            Id = r.GetGuid(0),
            Address = r.GetString(1),
            Reason = r.GetString(2),
            Source = r.GetString(3),
            RuleId = Text(r, 4),
            CreatedUtc = Utc(r, 5),
            UpdatedUtc = Utc(r, 6),
            ExpiresUtc = r.IsDBNull(7) ? null : Utc(r, 7),
            RemovedUtc = r.IsDBNull(8) ? null : Utc(r, 8),
            RemovedBy = Text(r, 9),
            MachineName = r.GetString(10),
            CreatedBy = Text(r, 11),
            Hits = r.GetInt32(12),
        }, ct, parameters);

    private static Task<List<AllowEntry>> ReadAllowAsync(SqliteConnection db, SqliteTransaction? tx, string tail, CancellationToken ct, params (string, object?)[] parameters) =>
        ReadAsync(db, tx, $"SELECT \"Id\", \"Address\", \"Note\", \"CreatedUtc\", \"CreatedBy\" FROM \"Allowlist\" {tail}", r => new AllowEntry
        {
            Id = r.GetGuid(0),
            Address = r.GetString(1),
            Note = Text(r, 2),
            CreatedUtc = Utc(r, 3),
            CreatedBy = Text(r, 4),
        }, ct, parameters);

    private static async Task<List<T>> ReadAsync<T>(SqliteConnection db, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var command = Command(db, tx, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    private static async Task<int> ExecuteAsync(SqliteConnection db, SqliteTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var command = Command(db, tx, sql, parameters);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> ScalarAsync(SqliteConnection db, SqliteTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var command = Command(db, tx, sql, parameters);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>Only constant SQL is passed here; every value is a parameter. Dates and ids are stored as EF Core stores them.</summary>
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value switch
            {
                null => DBNull.Value,
                DateTime d => d.ToUniversalTime(),
                _ => value,
            });
        }

        return command;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(ct).ConfigureAwait(false);
        return db;
    }

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTime Utc(SqliteDataReader r, int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

    private static IReadOnlyList<CountItem> Top(IEnumerable<string> keys) =>
        keys.GroupBy(k => k).Select(g => new CountItem(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Key).Take(10).ToList();
}
