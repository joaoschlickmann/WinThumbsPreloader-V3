#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace WinThumbsPreloader.Services
{
    internal sealed class NativeSqliteException : Exception
    {
        public int ErrorCode { get; }

        public NativeSqliteException(int errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// Thin, hardened wrapper around Windows 10/11 built-in <c>winsqlite3.dll</c>
    /// (loaded strictly from System32) for zero-dependency WAL SQLite persistence.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class NativeSqliteConnection : IDisposable
    {
        private const int SQLITE_OK = 0;
        internal const int SQLITE_ROW = 100;
        internal const int SQLITE_DONE = 101;
        internal const int SQLITE_NULL = 5;

        private const int SQLITE_OPEN_READWRITE = 0x00000002;
        private const int SQLITE_OPEN_CREATE = 0x00000004;
        private const int SQLITE_OPEN_FULLMUTEX = 0x00010000;
        private const int SQLITE_CHECKPOINT_TRUNCATE = 3;

        private IntPtr _db;
        private bool _disposed;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr sqlite3_libversion();

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_open_v2(
            byte[] filenameUtf8,
            out IntPtr ppDb,
            int flags,
            IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_exec(
            IntPtr db,
            byte[] sqlUtf8,
            IntPtr callback,
            IntPtr callbackArg,
            IntPtr errmsgOut);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr sqlite3_errmsg(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_wal_checkpoint_v2(
            IntPtr db,
            IntPtr zDb,
            int eMode,
            out int pnLog,
            out int pnCkpt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_changes(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_prepare_v2(
            IntPtr db,
            byte[] sqlUtf8,
            int nByte,
            out IntPtr ppStmt,
            IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_bind_int(IntPtr stmt, int index, int value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_bind_null(IntPtr stmt, int index);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_bind_text(
            IntPtr stmt,
            int index,
            byte[] utf8Bytes,
            int byteCount,
            IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_clear_bindings(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_reset(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_type(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_int(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Winapi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

        private NativeSqliteConnection(IntPtr db)
        {
            _db = db;
        }

        internal IntPtr Handle
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _db;
            }
        }

        public static string GetLibraryVersion()
        {
            IntPtr ptr = sqlite3_libversion();
            return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? string.Empty) : string.Empty;
        }

        public static NativeSqliteConnection Open(string databasePath, int busyTimeoutMs = 5000)
        {
            if (string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));

            string? dir = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(dir))
                    throw new IOException($"Refusing to open SQLite database through a reparse point or junction: '{dir}'.");

                Directory.CreateDirectory(dir);
            }

            PathSecurity.EnsureSafeFileForWrite(databasePath);
            EnsureSafeSidecarForWrite(databasePath + "-wal");
            EnsureSafeSidecarForWrite(databasePath + "-shm");
            EnsureSafeSidecarForWrite(databasePath + "-journal");

            byte[] pathBytes = ToNullTerminatedUtf8(databasePath);
            int flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX;
            int rc = sqlite3_open_v2(pathBytes, out IntPtr db, flags, IntPtr.Zero);
            if (rc != SQLITE_OK || db == IntPtr.Zero)
            {
                string msg = db != IntPtr.Zero ? ReadErrorMessage(db) : $"sqlite3_open_v2 failed with code {rc}.";
                if (db != IntPtr.Zero)
                {
                    sqlite3_close_v2(db);
                }
                throw new NativeSqliteException(rc, msg);
            }

            var conn = new NativeSqliteConnection(db);
            try
            {
                sqlite3_busy_timeout(db, Math.Clamp(busyTimeoutMs, 100, 30000));
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Verifies a SQLite sidecar path is safe to write, retrying briefly on transient
        /// IO failures while SQLite unlinks -shm/-wal during concurrent WAL connection closes.
        /// </summary>
        private static void EnsureSafeSidecarForWrite(string sidecarPath)
        {
            const int maxAttempts = 5;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    PathSecurity.EnsureSafeFileForWrite(sidecarPath);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    // Windows reports STATUS_DELETE_PENDING as ERROR_ACCESS_DENIED (5) until
                    // SQLite finishes unlinking the sidecar; persistent junctions/ACLs still fail closed.
                    System.Threading.Thread.Sleep(10);
                }
            }
        }

        public void ExecuteNonQuery(string sql)
        {
            IntPtr db = Handle;
            byte[] sqlBytes = ToNullTerminatedUtf8(sql);
            int rc = sqlite3_exec(db, sqlBytes, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (rc != SQLITE_OK)
            {
                throw new NativeSqliteException(rc, ReadErrorMessage(db));
            }
        }

        public NativeSqliteStatement Prepare(string sql)
        {
            IntPtr db = Handle;
            byte[] sqlBytes = Encoding.UTF8.GetBytes(sql);
            int rc = sqlite3_prepare_v2(db, sqlBytes, sqlBytes.Length, out IntPtr stmt, IntPtr.Zero);
            if (rc != SQLITE_OK || stmt == IntPtr.Zero)
            {
                throw new NativeSqliteException(rc, ReadErrorMessage(db));
            }
            return new NativeSqliteStatement(db, stmt);
        }

        public int GetLastChanges() => sqlite3_changes(Handle);

        public void CheckpointTruncate()
        {
            if (_disposed || _db == IntPtr.Zero)
                return;

            sqlite3_wal_checkpoint_v2(_db, IntPtr.Zero, SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
        }

        public NativeSqliteTransaction BeginImmediateTransaction()
        {
            ExecuteNonQuery("BEGIN IMMEDIATE;");
            return new NativeSqliteTransaction(this);
        }

        internal void ThrowIfError(int rc)
        {
            if (rc != SQLITE_OK)
            {
                throw new NativeSqliteException(rc, ReadErrorMessage(_db));
            }
        }

        internal static string ReadErrorMessage(IntPtr db)
        {
            if (db == IntPtr.Zero)
                return "Unknown SQLite error.";
            IntPtr msgPtr = sqlite3_errmsg(db);
            return Marshal.PtrToStringUTF8(msgPtr) ?? "Unknown SQLite error.";
        }

        internal static byte[] ToNullTerminatedUtf8(string value)
        {
            int maxLen = Encoding.UTF8.GetByteCount(value);
            byte[] buf = new byte[maxLen + 1];
            Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
            buf[maxLen] = 0;
            return buf;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_db != IntPtr.Zero)
            {
                sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    internal sealed class NativeSqliteStatement : IDisposable
    {
        private static readonly byte[] EmptyNonNullUtf8 = [0];
        private static readonly IntPtr SqliteTransient = new IntPtr(-1);

        private readonly IntPtr _db;
        private IntPtr _stmt;
        private bool _disposed;

        internal NativeSqliteStatement(IntPtr db, IntPtr stmt)
        {
            _db = db;
            _stmt = stmt;
        }

        public void ResetAndClearBindings()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NativeSqliteConnection.sqlite3_reset(_stmt);
            NativeSqliteConnection.sqlite3_clear_bindings(_stmt);
        }

        public void BindInt(int oneBasedIndex, int value)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int rc = NativeSqliteConnection.sqlite3_bind_int(_stmt, oneBasedIndex, value);
            if (rc != 0) throw new NativeSqliteException(rc, NativeSqliteConnection.ReadErrorMessage(_db));
        }

        public void BindInt64(int oneBasedIndex, long value)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int rc = NativeSqliteConnection.sqlite3_bind_int64(_stmt, oneBasedIndex, value);
            if (rc != 0) throw new NativeSqliteException(rc, NativeSqliteConnection.ReadErrorMessage(_db));
        }

        public void BindUInt64(int oneBasedIndex, ulong value)
        {
            BindInt64(oneBasedIndex, unchecked((long)value));
        }

        public void BindNull(int oneBasedIndex)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int rc = NativeSqliteConnection.sqlite3_bind_null(_stmt, oneBasedIndex);
            if (rc != 0) throw new NativeSqliteException(rc, NativeSqliteConnection.ReadErrorMessage(_db));
        }

        public void BindText(int oneBasedIndex, string? value)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int rc;
            if (value == null)
            {
                rc = NativeSqliteConnection.sqlite3_bind_null(_stmt, oneBasedIndex);
            }
            else if (value.Length == 0)
            {
                // Passing non-null pointer with length 0 binds empty string rather than SQL NULL
                rc = NativeSqliteConnection.sqlite3_bind_text(_stmt, oneBasedIndex, EmptyNonNullUtf8, 0, SqliteTransient);
            }
            else
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(value);
                rc = NativeSqliteConnection.sqlite3_bind_text(_stmt, oneBasedIndex, utf8, utf8.Length, SqliteTransient);
            }

            if (rc != 0) throw new NativeSqliteException(rc, NativeSqliteConnection.ReadErrorMessage(_db));
        }

        public bool StepRow()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int rc = NativeSqliteConnection.sqlite3_step(_stmt);
            if (rc == NativeSqliteConnection.SQLITE_ROW)
                return true;
            if (rc == NativeSqliteConnection.SQLITE_DONE)
                return false;

            throw new NativeSqliteException(rc, NativeSqliteConnection.ReadErrorMessage(_db));
        }

        public void ExecuteStep()
        {
            while (StepRow()) { }
        }

        public bool IsNull(int col)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return NativeSqliteConnection.sqlite3_column_type(_stmt, col) == NativeSqliteConnection.SQLITE_NULL;
        }

        public int GetInt(int col)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return NativeSqliteConnection.sqlite3_column_int(_stmt, col);
        }

        public long GetInt64(int col)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return NativeSqliteConnection.sqlite3_column_int64(_stmt, col);
        }

        public long? GetNullableInt64(int col)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return IsNull(col) ? null : NativeSqliteConnection.sqlite3_column_int64(_stmt, col);
        }

        public ulong GetUInt64(int col) =>
            unchecked((ulong)GetInt64(col));

        public string GetString(int col)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            IntPtr ptr = NativeSqliteConnection.sqlite3_column_text(_stmt, col);
            return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? string.Empty) : string.Empty;
        }

        public string? GetNullableString(int col)
        {
            if (IsNull(col))
                return null;

            IntPtr ptr = NativeSqliteConnection.sqlite3_column_text(_stmt, col);
            return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? string.Empty) : null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_stmt != IntPtr.Zero)
            {
                NativeSqliteConnection.sqlite3_finalize(_stmt);
                _stmt = IntPtr.Zero;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    internal sealed class NativeSqliteTransaction : IDisposable
    {
        private readonly NativeSqliteConnection _conn;
        private bool _completed;

        internal NativeSqliteTransaction(NativeSqliteConnection conn)
        {
            _conn = conn;
        }

        public void Commit()
        {
            if (_completed)
                return;

            _conn.ExecuteNonQuery("COMMIT;");
            _completed = true;
        }

        public void Dispose()
        {
            if (!_completed)
            {
                _completed = true;
                try { _conn.ExecuteNonQuery("ROLLBACK;"); } catch { }
            }
        }
    }
}
