namespace Majorsilence.Banish.Core;

/// <summary>Where Banish keeps its data on each operating system.</summary>
public static class BanishPaths
{
    public static string DefaultDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Banish");
        }

        return OperatingSystem.IsMacOS() ? "/Library/Application Support/Banish" : "/var/lib/banish";
    }

    /// <summary>The SQLite database used when no connection string is configured.</summary>
    public static string DefaultSqlitePath() => Path.Combine(DefaultDataDirectory(), "banish.db");
}
