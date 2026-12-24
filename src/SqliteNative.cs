using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace TiefseeFilterApp
{
    // === 调用系统自带的 SQLite（C:\Windows\System32\winsqlite3.dll，Windows 10 / 11 才有）===
    // 整个程序只有这个文件直接碰 SQLite 的接口；以后要换成别的 SQLite（例如 Mac 上的 libsqlite3）只改这里。
    // · winsqlite3.dll 用 stdcall（DllImport 默认的 Winapi 就对）；变参的几个函数（sqlite3_config 等）是 cdecl，不用它们。
    // · 只用老版本 Windows 10 里也有的功能：不用 UPSERT、VACUUM INTO，写入用 INSERT OR REPLACE，备份用 backup 接口。
    // · 一个 SqlDb = 一个连接。同一个连接可以被几个线程用，但「绑定参数 → 取数据」这一串必须在 lock (db.Sync) 里做完。
    [SuppressUnmanagedCodeSecurity]
    internal static class Sqlite3
    {
        internal const string Dll = "winsqlite3.dll";
        internal const int OK = 0, BUSY = 5, READONLY = 8, IOERR = 10, CORRUPT = 11, FULL = 13, CANTOPEN = 14, NOTADB = 26, ROW = 100, DONE = 101;
        internal const int OPEN_READONLY = 1, OPEN_READWRITE = 2, OPEN_CREATE = 4;
        internal static readonly IntPtr TRANSIENT = new IntPtr(-1);

        [DllImport(Dll)] internal static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll)] internal static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Dll)] internal static extern int sqlite3_extended_errcode(IntPtr db);
        [DllImport(Dll)] internal static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Dll)] internal static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport(Dll)] internal static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll)] internal static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll)] internal static extern int sqlite3_reset(IntPtr stmt);
        [DllImport(Dll)] internal static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll)] internal static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
        [DllImport(Dll)] internal static extern int sqlite3_bind_null(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] v, int n, IntPtr free);
        [DllImport(Dll)] internal static extern int sqlite3_bind_blob(IntPtr stmt, int i, byte[] v, int n, IntPtr free);
        [DllImport(Dll)] internal static extern int sqlite3_column_type(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern long sqlite3_column_int64(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern IntPtr sqlite3_column_blob(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern int sqlite3_column_bytes(IntPtr stmt, int i);
        [DllImport(Dll)] internal static extern int sqlite3_changes(IntPtr db);
        [DllImport(Dll)] internal static extern IntPtr sqlite3_libversion();
        [DllImport(Dll)] internal static extern IntPtr sqlite3_backup_init(IntPtr dst, byte[] dstName, IntPtr src, byte[] srcName);
        [DllImport(Dll)] internal static extern int sqlite3_backup_step(IntPtr b, int pages);
        [DllImport(Dll)] internal static extern int sqlite3_backup_finish(IntPtr b);
    }

    internal sealed class SqlError : Exception
    {
        internal readonly int Code;   // SQLite 的错误号（低 8 位是大类）
        internal SqlError(int code, string msg) : base(msg) { Code = code; }
        /// <summary>数据库文件坏了（内容损坏 / 不是数据库文件）。被占用、磁盘满、没权限不算。</summary>
        internal bool IsCorrupt { get { int c = Code & 0xFF; return c == Sqlite3.CORRUPT || c == Sqlite3.NOTADB; } }
    }

    internal sealed class SqlDb : IDisposable
    {
        private IntPtr _h;
        internal readonly object Sync = new object();
        internal readonly string Path;
        private readonly Dictionary<string, SqlStmt> _cache = new Dictionary<string, SqlStmt>(StringComparer.Ordinal);

        internal SqlDb(string path, bool readOnly, bool create)
        {
            Path = path;
            int flags = readOnly ? Sqlite3.OPEN_READONLY : Sqlite3.OPEN_READWRITE | (create ? Sqlite3.OPEN_CREATE : 0);
            int rc = Sqlite3.sqlite3_open_v2(Utf8Z(path), out _h, flags, IntPtr.Zero);
            if (rc != Sqlite3.OK) { var ex = Error(rc, "打开数据库"); Sqlite3.sqlite3_close_v2(_h); _h = IntPtr.Zero; throw ex; }
            WaitWhenBusy(8000);
        }

        /// <summary>系统里有没有能用的 SQLite；没有时返回原因。</summary>
        internal static string Unavailable()
        {
            try { Sqlite3.sqlite3_libversion(); return null; }
            catch (DllNotFoundException) { return "找不到系统文件 " + Sqlite3.Dll; }
            catch (Exception ex) { return ex.Message; }
        }
        internal static string LibVersion() { return Marshal.PtrToStringAnsi(Sqlite3.sqlite3_libversion()); }

        internal static byte[] Utf8Z(string s) { var b = new byte[Encoding.UTF8.GetByteCount(s) + 1]; Encoding.UTF8.GetBytes(s, 0, s.Length, b, 0); return b; }

        internal SqlError Error(int rc, string what)
        {
            string msg = ""; int code = rc;
            try
            {
                if (_h != IntPtr.Zero)
                {
                    int ext = Sqlite3.sqlite3_extended_errcode(_h);
                    if ((ext & 0xFF) == (rc & 0xFF)) code = ext;
                    IntPtr p = Sqlite3.sqlite3_errmsg(_h);
                    int n = 0; while (p != IntPtr.Zero && Marshal.ReadByte(p, n) != 0) n++;
                    var b = new byte[n]; if (n > 0) Marshal.Copy(p, b, 0, n);
                    msg = Encoding.UTF8.GetString(b);
                }
            }
            catch { }
            return new SqlError(code, what + "失败（SQLite " + code + "：" + msg + "）" + System.IO.Path.GetFileName(Path));
        }

        internal void Check(int rc, string what) { if (rc != Sqlite3.OK) throw Error(rc, what); }

        /// <summary>编译一条语句，用完要 Dispose。</summary>
        internal SqlStmt Prepare(string sql)
        {
            if (_h == IntPtr.Zero) throw new ObjectDisposedException("SqlDb");
            var b = Utf8Z(sql); IntPtr st;
            Check(Sqlite3.sqlite3_prepare_v2(_h, b, b.Length, out st, IntPtr.Zero), "执行语句");
            return new SqlStmt(this, st);
        }

        /// <summary>常用语句：编译一次一直留着。要在 lock (Sync) 里用，取出来时已经重置。</summary>
        internal SqlStmt Cached(string sql)
        {
            SqlStmt s;
            if (!_cache.TryGetValue(sql, out s)) _cache[sql] = s = Prepare(sql);
            s.Reset();
            return s;
        }

        internal void Exec(string sql)
        {
            foreach (string one in sql.Split(';'))
                if (one.Trim().Length > 0) using (var s = Prepare(one)) while (s.Step()) { }
        }

        internal long ScalarLong(string sql) { using (var s = Prepare(sql)) return s.Step() ? s.Long(0) : 0; }
        internal string ScalarText(string sql) { using (var s = Prepare(sql)) return s.Step() ? s.Text(0) : null; }
        internal int Changes { get { return Sqlite3.sqlite3_changes(_h); } }

        /// <summary>在一个事务里做完一批写入：中途出错全部撤销，被强制结束也不会写进去一半。调用时要拿着 Sync。</summary>
        /// <summary>库被别的程序占住时最多等多久（毫秒）。</summary>
        internal void WaitWhenBusy(int ms) { Sqlite3.sqlite3_busy_timeout(_h, ms); }

        internal void Transaction(Action body)
        {
            Exec("BEGIN IMMEDIATE");
            try { body(); Exec("COMMIT"); }
            catch { ResetAll(); try { Exec("ROLLBACK"); } catch { } throw; }
        }
        /// <summary>所有留着的语句都停下（没停的查询会一直占着读快照，WAL 文件就缩不回去）。</summary>
        internal void ResetAll() { foreach (var s in _cache.Values) s.Reset(); }

        /// <summary>整个数据库检查一遍；没问题返回 null。full = 连目录（索引）和表对不对得上也查：要来回跳着读，先把缓存开大，不然 50 万条要十来秒（开大以后一秒左右）。</summary>
        internal string QuickCheck(bool full = false)
        {
            if (full) Exec("PRAGMA cache_size=-65536");
            try { string r = ScalarText(full ? "PRAGMA integrity_check(1)" : "PRAGMA quick_check(1)"); return r == "ok" ? null : (r ?? "没有结果"); }
            catch (SqlError ex) { if (ex.IsCorrupt) return ex.Message; throw; }
        }

        /// <summary>把整个数据库复制到 dstPath（运行中也能做，得到的是某一刻完整的一份）。</summary>
        internal void BackupTo(string dstPath)
        {
            using (var dst = new SqlDb(dstPath, false, true))
            {
                IntPtr b = Sqlite3.sqlite3_backup_init(dst._h, Utf8Z("main"), _h, Utf8Z("main"));
                if (b == IntPtr.Zero) throw dst.Error(Sqlite3.sqlite3_extended_errcode(dst._h), "备份数据库");
                int rc = Sqlite3.sqlite3_backup_step(b, -1), rc2 = Sqlite3.sqlite3_backup_finish(b);
                if (rc != Sqlite3.DONE) throw dst.Error(rc, "备份数据库");
                dst.Check(rc2, "备份数据库");
                dst.Exec("PRAGMA journal_mode=DELETE"); // 备份就是单独一个文件，不带 -wal
            }
        }

        public void Dispose()
        {
            lock (Sync)
            {
                foreach (var s in _cache.Values) s.Dispose();
                _cache.Clear();
                if (_h != IntPtr.Zero) { Sqlite3.sqlite3_close_v2(_h); _h = IntPtr.Zero; }
            }
        }
    }

    internal sealed class SqlStmt : IDisposable
    {
        private readonly SqlDb _db; private IntPtr _s;
        private static readonly byte[] Empty = new byte[1];
        private static readonly Encoding Strict = new UTF8Encoding(false, true); // 不成对的代理项会报错：那种字符串按 UTF-16 原样存成 BLOB，不丢字
        [ThreadStatic] private static byte[] _buf;

        internal SqlStmt(SqlDb db, IntPtr s) { _db = db; _s = s; }

        internal void Reset() { if (_s != IntPtr.Zero) Sqlite3.sqlite3_reset(_s); }
        /// <summary>true = 有一行；false = 完了。</summary>
        internal bool Step()
        {
            int rc = Sqlite3.sqlite3_step(_s);
            if (rc == Sqlite3.ROW) return true;
            if (rc == Sqlite3.DONE) return false;
            throw _db.Error(rc, "读写数据库");
        }
        /// <summary>执行一条写入语句并重置，留着下次用。</summary>
        internal void Run() { try { while (Step()) { } } finally { Reset(); } }

        private void Chk(int rc) { if (rc != Sqlite3.OK) throw _db.Error(rc, "绑定参数"); }
        internal SqlStmt Bind(int i, long v) { Chk(Sqlite3.sqlite3_bind_int64(_s, i, v)); return this; }
        internal SqlStmt Bind(int i, string v)
        {
            if (v == null) { Chk(Sqlite3.sqlite3_bind_null(_s, i)); return this; }
            var b = Buffer(Strict.GetMaxByteCount(v.Length)); int n;
            try { n = Strict.GetBytes(v, 0, v.Length, b, 0); }
            catch (EncoderFallbackException) { return Bind(i, Utf16(v)); }
            Chk(Sqlite3.sqlite3_bind_text(_s, i, b, n, Sqlite3.TRANSIENT));
            return this;
        }
        internal SqlStmt Bind(int i, byte[] v)
        {
            if (v == null) { Chk(Sqlite3.sqlite3_bind_null(_s, i)); return this; }
            Chk(Sqlite3.sqlite3_bind_blob(_s, i, v.Length == 0 ? Empty : v, v.Length, Sqlite3.TRANSIENT));
            return this;
        }

        /// <summary>QQ 号、消息编号这类纯数字按整数存（省一半地方），读的时候用 TextOrInt 变回来；前面带 0 之类变不回原样的照存文字。</summary>
        internal SqlStmt BindTextOrInt(int i, string v)
        {
            long n;
            if (v != null && v.Length > 0 && v.Length < 19 && v[0] >= '1' && v[0] <= '9' && long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n)) return Bind(i, n);
            return Bind(i, v);
        }
        internal string TextOrInt(int i) { return IsInt(i) ? Long(i).ToString(System.Globalization.CultureInfo.InvariantCulture) : Text(i); }

        private static byte[] Utf16(string v) { var b = new byte[v.Length * 2]; System.Buffer.BlockCopy(v.ToCharArray(), 0, b, 0, b.Length); return b; }
        private static string FromUtf16(byte[] b) { var c = new char[b.Length / 2]; System.Buffer.BlockCopy(b, 0, c, 0, c.Length * 2); return new string(c); }

        private static byte[] Buffer(int n)
        {
            var b = _buf;
            if (b != null && b.Length >= n) return b;
            b = new byte[Math.Max(n, 4096)];
            if (b.Length <= 1 << 20) _buf = b; // 特别长的不留着
            return b;
        }

        internal bool IsInt(int i) { return Sqlite3.sqlite3_column_type(_s, i) == 1; }
        internal bool IsNull(int i) { return Sqlite3.sqlite3_column_type(_s, i) == 5; }
        internal long Long(int i) { return Sqlite3.sqlite3_column_int64(_s, i); }
        internal int Int(int i) { return (int)Sqlite3.sqlite3_column_int64(_s, i); }
        internal string Text(int i)
        {
            if (Sqlite3.sqlite3_column_type(_s, i) == 4) return FromUtf16(Blob(i));
            IntPtr p = Sqlite3.sqlite3_column_text(_s, i);
            if (p == IntPtr.Zero) return "";
            int n = Sqlite3.sqlite3_column_bytes(_s, i);
            if (n == 0) return "";
            var b = Buffer(n);
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b, 0, n);
        }
        internal byte[] Blob(int i)
        {
            IntPtr p = Sqlite3.sqlite3_column_blob(_s, i);
            int n = Sqlite3.sqlite3_column_bytes(_s, i);
            var b = new byte[p == IntPtr.Zero ? 0 : n];
            if (b.Length > 0) Marshal.Copy(p, b, 0, n);
            return b;
        }

        public void Dispose() { if (_s != IntPtr.Zero) { Sqlite3.sqlite3_finalize(_s); _s = IntPtr.Zero; } }
    }
}
