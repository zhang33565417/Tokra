#nullable enable

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Tokra.Data;

/// <summary>
/// Zero-dependency read-only SQLite reader backed by Windows built-in winsqlite3.dll.
/// Opens databases strictly read-only without mutex contention or write locks.
/// </summary>
public sealed class WinSqliteReader : IDisposable
{
    private const string SqliteDll = "winsqlite3.dll";

    public const int SQLITE_OK = 0;
    public const int SQLITE_ROW = 100;
    public const int SQLITE_DONE = 101;
    public const int SQLITE_NULL = 5;

    private const int SQLITE_OPEN_READONLY = 0x00000001;
    private const int SQLITE_OPEN_NOMUTEX = 0x00008000;

    private IntPtr _db;
    private bool _disposed;

    private WinSqliteReader(IntPtr db)
    {
        _db = db;
    }

    public static bool IsAvailable()
    {
        if (NativeLibrary.TryLoad(SqliteDll, out var handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    public static bool TryOpenReadOnly(string filePath, out WinSqliteReader? reader, out string? error)
    {
        reader = null;
        error = null;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "Empty SQLite path.";
            return false;
        }

        IntPtr db = IntPtr.Zero;
        try
        {
            var utf8Path = EncodeUtf8NullTerminated(filePath);
            int rc = sqlite3_open_v2(utf8Path, out db, SQLITE_OPEN_READONLY | SQLITE_OPEN_NOMUTEX, IntPtr.Zero);
            if (rc != SQLITE_OK || db == IntPtr.Zero)
            {
                error = db != IntPtr.Zero ? GetErrorMessage(db) : $"sqlite3_open_v2 failed with rc={rc}";
                if (db != IntPtr.Zero)
                {
                    sqlite3_close_v2(db);
                }

                return false;
            }

            var instance = new WinSqliteReader(db);
            db = IntPtr.Zero;

            // Ensure strictly read-only behavior, tiny page cache (<=256KB), no mmap, and bounded wait on live DBs.
            if (!instance.TryExec(
                    "PRAGMA query_only=ON; PRAGMA busy_timeout=500; PRAGMA cache_size=-256; PRAGMA mmap_size=0;",
                    out var pragmaError))
            {
                error = pragmaError ?? "Failed to apply read-only PRAGMAs.";
                instance.Dispose();
                return false;
            }

            reader = instance;
            return true;
        }
        catch (DllNotFoundException ex)
        {
            error = $"winsqlite3.dll not found: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (db != IntPtr.Zero)
            {
                sqlite3_close_v2(db);
            }

            return false;
        }
    }

    public bool TryExec(string sql, out string? error)
    {
        error = null;
        if (_disposed || _db == IntPtr.Zero)
        {
            error = "Database connection is closed.";
            return false;
        }

        var utf8Sql = EncodeUtf8NullTerminated(sql);
        int rc = sqlite3_exec(_db, utf8Sql, IntPtr.Zero, IntPtr.Zero, out IntPtr errMsgPtr);
        if (errMsgPtr != IntPtr.Zero)
        {
            error = Marshal.PtrToStringUTF8(errMsgPtr);
            sqlite3_free(errMsgPtr);
        }

        if (rc != SQLITE_OK)
        {
            error ??= GetErrorMessage(_db);
            return false;
        }

        return true;
    }

    public bool TableExists(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        // Table names are internal constants, still escape single quotes defensively.
        var safeName = tableName.Replace("'", "''", StringComparison.Ordinal);
        if (!TryPrepare($"SELECT 1 FROM sqlite_master WHERE type='table' AND name='{safeName}' LIMIT 1;", out var stmt, out _))
        {
            return false;
        }

        using (stmt)
        {
            return stmt!.Step() == SQLITE_ROW;
        }
    }

    public bool TryPrepare(string sql, out WinSqliteStatement? statement, out string? error)
    {
        statement = null;
        error = null;

        if (_disposed || _db == IntPtr.Zero)
        {
            error = "Database connection is closed.";
            return false;
        }

        var utf8Sql = EncodeUtf8NullTerminated(sql);
        int rc = sqlite3_prepare_v2(_db, utf8Sql, -1, out IntPtr stmtHandle, IntPtr.Zero);
        if (rc != SQLITE_OK || stmtHandle == IntPtr.Zero)
        {
            error = GetErrorMessage(_db);
            if (stmtHandle != IntPtr.Zero)
            {
                sqlite3_finalize(stmtHandle);
            }

            return false;
        }

        statement = new WinSqliteStatement(stmtHandle, _db);
        return true;
    }

    internal static string GetErrorMessage(IntPtr db)
    {
        if (db == IntPtr.Zero)
        {
            return "Unknown SQLite error.";
        }

        IntPtr ptr = sqlite3_errmsg(db);
        return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? "Unknown SQLite error.") : "Unknown SQLite error.";
    }

    private static byte[] EncodeUtf8NullTerminated(string text)
    {
        int byteCount = Encoding.UTF8.GetByteCount(text);
        var buffer = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(text, 0, text.Length, buffer, 0);
        buffer[byteCount] = 0;
        return buffer;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_db != IntPtr.Zero)
        {
            sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
        }
    }

