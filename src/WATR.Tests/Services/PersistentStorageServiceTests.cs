using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using WATR.Web.Services;
using Xunit;

namespace WATR.Tests.Services;

public class PersistentStorageServiceTests : IDisposable
{
    private readonly string _testRoot;

    public PersistentStorageServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "watr-storage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testRoot))
        {
            try
            {
                Directory.Delete(_testRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void Resolve_LocalDevelopment_UsesRelativeAppDataWithoutMigrationCandidates()
    {
        var contentRoot = Path.Combine(_testRoot, "app");
        var options = new StorageOptions { DataPath = "", AzureSharePath = "/watr" };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: false, HomeDirectory: null);

        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        Assert.Equal(Path.Combine(contentRoot, "App_Data"), resolved.DataRoot);
        Assert.Equal("Data Source=App_Data/watr.db", resolved.ConnectionString);
        Assert.False(resolved.UsingAzureShare);
        Assert.Null(resolved.FallbackReason);
        Assert.Empty(resolved.LegacyDatabaseCandidates);
    }

    [Fact]
    public void Resolve_AzureAppServiceWithMountedShare_UsesSharePathAndSetsLegacyCandidates()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(shareDir);

        var options = new StorageOptions { DataPath = "", AzureSharePath = shareDir };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);

        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var expectedDb = Path.Combine(shareDir, "watr.db");
        Assert.Equal(shareDir, resolved.DataRoot);
        Assert.Equal(expectedDb, resolved.DatabaseFilePath);
        Assert.Equal($"Data Source={expectedDb}", resolved.ConnectionString);
        Assert.True(resolved.UsingAzureShare);
        Assert.Null(resolved.FallbackReason);
        Assert.Contains(Path.Combine(homeDir, "data", "watr.db"), resolved.LegacyDatabaseCandidates);
        Assert.Contains(Path.Combine(contentRoot, "App_Data/watr.db"), resolved.LegacyDatabaseCandidates);
        Assert.Equal(Path.Combine(homeDir, "data", "archive"), resolved.ArchiveDirectory);
    }

    [Fact]
    public void Resolve_AzureAppServiceWhenShareNotMounted_FallsBackToHomeDataWithWarning()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var missingShareDir = Path.Combine(_testRoot, "missing-watr-share");

