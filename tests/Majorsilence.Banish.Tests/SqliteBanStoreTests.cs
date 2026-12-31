using System.Text.Json;
using Majorsilence.Banish.Core;
using Majorsilence.Banish.Hosting;
using Majorsilence.Banish.Store.Sqlite;
using Majorsilence.Banish.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Majorsilence.Banish.Tests;

/// <summary>The store used by native builds must behave like the EF Core one and share its database files.</summary>
public class SqliteBanStoreTests
{
    private static Ban NewBan(string address, DateTime? expires, string source = BanSources.Local, string? rule = "sshd", int hits = 5) => new()
    {
        Address = address,
        Reason = "5 failures (" + address + ")",
        Source = source,
        RuleId = rule,
        ExpiresUtc = expires,
        CreatedBy = "banish",
        Hits = hits,
    };

    private static async Task<List<string>> SchemaAsync(string connection)
    {
        await using var db = new SqliteConnection(connection);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL AND name <> '__EFMigrationsLock' ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0).Replace("\r\n", "\n"));
        }

        return result;
    }

    [Test]
    public async Task The_schema_is_the_one_the_ef_migrations_create()
    {
        await using var ef = new TempStore();
        await using var native = new TempStore();
        await ef.CreateAsync();
        await new SqliteBanStore(native.ConnectionString, "m").MigrateAsync(default);

        Assert.That(await SchemaAsync(native.ConnectionString), Is.EqualTo(await SchemaAsync(ef.ConnectionString)));
        await using var db = await native.Factory.CreateDbContextAsync();
        Assert.That(SqliteSchema.Migrations.Select(m => m.Id), Is.EqualTo(db.Database.GetMigrations()), "a migration was added without updating SqliteSchema");
        Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
    }

    [Test]
    public async Task Each_store_can_use_a_database_made_by_the_other([Values] bool efFirst)
    {
        await using var temp = new TempStore();
        var native = new SqliteBanStore(temp.ConnectionString, "native");
        ISchemaStore first = efFirst ? temp.Store : native;
        ISchemaStore second = efFirst ? native : temp.Store;
        await first.MigrateAsync(default);
        await ((IBanStore)first).AddAsync(NewBan("203.0.113.1", DateTime.UtcNow.AddHours(1)), default);
        await second.MigrateAsync(default);
        await first.MigrateAsync(default);

        var seen = await ((IBanStore)second).GetActiveByAddressAsync("203.0.113.1", default);
        Assert.That(seen, Is.Not.Null);
        Assert.That(seen!.ExpiresUtc!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));

        // An update has to find the row by its id, so both must write ids the same way.
        Assert.That(await ((IBanStore)second).RemoveAsync("203.0.113.1", "x", default), Is.EqualTo(1));
        Assert.That(await ((IBanStore)first).GetActiveAsync(default), Is.Empty);
    }

    [Test]
    public async Task A_database_made_by_version_0_1_is_adopted_and_keeps_its_data()
    {
        await using var temp = new TempStore();
        await using (var legacy = await temp.Factory.CreateDbContextAsync())
        {
            await legacy.Database.EnsureCreatedAsync();
            legacy.Bans.Add(new Ban { Address = "203.0.113.9", Source = BanSources.Manual, CreatedUtc = DateTime.UtcNow });
            await legacy.SaveChangesAsync();
        }

        var store = new SqliteBanStore(temp.ConnectionString, "m");
        await store.MigrateAsync(default);
        Assert.That(await store.GetActiveAsync(default), Has.Count.EqualTo(1));
        await using var db = await temp.Factory.CreateDbContextAsync();
        Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
    }

    [Test]
    public async Task Every_operation_gives_the_same_result_as_the_ef_store()
    {
        var efClock = new ManualTimeProvider();
        var nativeClock = new ManualTimeProvider();
        await using var efTemp = new TempStore(efClock, "host");
        await using var nativeTemp = new TempStore();
        var native = new SqliteBanStore(nativeTemp.ConnectionString, "host", nativeClock);
        await native.MigrateAsync(default);

        var expected = await RunAsync(await efTemp.CreateAsync(), efClock);
        var actual = await RunAsync(native, nativeClock);
        Assert.That(actual, Has.Count.EqualTo(expected.Count));
        Assert.Multiple(() =>
        {
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.That(actual[i], Is.EqualTo(expected[i]), $"step {i}");
            }
        });
    }

    private static async Task<List<string>> RunAsync<T>(T store, ManualTimeProvider clock)
        where T : IBanStore, IPrunable
    {
        var log = new List<string>();
        void Log(object? value) => log.Add(System.Text.RegularExpressions.Regex.Replace(
            JsonSerializer.Serialize(value), "[0-9a-f]{8}-[0-9a-f-]{27}", "ID"));
        async Task LogStateAsync()
        {
            Log((await store.GetActiveAsync(default)).OrderBy(b => b.Address));
            Log(await store.GetEventsAsync(100, default));
            Log(await store.GetStatsAsync(default));
            foreach (string state in new[] { "active", "removed", "expired", "all" })
            {
                var page = await store.QueryAsync(new BanQuery { State = state }, default);
                Log(new { page.Total, Items = page.Items.OrderBy(b => b.Address).ThenBy(b => b.CreatedUtc) });
            }
        }

        DateTime Now() => clock.GetUtcNow().UtcDateTime;
        Log(await store.AddAsync(NewBan("203.0.113.1", Now().AddMinutes(10)), default));
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        Log(await store.AddAsync(NewBan("203.0.113.1", Now().AddMinutes(5)), default)); // the later expiry stays
        Log(await store.AddAsync(NewBan("203.0.113.1", Now().AddHours(1), hits: 1), default));
        Log(await store.AddAsync(NewBan("2001:db8::1", null, BanSources.Manual, rule: null), default));
        Log(await store.AddAsync(new Ban { Address = "198.51.100.0/24", Reason = new string('x', 600), MachineName = "other", CreatedUtc = Now().AddDays(-2) }, default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Log(await store.AddRangeAsync([NewBan("203.0.113.1", null, "blocklist:x"), NewBan("203.0.113.2", null, "blocklist:x", hits: 2), NewBan("203.0.113.2", null, "blocklist:x", hits: 2), NewBan("203.0.113.3", null, "blocklist:x", hits: 3)], default));
        await LogStateAsync();

        Log(await store.RemoveBySourceAsync("blocklist:x", ["203.0.113.2"], "sync", default));
        Log(await store.RemoveAsync("2001:db8::1", "alice", default));
        Log(await store.RemoveAsync("2001:db8::1", "alice", default));
        clock.Advance(TimeSpan.FromHours(2));
        Log(await store.GetActiveByAddressAsync("203.0.113.1", default));
        Log(await store.GetActiveByAddressAsync("203.0.113.2", default));
        Log(await store.AddAsync(NewBan("203.0.113.1", Now().AddDays(1)), default));
        Log(await store.CountPriorAsync("203.0.113.1", default));
        await LogStateAsync();

        foreach (var query in new BanQuery[]
        {
            new() { State = "all", Search = " 113.1 " }, new() { State = "all", Search = "%" }, new() { State = "all", Search = "FAILURES" }, new() { State = "all", Search = "' OR 1=1 --" },
            new() { State = "all", Source = "blocklist:x" }, new() { RuleId = "sshd" }, new() { MachineName = "other" }, new() { State = "all", Skip = 1, Take = 2 }, new() { Take = 0 },
        })
        {
            Log((await store.QueryAsync(query, default)).Total);
            Log((await store.QueryAsync(query, default)).Items.Count);
        }

        Log(await store.AddAllowAsync(new AllowEntry { Address = "192.0.2.1", Note = "office", CreatedBy = "me" }, default));
        Log(await store.AddAllowAsync(new AllowEntry { Address = "192.0.2.1" }, default));
        Log(await store.AddAllowAsync(new AllowEntry { Address = "192.0.2.0" }, default));
        Log(await store.GetAllowlistAsync(default));
        Log(await store.RemoveAllowAsync("192.0.2.1", default));
        Log(await store.RemoveAllowAsync("192.0.2.1", default));
        await store.HeartbeatAsync(new AgentInfo { MachineName = "a", Os = "Linux", AppliedBans = 1, StartedUtc = Now(), LastSeenUtc = Now() }, default);
        await store.HeartbeatAsync(new AgentInfo { MachineName = "a", Os = "Linux", AppliedBans = 2, StartedUtc = Now(), LastSeenUtc = Now().AddSeconds(5) }, default);

        clock.Advance(TimeSpan.FromDays(3));
        Log(await store.PruneAsync(Now().AddDays(-2).AddHours(-12), Now().AddDays(-2), dryRun: true, default));
        Log(await store.PruneAsync(Now().AddDays(-2).AddHours(-12), Now().AddDays(-2), dryRun: false, default));
        Log(await store.PruneAsync(null, null, dryRun: false, default));
        await LogStateAsync();
        return log;
    }

    [Test]
    public async Task Two_processes_can_write_at_the_same_time()
    {
        await using var temp = new TempStore();
        var a = new SqliteBanStore(temp.ConnectionString, "a");
        await a.MigrateAsync(default);
        IBanStore[] stores = [a, new SqliteBanStore(temp.ConnectionString, "b"), temp.Store];
        await Task.WhenAll(stores.SelectMany((s, n) => Enumerable.Range(1, 20).Select(i =>
            Task.Run(() => s.AddAsync(NewBan($"203.0.{n}.{i}", null), default)))));
        Assert.That(await a.GetActiveAsync(default), Has.Count.EqualTo(60));
    }

    [Test]
    public void Without_ef_only_sqlite_and_the_api_are_offered()
    {
        var sqlite = new BanishOptions { Store = { ConnectionString = "Data Source=x.db" } };
        using var provider = new ServiceCollection().AddBanishStore(sqlite).BuildServiceProvider();
        Assert.That(provider.GetRequiredService<IBanStore>(), Is.InstanceOf<SqliteBanStore>());

        var server = new BanishOptions { Store = { Provider = StoreProviders.PostgreSql, ConnectionString = "Host=x" } };
        var error = Assert.Throws<NotSupportedException>(() => new ServiceCollection().AddBanishStore(server));
        Assert.That(error!.Message, Does.Contain("PostgreSql").And.Contain("standard build"));
    }

    [Test]
    public void Every_kind_of_setting_is_bound_from_the_file()
    {
        // The binder is generated at compile time; this covers each shape of property it has to handle.
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {
                  // comments are allowed
                  "machineName": "web-01",
                  "Store": { "Provider": "Api", "ApiUrl": "https://b.example", "ApiKey": "k" },
                  "Allowlist": { "Entries": [ "203.0.113.0/24", "2001:db8::/32" ], "IncludePrivateRanges": false },
                  "Reconcile": { "IntervalSeconds": 7 },
                  "Rules": [
                    { "Name": "a", "Enabled": false, "Paths": [ "/var/log/a", "/var/log/b" ], "Patterns": [ "x (?<ip>\\S+)" ], "BanMinutes": [ 1, 20160, 0 ], "ReadFromStart": true },
                    { "Name": "b", "Detector": "Command", "Command": [ "journalctl", "-f" ], "MaxRetry": 2 }
                  ],
                  "Sync": { "Sources": [ { "Name": "s", "Url": "https://l.example", "Headers": { "X-Key": "v" } } ] },
                  "Auth": { "Oidc": { "AdminRoles": [ "ops" ] } },
                  "GeoIp": { "CountryDatabasePath": "/x.mmdb" }
                }
                """);
            var o = BanishConfig.Load(path);
            Assert.Multiple(() =>
            {
                Assert.That(o.MachineName, Is.EqualTo("web-01"));
                Assert.That((o.Store.Provider, o.Store.ApiUrl, o.Store.ApiKey, o.Store.ConnectionString), Is.EqualTo(("Api", "https://b.example", "k", (string?)null)));
                Assert.That(o.Allowlist.Entries, Is.EqualTo(new[] { "203.0.113.0/24", "2001:db8::/32" }));
                Assert.That(o.Allowlist.IncludePrivateRanges, Is.False);
                Assert.That(o.Reconcile.IntervalSeconds, Is.EqualTo(7));
                Assert.That(o.Rules!.Select(r => r.Name), Is.EqualTo(new[] { "a", "b" }));
                Assert.That(o.Rules![0].Enabled, Is.False);
                Assert.That(o.Rules[0].Paths, Has.Count.EqualTo(2));
                Assert.That(o.Rules[0].BanMinutes, Is.EqualTo(new long[] { 1, 20160, 0 }));
                Assert.That(o.Rules[0].ReadFromStart, Is.True);
                Assert.That(o.Rules[0].MaxRetry, Is.EqualTo(5), "defaults are kept");
                Assert.That(o.Rules[1].Command, Is.EqualTo(new[] { "journalctl", "-f" }));
                Assert.That(o.Sync.Sources[0].Headers["X-Key"], Is.EqualTo("v"));
                Assert.That(o.Sync.Sources[0].IntervalMinutes, Is.EqualTo(360));
                Assert.That(o.Auth.Oidc.AdminRoles, Is.EqualTo(new[] { "ops" }));
                Assert.That(o.GeoIp.CountryDatabasePath, Is.EqualTo("/x.mmdb"));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
