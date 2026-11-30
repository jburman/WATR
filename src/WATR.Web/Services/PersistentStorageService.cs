using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace WATR.Web.Services;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Optional explicit override for the persistent data directory (SQLite DB and ONNX models).
    /// When empty, Azure App Service uses <see cref="AzureSharePath"/> if mounted, falling back to $HOME/data.
    /// </summary>
    public string? DataPath { get; set; }

    /// <summary>
    /// Mount path of the attached Azure App Service share drive (e.g. /watr).
    /// </summary>
    public string AzureSharePath { get; set; } = "/watr";

    /// <summary>
    /// When true, archives the legacy SQLite database file on App Service storage after it has been
    /// successfully moved and verified in the new persistent storage location.
    /// </summary>
    public bool ArchiveLegacyDatabase { get; set; } = true;
}

public sealed record StorageEnvironment(
    string ContentRootPath,
    bool IsAzureAppService,
    string? HomeDirectory)
{
    public static StorageEnvironment FromCurrentProcess(string contentRootPath) =>
        new(
            ContentRootPath: contentRootPath,
            IsAzureAppService:
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID")),
            HomeDirectory: Environment.GetEnvironmentVariable("HOME"));
}

public sealed record ResolvedStorageSettings(
    string DataRoot,
    string ConnectionString,
    string? DatabaseFilePath,
    bool UsingAzureShare,
    string? FallbackReason,
    IReadOnlyList<string> LegacyDatabaseCandidates,
    string? ArchiveDirectory);

public sealed record DatabaseMigrationResult(
    bool Migrated,
    string? SourcePath,
    string? TargetPath,
    string? ArchivePath);

public static class PersistentStorageService
{
    private static readonly string[] SqliteSidecarSuffixes = ["-wal", "-shm", "-journal"];

    public static ResolvedStorageSettings Resolve(
        string rawConnectionString,
        StorageOptions options,
        StorageEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        var (dataRoot, usingAzureShare, fallbackReason) = ResolveDataRoot(options, environment);

        var csBuilder = new SqliteConnectionStringBuilder(rawConnectionString);
        var dataSource = csBuilder.DataSource;

        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
            csBuilder.Mode == SqliteOpenMode.Memory)
        {
            return new ResolvedStorageSettings(
                DataRoot: dataRoot,
                ConnectionString: rawConnectionString,
                DatabaseFilePath: null,
                UsingAzureShare: usingAzureShare,
                FallbackReason: fallbackReason,
                LegacyDatabaseCandidates: Array.Empty<string>(),
                ArchiveDirectory: null);
        }

        string resolvedConnectionString;
        string databaseFilePath;

        if (Path.IsPathRooted(dataSource))
        {
            resolvedConnectionString = rawConnectionString;
            databaseFilePath = dataSource;
        }
        else if (!string.IsNullOrWhiteSpace(options.DataPath) || environment.IsAzureAppService)
        {
            var dbFileName = Path.GetFileName(dataSource);
            databaseFilePath = Path.Combine(dataRoot, dbFileName);
            csBuilder.DataSource = databaseFilePath;
            resolvedConnectionString = csBuilder.ToString();
        }
        else
        {
            resolvedConnectionString = rawConnectionString;
            databaseFilePath = Path.Combine(environment.ContentRootPath, dataSource);
        }

        var legacyCandidates = BuildLegacyCandidates(
            dataSource,
            databaseFilePath,
            options,
            environment);

        var archiveDirectory = environment.IsAzureAppService && !string.IsNullOrEmpty(environment.HomeDirectory)
            ? Path.Combine(environment.HomeDirectory, "data", "archive")
            : null;

