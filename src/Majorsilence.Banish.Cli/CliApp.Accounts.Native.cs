using Majorsilence.Banish.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Majorsilence.Banish.Cli;

/// <summary>Native builds have no EF Core, so accounts and keys are managed with the standard build.</summary>
public static partial class CliApp
{
    internal static readonly Action<IServiceCollection, BanishOptions>? DatabaseStores = null;

    private static Task<int> UserAsync(IServiceProvider provider, ParsedArgs args, TextWriter output, TextWriter error, CancellationToken ct) =>
        NotInNativeBuildAsync("user", error);

    private static Task<int> ApiKeyAsync(IServiceProvider provider, ParsedArgs args, TextWriter output, TextWriter error, CancellationToken ct) =>
        NotInNativeBuildAsync("apikey", error);

    private static async Task<int> NotInNativeBuildAsync(string command, TextWriter error)
    {
        await error.WriteLineAsync($"'banish {command}' is not available in this native build. Run it with the standard build, on the host that owns the central database.").ConfigureAwait(false);
        return 1;
    }
}