        var options = new StorageOptions { DataPath = "", AzureSharePath = missingShareDir };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);

        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var expectedHomeData = Path.Combine(homeDir, "data");
        Assert.Equal(expectedHomeData, resolved.DataRoot);
        Assert.Equal(Path.Combine(expectedHomeData, "watr.db"), resolved.DatabaseFilePath);
        Assert.False(resolved.UsingAzureShare);
        Assert.NotNull(resolved.FallbackReason);
        Assert.Contains(missingShareDir, resolved.FallbackReason);
        Assert.DoesNotContain(Path.Combine(homeDir, "data", "watr.db"), resolved.LegacyDatabaseCandidates);
        Assert.Contains(Path.Combine(contentRoot, "App_Data/watr.db"), resolved.LegacyDatabaseCandidates);
    }

    [Fact]
    public void Resolve_ExplicitDataPathAndRootedConnectionString_StillDetectsLegacyAzureDb()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(shareDir);

        var explicitDb = Path.Combine(shareDir, "watr.db");
        var options = new StorageOptions { DataPath = shareDir, AzureSharePath = shareDir };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);

        var resolved = PersistentStorageService.Resolve($"Data Source={explicitDb}", options, env);

        Assert.Equal(shareDir, resolved.DataRoot);
        Assert.Equal(explicitDb, resolved.DatabaseFilePath);
        Assert.Contains(Path.Combine(homeDir, "data", "watr.db"), resolved.LegacyDatabaseCandidates);
    }

    [Fact]
    public void EnsureDatabaseMigrated_MovesSqliteDbToShareAndArchivesLegacyFile()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var legacyDataDir = Path.Combine(homeDir, "data");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(legacyDataDir);
        Directory.CreateDirectory(shareDir);

        var legacyDbPath = Path.Combine(legacyDataDir, "watr.db");
        CreateSampleSqliteDatabase(legacyDbPath, "hello-from-app-service");

        var options = new StorageOptions { AzureSharePath = shareDir, ArchiveLegacyDatabase = true };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);
        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var result = PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance);

        var targetDbPath = Path.Combine(shareDir, "watr.db");
        Assert.True(result.Migrated);
        Assert.Equal(legacyDbPath, result.SourcePath);
        Assert.Equal(targetDbPath, result.TargetPath);
        Assert.NotNull(result.ArchivePath);

        // Target DB exists on share and has the exact migrated data
        Assert.True(File.Exists(targetDbPath));
        Assert.False(File.Exists(targetDbPath + ".migrating"));
        Assert.Equal("hello-from-app-service", ReadSampleSqliteValue(targetDbPath));

        // Legacy file was removed from active App Service storage and archived as a zip
        Assert.False(File.Exists(legacyDbPath));
        Assert.True(File.Exists(result.ArchivePath));
        Assert.EndsWith(".zip", result.ArchivePath, StringComparison.OrdinalIgnoreCase);

        using var zip = ZipFile.OpenRead(result.ArchivePath!);
        var entry = Assert.Single(zip.Entries);
        Assert.Equal("watr.db", entry.FullName);
        Assert.True(entry.Length > 0);

        // Second run is a clean idempotent no-op
        var secondResult = PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance);
        Assert.False(secondResult.Migrated);
        Assert.Equal("hello-from-app-service", ReadSampleSqliteValue(targetDbPath));
    }

    [Fact]
    public void EnsureDatabaseMigrated_WhenTargetAlreadyExists_DoesNotOverwriteTargetOrArchiveLegacy()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var legacyDataDir = Path.Combine(homeDir, "data");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(legacyDataDir);
        Directory.CreateDirectory(shareDir);

        var legacyDbPath = Path.Combine(legacyDataDir, "watr.db");
        var targetDbPath = Path.Combine(shareDir, "watr.db");
        CreateSampleSqliteDatabase(legacyDbPath, "legacy-value");
        CreateSampleSqliteDatabase(targetDbPath, "existing-share-value");

        var options = new StorageOptions { AzureSharePath = shareDir, ArchiveLegacyDatabase = true };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);
        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var result = PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance);

        Assert.False(result.Migrated);
        Assert.Equal("existing-share-value", ReadSampleSqliteValue(targetDbPath));
        Assert.True(File.Exists(legacyDbPath));
    }

    [Fact]
    public void EnsureDatabaseMigrated_CheckpointsWalBeforeMoveAndCleansSidecars()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var legacyDataDir = Path.Combine(homeDir, "data");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(legacyDataDir);
        Directory.CreateDirectory(shareDir);

        var legacyDbPath = Path.Combine(legacyDataDir, "watr.db");
        CreateSampleSqliteDatabase(legacyDbPath, "wal-committed-value", enableWalWithoutCheckpoint: true);

        var options = new StorageOptions { AzureSharePath = shareDir, ArchiveLegacyDatabase = true };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);
        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var result = PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance);

        var targetDbPath = Path.Combine(shareDir, "watr.db");
        Assert.True(result.Migrated);
        Assert.True(File.Exists(targetDbPath));
        Assert.Equal("wal-committed-value", ReadSampleSqliteValue(targetDbPath));
        Assert.False(File.Exists(legacyDbPath));
        Assert.False(File.Exists(legacyDbPath + "-wal"));
        Assert.False(File.Exists(legacyDbPath + "-shm"));
        Assert.NotNull(result.ArchivePath);
        Assert.True(File.Exists(result.ArchivePath));
    }

    [Fact]
    public void EnsureDatabaseMigrated_WhenSourceIsCorruptAndFailsSqliteVerification_PreservesLegacyAndCleansTarget()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var legacyDataDir = Path.Combine(homeDir, "data");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(legacyDataDir);
        Directory.CreateDirectory(shareDir);

        var legacyDbPath = Path.Combine(legacyDataDir, "watr.db");
        File.WriteAllText(legacyDbPath, "not-a-valid-sqlite-database-file");

        var options = new StorageOptions { AzureSharePath = shareDir, ArchiveLegacyDatabase = true };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);
        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        Assert.ThrowsAny<Exception>(() =>
            PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance));

        var targetDbPath = Path.Combine(shareDir, "watr.db");
        Assert.False(File.Exists(targetDbPath));
        Assert.False(File.Exists(targetDbPath + ".migrating"));
        Assert.True(File.Exists(legacyDbPath));
        Assert.False(Directory.Exists(Path.Combine(legacyDataDir, "archive")));
    }

    [Fact]
    public void EnsureDatabaseMigrated_WhenArchiveDisabled_MovesDbAndKeepsLegacyFile()
    {
        var contentRoot = Path.Combine(_testRoot, "wwwroot");
        var homeDir = Path.Combine(_testRoot, "home");
        var legacyDataDir = Path.Combine(homeDir, "data");
        var shareDir = Path.Combine(_testRoot, "watr-share");
        Directory.CreateDirectory(legacyDataDir);
        Directory.CreateDirectory(shareDir);

        var legacyDbPath = Path.Combine(legacyDataDir, "watr.db");
        CreateSampleSqliteDatabase(legacyDbPath, "keep-legacy");

        var options = new StorageOptions { AzureSharePath = shareDir, ArchiveLegacyDatabase = false };
        var env = new StorageEnvironment(contentRoot, IsAzureAppService: true, HomeDirectory: homeDir);
        var resolved = PersistentStorageService.Resolve("Data Source=App_Data/watr.db", options, env);

        var result = PersistentStorageService.EnsureDatabaseMigrated(resolved, options, NullLogger.Instance);

        Assert.True(result.Migrated);
        Assert.Null(result.ArchivePath);
        Assert.Equal("keep-legacy", ReadSampleSqliteValue(Path.Combine(shareDir, "watr.db")));
        Assert.True(File.Exists(legacyDbPath));
    }

    private static void CreateSampleSqliteDatabase(string path, string value, bool enableWalWithoutCheckpoint = false)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        if (enableWalWithoutCheckpoint)
        {
            using var walCmd = conn.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
            walCmd.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SampleRecords (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Value TEXT NOT NULL
            );
            INSERT INTO SampleRecords (Value) VALUES ($val);
            """;
        cmd.Parameters.AddWithValue("$val", value);
        cmd.ExecuteNonQuery();

        conn.Close();
        SqliteConnection.ClearPool(conn);
    }

    private static string ReadSampleSqliteValue(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM SampleRecords ORDER BY Id DESC LIMIT 1;";
        var result = Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;

        conn.Close();
        SqliteConnection.ClearPool(conn);
        return result;
    }
}