        return new ResolvedStorageSettings(
            DataRoot: dataRoot,
            ConnectionString: resolvedConnectionString,
            DatabaseFilePath: databaseFilePath,
            UsingAzureShare: usingAzureShare,
            FallbackReason: fallbackReason,
            LegacyDatabaseCandidates: legacyCandidates,
            ArchiveDirectory: archiveDirectory);
    }

    public static DatabaseMigrationResult EnsureDatabaseMigrated(
        ResolvedStorageSettings settings,
        StorageOptions options,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        if (!string.IsNullOrWhiteSpace(settings.FallbackReason))
        {
            logger.LogWarning("{FallbackReason}", settings.FallbackReason);
        }

        if (string.IsNullOrWhiteSpace(settings.DatabaseFilePath))
        {
            return new DatabaseMigrationResult(false, null, null, null);
        }

        var targetPath = settings.DatabaseFilePath;
        var targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
        {
            logger.LogInformation("Creating database directory: {Dir}", targetDir);
            Directory.CreateDirectory(targetDir);
        }

        if (File.Exists(targetPath))
        {
            foreach (var candidate in settings.LegacyDatabaseCandidates)
            {
                if (File.Exists(candidate))
                {
                    logger.LogWarning(
                        "Target SQLite database '{Target}' already exists; legacy database at '{Legacy}' was left untouched.",
                        targetPath,
                        candidate);
                }
            }

            return new DatabaseMigrationResult(false, null, targetPath, null);
        }

        string? sourcePath = null;
        foreach (var candidate in settings.LegacyDatabaseCandidates)
        {
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
            {
                sourcePath = candidate;
                break;
            }
        }

        if (sourcePath is null)
        {
            return new DatabaseMigrationResult(false, null, targetPath, null);
        }

        logger.LogInformation(
            "Migrating SQLite database from App Service storage '{Source}' to '{Target}'...",
            sourcePath,
            targetPath);

        // If WAL sidecar exists, checkpoint it so all committed pages are flushed into the main .db file before copy.
        CheckpointWalIfPresent(sourcePath, logger);

        var sourceLength = new FileInfo(sourcePath).Length;
        var sourceHash = ComputeSha256Hex(sourcePath);

        var tempTargetPath = targetPath + ".migrating";
        try
        {
            CopyFileWithFlush(sourcePath, tempTargetPath);

            var stagedLength = new FileInfo(tempTargetPath).Length;
            if (stagedLength != sourceLength)
            {
                throw new IOException(
                    $"SQLite database migration size mismatch: expected {sourceLength} bytes, got {stagedLength} bytes at '{tempTargetPath}'.");
            }

            var stagedHash = ComputeSha256Hex(tempTargetPath);
            if (!string.Equals(stagedHash, sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"SQLite database migration checksum mismatch for '{tempTargetPath}': expected {sourceHash}, got {stagedHash}.");
            }

            File.Move(tempTargetPath, targetPath, overwrite: false);
        }
        catch
        {
            TryDeleteFile(tempTargetPath);
            throw;
        }

        // Verify the moved database is intact and readable by SQLite on the destination storage before archiving the old file.
        try
        {
            if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != sourceLength)
            {
                throw new IOException(
                    $"Moved SQLite database at '{targetPath}' failed post-move size verification.");
            }

            VerifySqliteReadable(targetPath);
        }
        catch
        {
            TryDeleteFile(targetPath);
            throw;
        }

        logger.LogInformation(
            "Successfully moved and verified SQLite database at '{Target}' ({Bytes} bytes, SHA-256: {Hash}).",
            targetPath,
            sourceLength,
            sourceHash);

        string? archivePath = null;
        if (options.ArchiveLegacyDatabase)
        {
            archivePath = ArchiveLegacyDatabase(sourcePath, settings.ArchiveDirectory, logger);
        }

        return new DatabaseMigrationResult(true, sourcePath, targetPath, archivePath);
    }

    private static (string DataRoot, bool UsingAzureShare, string? FallbackReason) ResolveDataRoot(
        StorageOptions options,
        StorageEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(options.DataPath))
        {
            var configuredPath = Path.IsPathRooted(options.DataPath)
                ? options.DataPath
                : Path.Combine(environment.ContentRootPath, options.DataPath);

            var matchesAzureShare =
                environment.IsAzureAppService &&
                !string.IsNullOrWhiteSpace(options.AzureSharePath) &&
                PathsEqual(configuredPath, options.AzureSharePath);

            return (configuredPath, matchesAzureShare, null);
        }

        if (environment.IsAzureAppService)
        {
            if (!string.IsNullOrWhiteSpace(options.AzureSharePath) && Directory.Exists(options.AzureSharePath))
            {
                return (options.AzureSharePath, true, null);
            }

            if (!string.IsNullOrEmpty(environment.HomeDirectory))
            {
                var homeDataDir = Path.Combine(environment.HomeDirectory, "data");
                var reason = !string.IsNullOrWhiteSpace(options.AzureSharePath)
                    ? $"Azure share drive path '{options.AzureSharePath}' was not found; falling back to App Service storage '{homeDataDir}'."
                    : null;
                return (homeDataDir, false, reason);
            }
        }

        return (Path.Combine(environment.ContentRootPath, "App_Data"), false, null);
    }

    private static IReadOnlyList<string> BuildLegacyCandidates(
        string rawDataSource,
        string targetDatabaseFilePath,
        StorageOptions options,
        StorageEnvironment environment)
    {
        if (!environment.IsAzureAppService && string.IsNullOrWhiteSpace(options.DataPath))
        {
            return Array.Empty<string>();
        }

        var dbFileName = Path.GetFileName(targetDatabaseFilePath);
        if (string.IsNullOrWhiteSpace(dbFileName))
        {
            return Array.Empty<string>();
        }

        var candidates = new List<string>();

        if (!string.IsNullOrEmpty(environment.HomeDirectory))
        {
            AddCandidateIfDistinct(
                candidates,
                Path.Combine(environment.HomeDirectory, "data", dbFileName),
                targetDatabaseFilePath);
        }

        var wwwrootCandidate = !Path.IsPathRooted(rawDataSource)
            ? Path.Combine(environment.ContentRootPath, rawDataSource)
            : Path.Combine(environment.ContentRootPath, "App_Data", dbFileName);

        AddCandidateIfDistinct(candidates, wwwrootCandidate, targetDatabaseFilePath);

        return candidates;
    }

    private static void AddCandidateIfDistinct(List<string> candidates, string candidate, string targetPath)
    {
        if (PathsEqual(candidate, targetPath))
        {
            return;
        }

        if (!candidates.Any(existing => PathsEqual(existing, candidate)))
        {
            candidates.Add(candidate);
        }
    }

    private static void CheckpointWalIfPresent(string sourcePath, ILogger logger)
    {
        var walPath = sourcePath + "-wal";
        if (!File.Exists(walPath) || new FileInfo(walPath).Length == 0)
        {
            return;
        }

        logger.LogInformation("Found non-empty WAL file '{WalPath}'; checkpointing legacy SQLite database before move.", walPath);

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using (var checkpointCmd = conn.CreateCommand())
        {
            checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpointCmd.ExecuteNonQuery();
        }

        using (var journalCmd = conn.CreateCommand())
        {
            journalCmd.CommandText = "PRAGMA journal_mode = DELETE;";
            journalCmd.ExecuteNonQuery();
        }

        conn.Close();
        SqliteConnection.ClearPool(conn);
    }

    private static void CopyFileWithFlush(string sourcePath, string destinationPath)
    {
        const int bufferSize = 81920;
        using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        using var destStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize);
        sourceStream.CopyTo(destStream, bufferSize);
        destStream.Flush(flushToDisk: true);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hashBytes = SHA256.HashData(stream);
        return Convert.ToHexString(hashBytes);
    }

    private static void VerifySqliteReadable(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
        _ = cmd.ExecuteScalar();

        conn.Close();
        SqliteConnection.ClearPool(conn);
    }

    private static string? ArchiveLegacyDatabase(string sourcePath, string? configuredArchiveDir, ILogger logger)
    {
        var sourceDir = Path.GetDirectoryName(sourcePath)!;
        var archiveDir = !string.IsNullOrWhiteSpace(configuredArchiveDir)
            ? configuredArchiveDir
            : Path.Combine(sourceDir, "archive");

        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        var filesToArchive = new List<string> { sourcePath };

        foreach (var suffix in SqliteSidecarSuffixes)
        {
            var sidecarPath = sourcePath + suffix;
            if (File.Exists(sidecarPath))
            {
                filesToArchive.Add(sidecarPath);
            }
        }

        try
        {
            Directory.CreateDirectory(archiveDir);

            var zipPath = BuildUniquePath(archiveDir, $"{baseName}-{timestamp}", ".zip");
            var tempZipPath = zipPath + ".tmp";

            try
            {
                using (var archive = ZipFile.Open(tempZipPath, ZipArchiveMode.Create))
                {
                    foreach (var file in filesToArchive)
                    {
                        archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                    }
                }

                if (!File.Exists(tempZipPath) || new FileInfo(tempZipPath).Length == 0)
                {
                    throw new IOException($"Archive file '{tempZipPath}' was not created or is empty.");
                }

                File.Move(tempZipPath, zipPath, overwrite: false);
            }
            catch
            {
                TryDeleteFile(tempZipPath);
                throw;
            }

            foreach (var file in filesToArchive)
            {
                TryDeleteFile(file);
            }

            logger.LogInformation(
                "Archived legacy SQLite database '{Source}' to '{ArchivePath}' and removed original file from App Service storage.",
                sourcePath,
                zipPath);

            return zipPath;
        }
        catch (Exception zipEx)
        {
            logger.LogWarning(
                zipEx,
                "Failed to create zip archive for legacy SQLite database '{Source}'; falling back to moving file into archive directory.",
                sourcePath);

            try
            {
                Directory.CreateDirectory(archiveDir);
                var fallbackPath = BuildUniquePath(archiveDir, $"{Path.GetFileName(sourcePath)}.{timestamp}", ".bak");
                File.Move(sourcePath, fallbackPath, overwrite: false);

                foreach (var suffix in SqliteSidecarSuffixes)
                {
                    var sidecarPath = sourcePath + suffix;
                    if (File.Exists(sidecarPath))
                    {
                        File.Move(sidecarPath, fallbackPath + suffix, overwrite: false);
                    }
                }

                logger.LogInformation(
                    "Archived legacy SQLite database '{Source}' to '{ArchivePath}' via file move.",
                    sourcePath,
                    fallbackPath);

                return fallbackPath;
            }
            catch (Exception moveEx)
            {
                logger.LogError(
                    moveEx,
                    "SQLite database was successfully moved to target storage, but archiving legacy file '{Source}' failed. Original file remains at '{Source}'.",
                    sourcePath,
                    sourcePath);
                return null;
            }
        }
    }

    private static string BuildUniquePath(string directory, string stem, string extension)
    {
        var candidate = Path.Combine(directory, stem + extension);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }

    private static bool PathsEqual(string pathA, string pathB)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedA = Path.GetFullPath(pathA).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedB = Path.GetFullPath(pathB).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalizedA, normalizedB, comparison);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