    public static int ReleaseNativeMemory()
    {
        try
        {
            return sqlite3_release_memory(int.MaxValue);
        }
        catch
        {
            return 0;
        }
    }

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_release_memory(int n);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr db);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void sqlite3_free(IntPtr ptr);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sqlite3_step(IntPtr stmt);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sqlite3_column_type(IntPtr stmt, int iCol);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr sqlite3_column_blob(IntPtr stmt, int iCol);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sqlite3_column_bytes(IntPtr stmt, int iCol);

    [DllImport(SqliteDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);
}

public sealed class WinSqliteStatement : IDisposable
{
    private IntPtr _stmt;
    private readonly IntPtr _db;
    private bool _disposed;

    internal WinSqliteStatement(IntPtr stmt, IntPtr db)
    {
        _stmt = stmt;
        _db = db;
    }

    public int Step()
    {
        if (_disposed || _stmt == IntPtr.Zero)
        {
            return WinSqliteReader.SQLITE_DONE;
        }

        return WinSqliteReader.sqlite3_step(_stmt);
    }

    public bool IsNull(int columnIndex)
    {
        if (_disposed || _stmt == IntPtr.Zero)
        {
            return true;
        }

        return WinSqliteReader.sqlite3_column_type(_stmt, columnIndex) == WinSqliteReader.SQLITE_NULL;
    }

    public long GetInt64(int columnIndex)
    {
        if (_disposed || _stmt == IntPtr.Zero)
        {
            return 0;
        }

        return WinSqliteReader.sqlite3_column_int64(_stmt, columnIndex);
    }

    public string? GetString(int columnIndex)
    {
        if (IsNull(columnIndex))
        {
            return null;
        }

        IntPtr ptr = WinSqliteReader.sqlite3_column_text(_stmt, columnIndex);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        int len = WinSqliteReader.sqlite3_column_bytes(_stmt, columnIndex);
        if (len <= 0)
        {
            return string.Empty;
        }

        return Marshal.PtrToStringUTF8(ptr, len);
    }

    public int ReadBlobInto(int columnIndex, ref byte[]? buffer)
    {
        if (IsNull(columnIndex))
        {
            return 0;
        }

        // SQLite C API 规范要求先调用 sqlite3_column_blob 再调用 sqlite3_column_bytes
        IntPtr ptr = WinSqliteReader.sqlite3_column_blob(_stmt, columnIndex);
        if (ptr == IntPtr.Zero)
        {
            return 0;
        }

        int len = WinSqliteReader.sqlite3_column_bytes(_stmt, columnIndex);
        if (len <= 0)
        {
            return 0;
        }

        if (buffer is null || buffer.Length < len)
        {
            int newSize = Math.Max(4096, len);
            int doubled = buffer is null ? newSize : buffer.Length * 2;
            buffer = new byte[Math.Max(newSize, doubled)];
        }

        Marshal.Copy(ptr, buffer, 0, len);
        return len;
    }

    public byte[]? GetBlob(int columnIndex)
    {
        if (IsNull(columnIndex))
        {
            return null;
        }

        IntPtr ptr = WinSqliteReader.sqlite3_column_blob(_stmt, columnIndex);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        int len = WinSqliteReader.sqlite3_column_bytes(_stmt, columnIndex);
        if (len <= 0)
        {
            return null;
        }

        var buffer = new byte[len];
        Marshal.Copy(ptr, buffer, 0, len);
        return buffer;
    }

    public string LastError => WinSqliteReader.GetErrorMessage(_db);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_stmt != IntPtr.Zero)
        {
            WinSqliteReader.sqlite3_finalize(_stmt);
            _stmt = IntPtr.Zero;
        }
    }
}
