using Majorsilence.Banish.Core;

namespace Majorsilence.Banish.Detectors;

/// <summary>Rules used when <c>Rules</c> is absent from the configuration.</summary>
public static class DefaultRules
{
    /// <summary>
    /// Patterns for the messages OpenSSH's sshd writes on failed authentication. Each failed attempt
    /// produces exactly one matching line, so MaxRetry counts attempts. Since OpenSSH 9.8 these lines come
    /// from <c>sshd-session</c>.
    /// </summary>
    /// <remarks>
    /// The user name in these lines is chosen by whoever connects and may contain spaces, for example
    /// <c>x from 198.51.100.1 port 1</c>. Only the end of the line is written by sshd alone, so every pattern
    /// matches the user name greedily and is anchored with <c>$</c>; otherwise anyone could have an address
    /// of their choice banned and avoid a ban themselves.
    /// </remarks>
    public static readonly string[] SshdPatterns =
    [
        @"sshd(?:-session)?(?:\[\d+\])?: Failed \S+ for .* from (?<ip>\S+) port \d+ ssh2(?:: \S+ (?:SHA256|MD5):\S+)?\s*$",
        @"sshd(?:-session)?(?:\[\d+\])?: Connection closed by (?:invalid|authenticating) user .* (?<ip>\S+) port \d+ \[preauth\]\s*$",
        @"sshd(?:-session)?(?:\[\d+\])?: Did not receive identification string from (?<ip>\S+)(?: port \d+)?\s*$",
        @"sshd(?:-session)?(?:\[\d+\])?: error: maximum authentication attempts exceeded for .* from (?<ip>\S+) port \d+ ssh2(?: \[preauth\])?\s*$",
    ];

    /// <summary>Event 4625's source address. Windows writes the attribute with single quotes; double quotes are accepted too.</summary>
    public const string WindowsFailedLogonPattern = @"<Data Name=['""]IpAddress['""]>(?<ip>[^<]+)</Data>";

    public static List<RuleOptions> ForCurrentOs()
    {
        if (OperatingSystem.IsWindows())
        {
            return
            [
                new RuleOptions
                {
                    Name = "windows-logon",
                    Detector = "WindowsEventLog",
                    EventLog = "Security",
                    EventQuery = "*[System[(EventID=4625)]]",
                    Patterns = [WindowsFailedLogonPattern],
                    MaxRetry = 5,
                },
            ];
        }

        if (OperatingSystem.IsMacOS())
        {
            return
            [
                new RuleOptions
                {
                    Name = "sshd",
                    Detector = "Command",
                    Command = ["/usr/bin/log", "stream", "--style", "syslog", "--predicate", "process == \"sshd\" OR process == \"sshd-session\""],
                    Patterns = [.. SshdPatterns],
                },
            ];
        }

        string? authLog = new[] { "/var/log/auth.log", "/var/log/secure" }.FirstOrDefault(File.Exists);
        if (authLog is not null)
        {
            return [new RuleOptions { Name = "sshd", Detector = "LogFile", Paths = [authLog], Patterns = [.. SshdPatterns] }];
        }

        return
        [
            new RuleOptions
            {
                Name = "sshd",
                Detector = "Command",
                Command = ["journalctl", "-f", "-n", "0", "-o", "short", "-t", "sshd", "-t", "sshd-session"],
                Patterns = [.. SshdPatterns],
            },
        ];
    }
}
