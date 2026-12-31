using Majorsilence.Banish.Core;
using Majorsilence.Banish.Firewall;
using Majorsilence.Banish.Store.Api;
using Majorsilence.Banish.Sync;
using Majorsilence.Banish.Store.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Majorsilence.Banish.Hosting;

public static class BanishServices
{
    /// <summary>Registers the ban store selected by <c>Store:Provider</c>.</summary>
    /// <param name="databaseStores">
    /// Registers the store for a database provider, normally <c>EfStores.Register</c>. Without it (native builds, where
    /// EF Core does not work) SQLite uses <see cref="SqliteBanStore"/> and the database servers are not available.
    /// </param>
    public static IServiceCollection AddBanishStore(
        this IServiceCollection services, BanishOptions options, Action<IServiceCollection, BanishOptions>? databaseStores = null)
    {
        services.AddSingleton(options);
        if (StoreProviders.IsDatabase(options.Store.Provider))
        {
            (databaseStores ?? AddNativeStore)(services, options);
        }
        else if (options.Store.Provider.Equals(StoreProviders.Api, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(options.Store.ApiUrl) || string.IsNullOrWhiteSpace(options.Store.ApiKey))
            {
                throw new InvalidOperationException("Store:ApiUrl and Store:ApiKey are required when Store:Provider is Api.");
            }

            services.AddSingleton<IBanStore>(_ => new HttpBanStore(new HttpClient(), options.Store.ApiUrl, options.Store.ApiKey));
        }
        else
        {
            throw new NotSupportedException($"Store provider '{options.Store.Provider}' is not supported.");
        }

        return services;
    }

    private static void AddNativeStore(IServiceCollection services, BanishOptions options)
    {
        if (!options.Store.Provider.Equals(StoreProviders.Sqlite, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"This native build of Banish cannot use {options.Store.Provider} directly. Set Store:Provider to Sqlite, or to Api to share bans through banish-api, or install the standard build.");
        }

        if (options.Store.ConnectionString is null)
        {
            Directory.CreateDirectory(BanishPaths.DefaultDataDirectory());
        }

        string connection = options.Store.ConnectionString ?? $"Data Source={BanishPaths.DefaultSqlitePath()}";
        services.AddSingleton<IBanStore>(_ => new SqliteBanStore(connection, options.MachineName));
    }

    /// <summary>Registers everything the agent needs on top of the store.</summary>
    /// <param name="databaseStores">See <see cref="AddBanishStore"/>.</param>
    public static IServiceCollection AddBanishAgent(
        this IServiceCollection services, BanishOptions options, Action<IServiceCollection, BanishOptions>? databaseStores = null)
    {
        services.AddBanishStore(options, databaseStores);
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton(new AllowlistProvider(options.Allowlist));
        services.AddSingleton<IFirewall>(sp => FirewallFactory.Create(
            options.Firewall.Provider,
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Firewall")));
        services.AddSingleton(sp => new BanEngine(
            sp.GetRequiredService<IBanStore>(),
            options.Rules ?? [],
            () => sp.GetRequiredService<AllowlistProvider>().Current,
            options.MachineName,
            logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger("Engine")));
        services.AddSingleton(sp => new FirewallReconciler(
            sp.GetRequiredService<IBanStore>(),
            sp.GetRequiredService<IFirewall>(),
            () => sp.GetRequiredService<AllowlistProvider>().Current,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Reconciler")));
        services.AddBanishSync(options, runInBackground: true);
        services.AddBanishRetention(options);
        services.AddHostedService<StoreInitializer>();
        services.AddHostedService<DetectorService>();
        services.AddHostedService<ReconcileService>();
        return services;
    }
}
