using Majorsilence.Banish.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Majorsilence.Banish.Store.Ef;

public static class EfStoreRegistration
{
    /// <summary>Default location of the SQLite database for the current OS.</summary>
    public static string DefaultSqlitePath() => BanishPaths.DefaultSqlitePath();

    public static string DefaultDataDirectory() => BanishPaths.DefaultDataDirectory();

    public static bool IsEfProvider(string provider) => StoreProviders.IsDatabase(provider);

    /// <summary>Name of the assembly holding the migrations for a provider.</summary>
    public static string MigrationsAssemblyName(string provider) => $"Majorsilence.Banish.Store.Ef.Migrations.{provider}";

    public static void Configure(DbContextOptionsBuilder builder, StoreOptions store)
    {
        string provider = store.Provider;
        if (provider.Equals(StoreProviders.Sqlite, StringComparison.OrdinalIgnoreCase))
        {
            string connection = store.ConnectionString ?? $"Data Source={DefaultSqlitePath()}";
            builder.UseSqlite(connection, o => o.MigrationsAssembly(MigrationsAssemblyName("Sqlite")));
        }
        else if (provider.Equals(StoreProviders.PostgreSql, StringComparison.OrdinalIgnoreCase))
        {
            builder.UseNpgsql(Require(store), o => o.MigrationsAssembly(MigrationsAssemblyName("PostgreSql")));
        }
        else if (provider.Equals(StoreProviders.SqlServer, StringComparison.OrdinalIgnoreCase))
        {
            builder.UseSqlServer(Require(store), o => o.MigrationsAssembly(MigrationsAssemblyName("SqlServer")));
        }
        else if (provider.Equals(StoreProviders.MySql, StringComparison.OrdinalIgnoreCase))
        {
            builder.UseMySQL(Require(store), o => o.MigrationsAssembly(MigrationsAssemblyName("MySql")));
        }
        else
        {
            throw new ArgumentException($"'{provider}' is not an EF Core store provider.");
        }
    }

    public static IServiceCollection AddBanishEfStore(this IServiceCollection services, StoreOptions store, string machineName)
    {
        if (store.Provider.Equals(StoreProviders.Sqlite, StringComparison.OrdinalIgnoreCase) && store.ConnectionString is null)
        {
            Directory.CreateDirectory(DefaultDataDirectory());
        }

        services.AddDbContextFactory<BanishDbContext>(o => Configure(o, store));
        services.AddSingleton(sp => new EfBanStore(sp.GetRequiredService<IDbContextFactory<BanishDbContext>>(), machineName));
        services.AddSingleton<IBanStore>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddSingleton(sp => new ApiKeyService(sp.GetRequiredService<IDbContextFactory<BanishDbContext>>()));
        services.AddSingleton(sp => new UserService(sp.GetRequiredService<IDbContextFactory<BanishDbContext>>()));
        return services;
    }

    private static string Require(StoreOptions store) =>
        !string.IsNullOrWhiteSpace(store.ConnectionString)
            ? store.ConnectionString
            : throw new InvalidOperationException($"Store:ConnectionString is required for provider {store.Provider}.");
}
