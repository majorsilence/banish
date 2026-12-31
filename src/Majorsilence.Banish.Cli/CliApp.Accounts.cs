using System.Text;
using Majorsilence.Banish.Core;
using Majorsilence.Banish.Hosting;
using Majorsilence.Banish.Store.Ef;
using Microsoft.Extensions.DependencyInjection;

namespace Majorsilence.Banish.Cli;

/// <summary>The commands that need the EF Core database: dashboard accounts and Web API keys. Not in native builds.</summary>
public static partial class CliApp
{
    internal static readonly Action<IServiceCollection, BanishOptions>? DatabaseStores = EfStores.Register;

    private static async Task<int> UserAsync(IServiceProvider provider, ParsedArgs args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var users = provider.GetService<UserService>();
        if (users is null)
        {
            await error.WriteLineAsync("Accounts are kept on the central database; run this command on the API host.").ConfigureAwait(false);
            return 1;
        }

        string sub = args.Positional.Skip(1).FirstOrDefault() ?? "list";
        string? name = args.Positional.Skip(2).FirstOrDefault();
        switch (sub)
        {
            case "create" when name is not null:
                var created = await users.CreateAsync(name, ReadPassword(args, $"Password for {name}: "), args.Option("role") ?? ApiRoles.Admin, ct).ConfigureAwait(false);
                await output.WriteLineAsync($"Created {created.Role} '{created.UserName}'.").ConfigureAwait(false);
                return 0;
            case "list":
                foreach (var u in await users.ListAsync(ct).ConfigureAwait(false))
                {
                    string locked = u.LockoutUntilUtc > DateTime.UtcNow ? "  LOCKED" : "";
                    await output.WriteLineAsync($"{u.UserName,-32} {u.Role,-8} last login {(u.LastLoginUtc?.ToString("u") ?? "never")}{locked}").ConfigureAwait(false);
                }

                return 0;
            case "passwd" when name is not null:
                if (await users.SetPasswordAsync(name, ReadPassword(args, $"New password for {name}: "), ct).ConfigureAwait(false))
                {
                    await output.WriteLineAsync($"Password changed for '{name}'.").ConfigureAwait(false);
                    return 0;
                }

                await error.WriteLineAsync($"No user named '{name}'.").ConfigureAwait(false);
                return 1;
            case "delete" when name is not null:
                if (await users.DeleteAsync(name, ct).ConfigureAwait(false))
                {
                    await output.WriteLineAsync($"Deleted '{name}'.").ConfigureAwait(false);
                    return 0;
                }

                await error.WriteLineAsync($"No user named '{name}'.").ConfigureAwait(false);
                return 1;
            default:
                await error.WriteLineAsync("Usage: banish user create <name> [--role admin|viewer] [--password-stdin] | list | passwd <name> | delete <name>").ConfigureAwait(false);
                return 2;
        }
    }

    /// <summary>Reads a password from stdin (<c>--password-stdin</c>, for scripts) or prompts without echo.</summary>
    private static string ReadPassword(ParsedArgs args, string prompt)
    {
        if (args.Flag("password-stdin") || Console.IsInputRedirected)
        {
            return CleanPasswordLine(Console.In.ReadLine());
        }

        Console.Error.Write(prompt);
        var sb = new StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        return sb.ToString();
    }

    private static async Task<int> ApiKeyAsync(IServiceProvider provider, ParsedArgs args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var keys = provider.GetService<ApiKeyService>();
        if (keys is null)
        {
            await error.WriteLineAsync("API keys are managed on the central database; this store provider is the Web API itself. Run this command on the API host.").ConfigureAwait(false);
            return 1;
        }

        string sub = args.Positional.Skip(1).FirstOrDefault() ?? "list";
        string? name = args.Positional.Skip(2).FirstOrDefault();
        switch (sub)
        {
            case "create" when name is not null:
                var (entry, key) = await keys.CreateAsync(name, args.Option("role") ?? ApiRoles.Agent, ct).ConfigureAwait(false);
                await output.WriteLineAsync($"Created {entry.Role} key '{entry.Name}'. Copy it now; it cannot be shown again:").ConfigureAwait(false);
                await output.WriteLineAsync(key).ConfigureAwait(false);
                return 0;
            case "list":
                foreach (var k in await keys.ListAsync(ct).ConfigureAwait(false))
                {
                    string state = k.RevokedUtc is null ? "active" : "revoked";
                    await output.WriteLineAsync($"{k.Name,-32} {k.Role,-6} {k.Prefix}...  {state,-8} last used {(k.LastUsedUtc?.ToString("u") ?? "never")}").ConfigureAwait(false);
                }

                return 0;
            case "revoke" when name is not null:
                if (await keys.RevokeAsync(name, ct).ConfigureAwait(false))
                {
                    await output.WriteLineAsync($"Revoked key '{name}'.").ConfigureAwait(false);
                    return 0;
                }

                await error.WriteLineAsync($"No active key named '{name}'.").ConfigureAwait(false);
                return 1;
            default:
                await error.WriteLineAsync("Usage: banish apikey create <name> [--role agent|admin] | list | revoke <name>").ConfigureAwait(false);
                return 2;
        }
    }
}
