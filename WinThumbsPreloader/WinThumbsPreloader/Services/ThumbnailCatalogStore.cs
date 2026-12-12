#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    public sealed class CatalogVolumeRecord
    {
        public string VolumeId { get; init; } = string.Empty;
        public VolumeKind Kind { get; init; }
        public string? VolumeGuid { get; init; }
        public uint? VolumeSerialNumber { get; init; }
        public string? UncRoot { get; init; }
        public string? LastMountLetter { get; init; }
        public string? Label { get; init; }
        public long FirstSeenUtcTicks { get; init; }
        public long LastSeenOnlineUtcTicks { get; init; }
        public bool IsPinned { get; init; }
    }

    public sealed class CatalogEntryRecord
    {
        public ulong CacheHash { get; init; }
        public string VolumeId { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public bool IsDirectory { get; init; }
        public long LastWriteUtcTicks { get; init; }
        public long LastSeenUtcTicks { get; init; }
    }

    public sealed class CatalogEntryUpsert
    {
        public ulong CacheHash { get; init; }
        public string VolumeId { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public bool IsDirectory { get; init; }
        public long LastWriteUtcTicks { get; init; }
        public long LastSeenUtcTicks { get; init; }
    }

    public sealed class CatalogStatsSnapshot
    {
        public string DatabasePath { get; init; } = string.Empty;
        public long TotalEntries { get; init; }
        public long DistinctHashes { get; init; }
        public int VolumeCount { get; init; }
        public int PinnedVolumeCount { get; init; }
        public long DatabaseBytes { get; init; }
        public long LastIndexedUtcTicks { get; init; }
    }

    /// <summary>
    /// Durable SQLite WAL catalog mapping Windows 64-bit <c>ThumbnailCacheId</c> hashes back to
    /// canonical volume identities (<c>VolumeGuid</c> / UNC share) and relative paths.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ThumbnailCatalogStore
    {
        private const string SchemaSql = """
            CREATE TABLE IF NOT EXISTS volumes (
                volume_id TEXT PRIMARY KEY,
                volume_kind INTEGER NOT NULL,
                volume_guid TEXT,
                volume_serial INTEGER,
                unc_root TEXT,
                last_mount_letter TEXT,
                label TEXT,
                first_seen_utc INTEGER NOT NULL,
                last_seen_online_utc INTEGER NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS catalog_entries (
                cache_hash INTEGER NOT NULL,
                volume_id TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                is_directory INTEGER NOT NULL,
                last_write_utc_ticks INTEGER NOT NULL,
                last_seen_utc INTEGER NOT NULL,
                PRIMARY KEY (cache_hash, volume_id, relative_path),
                FOREIGN KEY (volume_id) REFERENCES volumes(volume_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS catalog_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_catalog_entries_hash ON catalog_entries(cache_hash);
            CREATE INDEX IF NOT EXISTS idx_catalog_entries_volume ON catalog_entries(volume_id);
            CREATE INDEX IF NOT EXISTS idx_catalog_entries_vol_path ON catalog_entries(volume_id, relative_path);
            """;

        private readonly object _initSync = new object();
        private bool _schemaInitialized;

        public string DatabasePath { get; }

        public ThumbnailCatalogStore(string? databasePath = null)
        {
            DatabasePath = string.IsNullOrWhiteSpace(databasePath)
                ? GetDefaultDatabasePath()
                : databasePath.Trim();
        }

        public static string GetDefaultDatabasePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.GetTempPath();
            }
            return Path.Combine(localAppData, "WinThumbsPreloader", "Catalog", "thumb-catalog.db");
        }

        private NativeSqliteConnection OpenConfiguredConnection()
        {
            NativeSqliteConnection conn = NativeSqliteConnection.Open(DatabasePath);
            try
            {
                conn.ExecuteNonQuery("PRAGMA synchronous=NORMAL;");
                conn.ExecuteNonQuery("PRAGMA foreign_keys=ON;");

                if (!Volatile.Read(ref _schemaInitialized))
                {
                    lock (_initSync)
                    {
                        if (!Volatile.Read(ref _schemaInitialized))
                        {
                            conn.ExecuteNonQuery("PRAGMA journal_mode=WAL;");
                            conn.ExecuteNonQuery(SchemaSql);
                            Volatile.Write(ref _schemaInitialized, true);
                        }
                    }
                }

                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        public void Initialize()
        {
            using NativeSqliteConnection conn = OpenConfiguredConnection();
        }

        public string QueryJournalMode()
        {
            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteStatement stmt = conn.Prepare("PRAGMA journal_mode;");
            return stmt.StepRow() ? stmt.GetString(0) : string.Empty;
        }

        public void CheckpointTruncate()
        {
            if (!File.Exists(DatabasePath))
                return;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            conn.CheckpointTruncate();
        }

        private const string UpsertVolumeSql = """
            INSERT INTO volumes (
                volume_id, volume_kind, volume_guid, volume_serial, unc_root,
                last_mount_letter, label, first_seen_utc, last_seen_online_utc, is_pinned
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, 0)
            ON CONFLICT(volume_id) DO UPDATE SET
                volume_kind = CASE WHEN excluded.volume_kind != 4 THEN excluded.volume_kind ELSE volumes.volume_kind END,
                volume_guid = COALESCE(excluded.volume_guid, volumes.volume_guid),
                volume_serial = COALESCE(excluded.volume_serial, volumes.volume_serial),
                unc_root = COALESCE(excluded.unc_root, volumes.unc_root),
                last_mount_letter = COALESCE(excluded.last_mount_letter, volumes.last_mount_letter),
                label = COALESCE(excluded.label, volumes.label),
                last_seen_online_utc = CASE
                    WHEN excluded.last_seen_online_utc > volumes.last_seen_online_utc
                    THEN excluded.last_seen_online_utc
                    ELSE volumes.last_seen_online_utc
                END;
            """;

        private const string UpsertEntrySql = """
            INSERT INTO catalog_entries (
                cache_hash, volume_id, relative_path, is_directory, last_write_utc_ticks, last_seen_utc
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6)
            ON CONFLICT(cache_hash, volume_id, relative_path) DO UPDATE SET
                is_directory = excluded.is_directory,
                last_write_utc_ticks = excluded.last_write_utc_ticks,
                last_seen_utc = excluded.last_seen_utc;
            """;

        private const string UpsertMetaSql = """
            INSERT INTO catalog_meta (key, value) VALUES ('last_indexed_utc_ticks', ?1)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;

        public BulkUpsertSession BeginBulkUpsertSession()
        {
            return new BulkUpsertSession(OpenConfiguredConnection());
        }

        public void UpsertVolumesAndEntriesBatch(
            IReadOnlyCollection<VolumeDescriptor> volumes,
            IReadOnlyCollection<CatalogEntryUpsert> entries,
            long? recordLastIndexedUtcTicks = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(volumes);
            ArgumentNullException.ThrowIfNull(entries);

            if (volumes.Count == 0 && entries.Count == 0 && !recordLastIndexedUtcTicks.HasValue)
                return;

            using BulkUpsertSession session = BeginBulkUpsertSession();
            session.CommitBatch(volumes, entries, recordLastIndexedUtcTicks, cancellationToken);
        }

        private static void BindAndStepVolume(NativeSqliteStatement volStmt, VolumeDescriptor vol, long nowTicks)
        {
            long seenOnline = vol.Status == VolumeProbeStatus.Online ? nowTicks : 0L;
            volStmt.ResetAndClearBindings();
            volStmt.BindText(1, vol.VolumeId);
            volStmt.BindInt(2, (int)vol.Kind);
            volStmt.BindText(3, vol.VolumeGuid);
            if (vol.VolumeSerialNumber.HasValue)
                volStmt.BindInt64(4, unchecked((long)vol.VolumeSerialNumber.Value));
            else
                volStmt.BindNull(4);
            volStmt.BindText(5, vol.UncRoot);
            volStmt.BindText(6, vol.DriveLetter);
            volStmt.BindText(7, vol.Label);
            volStmt.BindInt64(8, nowTicks);
            volStmt.BindInt64(9, seenOnline);
            volStmt.ExecuteStep();
        }

        private static void BindAndStepEntry(NativeSqliteStatement entryStmt, CatalogEntryUpsert entry, long nowTicks)
        {
            entryStmt.ResetAndClearBindings();
            entryStmt.BindUInt64(1, entry.CacheHash);
            entryStmt.BindText(2, entry.VolumeId);
            entryStmt.BindText(3, entry.RelativePath ?? string.Empty);
            entryStmt.BindInt(4, entry.IsDirectory ? 1 : 0);
            entryStmt.BindInt64(5, entry.LastWriteUtcTicks);
            entryStmt.BindInt64(6, entry.LastSeenUtcTicks > 0 ? entry.LastSeenUtcTicks : nowTicks);
            entryStmt.ExecuteStep();
        }

        /// <summary>
        /// Persistent single-connection WAL session with prepared statements for high-throughput bulk catalog commits.
        /// </summary>
        public sealed class BulkUpsertSession : IDisposable
        {
            private readonly NativeSqliteConnection _conn;
            private readonly NativeSqliteStatement _volStmt;
            private readonly NativeSqliteStatement _entryStmt;
            private NativeSqliteStatement? _metaStmt;
            private bool _disposed;

            internal BulkUpsertSession(NativeSqliteConnection conn)
            {
                _conn = conn;
                try
                {
                    _volStmt = _conn.Prepare(UpsertVolumeSql);
                    _entryStmt = _conn.Prepare(UpsertEntrySql);
                }
                catch
                {
                    _volStmt?.Dispose();
                    _conn.Dispose();
                    throw;
                }
            }

            public void CommitBatch(
                IReadOnlyCollection<VolumeDescriptor> volumes,
                IReadOnlyCollection<CatalogEntryUpsert> entries,
                long? recordLastIndexedUtcTicks = null,
                CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentNullException.ThrowIfNull(volumes);
                ArgumentNullException.ThrowIfNull(entries);

                if (volumes.Count == 0 && entries.Count == 0 && !recordLastIndexedUtcTicks.HasValue)
                    return;

                long nowTicks = DateTime.UtcNow.Ticks;
                using NativeSqliteTransaction tx = _conn.BeginImmediateTransaction();

                foreach (VolumeDescriptor vol in volumes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(vol.VolumeId))
                        continue;

                    BindAndStepVolume(_volStmt, vol, nowTicks);
                }

                foreach (CatalogEntryUpsert entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.CacheHash == 0 || string.IsNullOrWhiteSpace(entry.VolumeId))
                        continue;

                    BindAndStepEntry(_entryStmt, entry, nowTicks);
                }

                if (recordLastIndexedUtcTicks.HasValue)
                {
                    _metaStmt ??= _conn.Prepare(UpsertMetaSql);
                    _metaStmt.ResetAndClearBindings();
                    _metaStmt.BindText(1, recordLastIndexedUtcTicks.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    _metaStmt.ExecuteStep();
                }

                tx.Commit();
            }

            public void Dispose()
            {
                if (_disposed)
                    return;

                _disposed = true;
                try { _metaStmt?.Dispose(); } catch { }
                try { _entryStmt.Dispose(); } catch { }
                try { _volStmt.Dispose(); } catch { }
                try { _conn.Dispose(); } catch { }
            }
        }

        public Dictionary<string, long> GetIndexedFileTimestampsForVolume(
            string volumeId,
            CancellationToken cancellationToken = default)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(volumeId))
                return result;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteStatement stmt = conn.Prepare("""
                SELECT relative_path, MAX(last_write_utc_ticks)
                FROM catalog_entries
                WHERE volume_id = ?1 AND is_directory = 0
                GROUP BY relative_path;
                """);
            stmt.BindText(1, volumeId);

            while (stmt.StepRow())
            {
                cancellationToken.ThrowIfCancellationRequested();
                result[stmt.GetString(0)] = stmt.GetInt64(1);
            }

            return result;
        }

        public IReadOnlyList<CatalogVolumeRecord> GetAllVolumes()
        {
            var list = new List<CatalogVolumeRecord>();
            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteStatement stmt = conn.Prepare("""
                SELECT volume_id, volume_kind, volume_guid, volume_serial, unc_root,
                       last_mount_letter, label, first_seen_utc, last_seen_online_utc, is_pinned
                FROM volumes
                ORDER BY first_seen_utc ASC, volume_id ASC;
                """);

            while (stmt.StepRow())
            {
                long? rawSerial = stmt.GetNullableInt64(3);
                list.Add(new CatalogVolumeRecord
                {
                    VolumeId = stmt.GetString(0),
                    Kind = (VolumeKind)stmt.GetInt(1),
                    VolumeGuid = stmt.GetNullableString(2),
                    VolumeSerialNumber = rawSerial.HasValue ? unchecked((uint)rawSerial.Value) : null,
                    UncRoot = stmt.GetNullableString(4),
                    LastMountLetter = stmt.GetNullableString(5),
                    Label = stmt.GetNullableString(6),
                    FirstSeenUtcTicks = stmt.GetInt64(7),
                    LastSeenOnlineUtcTicks = stmt.GetInt64(8),
                    IsPinned = stmt.GetInt(9) != 0
                });
            }

            return list;
        }

        public bool SetVolumePinned(string volumeId, bool pinned)
        {
            if (string.IsNullOrWhiteSpace(volumeId))
                return false;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteTransaction tx = conn.BeginImmediateTransaction();

            int updated;
            using (NativeSqliteStatement stmt = conn.Prepare("UPDATE volumes SET is_pinned = ?1 WHERE volume_id = ?2;"))
            {
                stmt.BindInt(1, pinned ? 1 : 0);
                stmt.BindText(2, volumeId.Trim());
                stmt.ExecuteStep();
                updated = conn.GetLastChanges();
            }

            tx.Commit();
            return updated > 0;
        }

        public void EnsureVolumePinnedOrCreate(VolumeDescriptor volume, bool pinned)
        {
            ArgumentNullException.ThrowIfNull(volume);
            if (string.IsNullOrWhiteSpace(volume.VolumeId))
                return;

            long nowTicks = DateTime.UtcNow.Ticks;
            long seenOnline = volume.Status == VolumeProbeStatus.Online ? nowTicks : 0L;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteTransaction tx = conn.BeginImmediateTransaction();
            using (NativeSqliteStatement stmt = conn.Prepare("""
                INSERT INTO volumes (
                    volume_id, volume_kind, volume_guid, volume_serial, unc_root,
                    last_mount_letter, label, first_seen_utc, last_seen_online_utc, is_pinned
                ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
                ON CONFLICT(volume_id) DO UPDATE SET
                    volume_kind = CASE WHEN excluded.volume_kind != 4 THEN excluded.volume_kind ELSE volumes.volume_kind END,
                    volume_guid = COALESCE(excluded.volume_guid, volumes.volume_guid),
                    volume_serial = COALESCE(excluded.volume_serial, volumes.volume_serial),
                    unc_root = COALESCE(excluded.unc_root, volumes.unc_root),
                    last_mount_letter = COALESCE(excluded.last_mount_letter, volumes.last_mount_letter),
                    label = COALESCE(excluded.label, volumes.label),
                    last_seen_online_utc = CASE
                        WHEN excluded.last_seen_online_utc > volumes.last_seen_online_utc
                        THEN excluded.last_seen_online_utc
                        ELSE volumes.last_seen_online_utc
                    END,
                    is_pinned = excluded.is_pinned;
                """))
            {
                stmt.BindText(1, volume.VolumeId);
                stmt.BindInt(2, (int)volume.Kind);
                stmt.BindText(3, volume.VolumeGuid);
                if (volume.VolumeSerialNumber.HasValue)
                    stmt.BindInt64(4, unchecked((long)volume.VolumeSerialNumber.Value));
                else
                    stmt.BindNull(4);
                stmt.BindText(5, volume.UncRoot);
                stmt.BindText(6, volume.DriveLetter);
                stmt.BindText(7, volume.Label);
                stmt.BindInt64(8, nowTicks);
                stmt.BindInt64(9, seenOnline);
                stmt.BindInt(10, pinned ? 1 : 0);
                stmt.ExecuteStep();
            }

            tx.Commit();
        }

        public IReadOnlyList<CatalogEntryRecord> GetAllEntries(CancellationToken cancellationToken = default)
        {
            var list = new List<CatalogEntryRecord>();
            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteStatement stmt = conn.Prepare("""
                SELECT cache_hash, volume_id, relative_path, is_directory, last_write_utc_ticks, last_seen_utc
                FROM catalog_entries;
                """);

            while (stmt.StepRow())
            {
                cancellationToken.ThrowIfCancellationRequested();
                list.Add(ReadEntryRow(stmt));
            }

            return list;
        }

        public Dictionary<ulong, List<CatalogEntryRecord>> GetEntriesForHashes(
            IReadOnlyCollection<ulong> hashes,
            CancellationToken cancellationToken = default)
        {
            var result = new Dictionary<ulong, List<CatalogEntryRecord>>();
            if (hashes == null || hashes.Count == 0)
                return result;

            ulong[] uniqueHashes = hashes.Distinct().ToArray();
            const int chunkSize = 400;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            for (int offset = 0; offset < uniqueHashes.Length; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(chunkSize, uniqueHashes.Length - offset);
                string placeholders = string.Join(",", Enumerable.Range(1, count).Select(i => $"?{i}"));

                using NativeSqliteStatement stmt = conn.Prepare(
                    $"SELECT cache_hash, volume_id, relative_path, is_directory, last_write_utc_ticks, last_seen_utc " +
                    $"FROM catalog_entries WHERE cache_hash IN ({placeholders});");

                for (int i = 0; i < count; i++)
                {
                    stmt.BindUInt64(i + 1, uniqueHashes[offset + i]);
                }

                while (stmt.StepRow())
                {
                    CatalogEntryRecord record = ReadEntryRow(stmt);
                    if (!result.TryGetValue(record.CacheHash, out List<CatalogEntryRecord>? list))
                    {
                        list = new List<CatalogEntryRecord>();
                        result[record.CacheHash] = list;
                    }
                    list.Add(record);
                }
            }

            return result;
        }

        public int RemoveEntriesByHashes(
            IReadOnlyCollection<ulong> hashes,
            CancellationToken cancellationToken = default)
        {
            if (hashes == null || hashes.Count == 0)
                return 0;

            ulong[] uniqueHashes = hashes.Distinct().ToArray();
            const int chunkSize = 400;
            int totalRemoved = 0;

            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteTransaction tx = conn.BeginImmediateTransaction();

            for (int offset = 0; offset < uniqueHashes.Length; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(chunkSize, uniqueHashes.Length - offset);
                string placeholders = string.Join(",", Enumerable.Range(1, count).Select(i => $"?{i}"));

                using NativeSqliteStatement stmt = conn.Prepare(
                    $"DELETE FROM catalog_entries WHERE cache_hash IN ({placeholders});");

                for (int i = 0; i < count; i++)
                {
                    stmt.BindUInt64(i + 1, uniqueHashes[offset + i]);
                }

                stmt.ExecuteStep();
                totalRemoved += conn.GetLastChanges();
            }

            tx.Commit();
            return totalRemoved;
        }

        public int RemoveEntriesForVolumePaths(
            string volumeId,
            IReadOnlyCollection<(ulong CacheHash, string RelativePath)> entriesToDelete,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(volumeId) || entriesToDelete == null || entriesToDelete.Count == 0)
                return 0;

            int totalRemoved = 0;
            using NativeSqliteConnection conn = OpenConfiguredConnection();
            using NativeSqliteTransaction tx = conn.BeginImmediateTransaction();
            using NativeSqliteStatement stmt = conn.Prepare(
                "DELETE FROM catalog_entries WHERE volume_id = ?1 AND cache_hash = ?2 AND relative_path = ?3;");

            foreach ((ulong cacheHash, string relPath) in entriesToDelete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stmt.ResetAndClearBindings();
                stmt.BindText(1, volumeId);
                stmt.BindUInt64(2, cacheHash);
                stmt.BindText(3, relPath ?? string.Empty);
                stmt.ExecuteStep();
                totalRemoved += conn.GetLastChanges();
            }

            tx.Commit();
            return totalRemoved;
        }

        public CatalogStatsSnapshot GetCatalogStats()
        {
            using NativeSqliteConnection conn = OpenConfiguredConnection();

            long totalEntries = 0;
            long distinctHashes = 0;
            using (NativeSqliteStatement s1 = conn.Prepare("SELECT COUNT(*), COUNT(DISTINCT cache_hash) FROM catalog_entries;"))
            {
                if (s1.StepRow())
                {
                    totalEntries = s1.GetInt64(0);
                    distinctHashes = s1.GetInt64(1);
                }
            }

            int volCount = 0;
            int pinnedCount = 0;
            using (NativeSqliteStatement s2 = conn.Prepare("SELECT COUNT(*), COALESCE(SUM(CASE WHEN is_pinned != 0 THEN 1 ELSE 0 END), 0) FROM volumes;"))
            {
                if (s2.StepRow())
                {
                    volCount = s2.GetInt(0);
                    pinnedCount = s2.GetInt(1);
                }
            }

            long lastIndexedTicks = 0;
            using (NativeSqliteStatement s3 = conn.Prepare("SELECT value FROM catalog_meta WHERE key = 'last_indexed_utc_ticks';"))
            {
                if (s3.StepRow() && long.TryParse(s3.GetString(0), out long parsed))
                {
                    lastIndexedTicks = parsed;
                }
            }

            long dbBytes = 0;
            foreach (string candidate in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
            {
                try
                {
                    if (File.Exists(candidate))
                        dbBytes += new FileInfo(candidate).Length;
                }
                catch { }
            }

            return new CatalogStatsSnapshot
            {
                DatabasePath = DatabasePath,
                TotalEntries = totalEntries,
                DistinctHashes = distinctHashes,
                VolumeCount = volCount,
                PinnedVolumeCount = pinnedCount,
                DatabaseBytes = dbBytes,
                LastIndexedUtcTicks = lastIndexedTicks
            };
        }

        private static CatalogEntryRecord ReadEntryRow(NativeSqliteStatement stmt) => new CatalogEntryRecord
        {
            CacheHash = stmt.GetUInt64(0),
            VolumeId = stmt.GetString(1),
            RelativePath = stmt.GetString(2),
            IsDirectory = stmt.GetInt(3) != 0,
            LastWriteUtcTicks = stmt.GetInt64(4),
            LastSeenUtcTicks = stmt.GetInt64(5)
        };
    }
}
