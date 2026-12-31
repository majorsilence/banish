namespace Majorsilence.Banish.Store.Sqlite;

/// <summary>
/// The same tables the EF Core SQLite migrations create, so either store can open the other's database file.
/// A test compares the two; when a migration is added, add its id and SQL to <see cref="Migrations"/>.
/// </summary>
public static class SqliteSchema
{
    /// <summary>Migration ids (as recorded in <c>__EFMigrationsHistory</c>) and their SQL, oldest first.</summary>
    public static readonly IReadOnlyList<(string Id, string Sql)> Migrations =
    [
        ("20261120100521_Initial", Initial),
    ];

    internal const string History = """
        CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
            "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
            "ProductVersion" TEXT NOT NULL
        );
        """;

    private const string Initial = """
        CREATE TABLE "Agents" (
            "MachineName" TEXT NOT NULL CONSTRAINT "PK_Agents" PRIMARY KEY,
            "Os" TEXT NOT NULL,
            "Version" TEXT NOT NULL,
            "Firewall" TEXT NOT NULL,
            "AppliedBans" INTEGER NOT NULL,
            "StartedUtc" TEXT NOT NULL,
            "LastSeenUtc" TEXT NOT NULL
        );
        CREATE TABLE "Allowlist" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Allowlist" PRIMARY KEY,
            "Address" TEXT NOT NULL,
            "Note" TEXT NULL,
            "CreatedUtc" TEXT NOT NULL,
            "CreatedBy" TEXT NULL
        );
        CREATE TABLE "ApiKeys" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_ApiKeys" PRIMARY KEY,
            "Name" TEXT NOT NULL,
            "Prefix" TEXT NOT NULL,
            "KeyHash" TEXT NOT NULL,
            "Role" TEXT NOT NULL,
            "CreatedUtc" TEXT NOT NULL,
            "LastUsedUtc" TEXT NULL,
            "RevokedUtc" TEXT NULL
        );
        CREATE TABLE "BanEvents" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_BanEvents" PRIMARY KEY AUTOINCREMENT,
            "BanId" TEXT NOT NULL,
            "Address" TEXT NOT NULL,
            "Kind" TEXT NOT NULL,
            "Actor" TEXT NULL,
            "MachineName" TEXT NOT NULL,
            "TimestampUtc" TEXT NOT NULL,
            "Detail" TEXT NULL
        );
        CREATE TABLE "Bans" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Bans" PRIMARY KEY,
            "Address" TEXT NOT NULL,
            "Reason" TEXT NOT NULL,
            "Source" TEXT NOT NULL,
            "RuleId" TEXT NULL,
            "CreatedUtc" TEXT NOT NULL,
            "UpdatedUtc" TEXT NOT NULL,
            "ExpiresUtc" TEXT NULL,
            "RemovedUtc" TEXT NULL,
            "RemovedBy" TEXT NULL,
            "MachineName" TEXT NOT NULL,
            "CreatedBy" TEXT NULL,
            "Hits" INTEGER NOT NULL
        );
        CREATE TABLE "Users" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
            "UserName" TEXT NOT NULL,
            "PasswordHash" TEXT NOT NULL,
            "Role" TEXT NOT NULL,
            "CreatedUtc" TEXT NOT NULL,
            "LastLoginUtc" TEXT NULL,
            "FailedLogins" INTEGER NOT NULL,
            "LockoutUntilUtc" TEXT NULL
        );
        CREATE UNIQUE INDEX "IX_Allowlist_Address" ON "Allowlist" ("Address");
        CREATE UNIQUE INDEX "IX_ApiKeys_KeyHash" ON "ApiKeys" ("KeyHash");
        CREATE INDEX "IX_ApiKeys_Name" ON "ApiKeys" ("Name");
        CREATE INDEX "IX_BanEvents_TimestampUtc" ON "BanEvents" ("TimestampUtc");
        CREATE INDEX "IX_Bans_Address" ON "Bans" ("Address");
        CREATE INDEX "IX_Bans_CreatedUtc" ON "Bans" ("CreatedUtc");
        CREATE INDEX "IX_Bans_RemovedUtc" ON "Bans" ("RemovedUtc");
        CREATE UNIQUE INDEX "IX_Users_UserName" ON "Users" ("UserName");
        """;
}
