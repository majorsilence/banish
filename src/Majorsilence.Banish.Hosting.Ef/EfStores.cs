using Majorsilence.Banish.Core;
using Majorsilence.Banish.Store.Ef;
using Microsoft.Extensions.DependencyInjection;

namespace Majorsilence.Banish.Hosting;

/// <summary>The EF Core stores (SQLite, PostgreSQL, SQL Server, MySQL), for hosts that are not native builds.</summary>
public static class EfStores
{
    /// <summary>Pass this to <see cref="BanishServices.AddBanishStore"/> or <see cref="BanishServices.AddBanishAgent"/>.</summary>
    public static void Register(IServiceCollection services, BanishOptions options) =>
        services.AddBanishEfStore(options.Store, options.MachineName);
}
