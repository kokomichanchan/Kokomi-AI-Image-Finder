using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TiefseeFilterApp
{
    // === 数据库（SQLite，v2.10 起；以前是文本文件，升级见 DbUpgrade.cs）：两个文件，都和程序放在一起 ===
    // · kokomi_index.db   图片索引：每张图的参数、指纹、动图、相同的图……都能从图片重新算出来，坏了可以重建（同步级别 NORMAL）。
    // · kokomi_archive.db 来源档案和 QQ 对照表：丢了补不回来（同步级别 FULL，每天备份并检查一遍）。
    // · 配置、星标、回收站、名录、QCE 进度这些小文件还是原来的 json：几百 KB，整份原子写入加 .bak 已经够稳，也方便随时换回旧版。
    //
    // 省内存的办法：以前 84 万条缓存整份留在内存里（约 490 MB）。现在扫描时才把定长的几列（时间、大小、来源……）读成一张临时的表，
    // 用完就放掉；提示词原文留在库里，看哪张读哪张（ImageRecord.prompt），内存里只有搜索用的小写文本。
    //
    // 锁：写入都走一个连接（lock _ixDb.Sync / _arDb.Sync），最里面的一层——拿着它的时候不许再去拿别的锁。
    // 读走连接池（WAL 模式：读不等写、写不等读），所以在图库的锁里按键查一条不会被后台写入卡住。
    // 程序放在网络硬盘上时不能用 WAL（它靠几个连接共用一块内存），改用普通日志：慢一些，读写会互相等一下。
    internal static partial class Program
    {
        private static string IndexDbPath { get { return Path.Combine(AppDir, "kokomi_index.db"); } }
        private static string ArchiveDbPath { get { return Path.Combine(AppDir, "kokomi_archive.db"); } }

        private const int IndexSchemaVer = 1, ArchiveSchemaVer = 1;
        // 路径 = dirs 里的文件夹 + 文件名；k = 整条路径（不分大小写）的 64 位指纹，按它查一步就到。n = 第几个收进来的（以前文件里的先后）
        // pk = 正向提示词的指纹（找同一份提示词用）：0 没有提示词，1 有但不像样，其余是指纹。提示词原文单独一张表，扫描时不用碰
        private const string IndexTables =
            "CREATE TABLE meta(k TEXT PRIMARY KEY, v);" +
            "CREATE TABLE dirs(id INTEGER PRIMARY KEY, path TEXT NOT NULL);" +
            "CREATE TABLE strs(id INTEGER PRIMARY KEY, s TEXT NOT NULL);" +
            "CREATE TABLE files(k INTEGER PRIMARY KEY, d INTEGER NOT NULL, f TEXT NOT NULL, t INTEGER NOT NULL, s INTEGER NOT NULL, v INTEGER NOT NULL, mv INTEGER NOT NULL, src INTEGER NOT NULL, mdl INTEGER NOT NULL, qq INTEGER NOT NULL, pk INTEGER NOT NULL, n INTEGER NOT NULL);" +
            "CREATE TABLE prompts(k INTEGER PRIMARY KEY, pr TEXT NOT NULL);" +
            "CREATE TABLE sim(k INTEGER PRIMARY KEY, key TEXT NOT NULL, p INTEGER, d INTEGER);" +     // 相似图指纹；p 为空 = 读不出来的图
            "CREATE TABLE anim(k INTEGER PRIMARY KEY, a INTEGER NOT NULL);" +                          // 动图识别
            "CREATE TABLE prm(k INTEGER PRIMARY KEY, key TEXT NOT NULL, val TEXT NOT NULL);" +         // 尺寸 / 步数 / 种子……
            "CREATE TABLE same(k INTEGER PRIMARY KEY, key TEXT NOT NULL, grp TEXT NOT NULL);" +        // 同一张图的分组
            "CREATE TABLE ph(k INTEGER PRIMARY KEY, len INTEGER NOT NULL, hit TEXT NOT NULL);" +       // 过滤规则的判断结果
            "CREATE TABLE tomato(k INTEGER PRIMARY KEY, key TEXT NOT NULL, val TEXT NOT NULL);" +      // 小番茄混淆图
            "CREATE TABLE tomato_meta(k INTEGER PRIMARY KEY, key TEXT NOT NULL, val TEXT NOT NULL)";
        private const string IndexIndexes = "CREATE INDEX files_d ON files(d)";
        // h = 出现记录的去重键（SightingKey）；id 保持收进来的先后（时间一样时先收的算首发）
        private const string ArchiveTables =
            "CREATE TABLE meta(k TEXT PRIMARY KEY, v);" +
            "CREATE TABLE sources(id INTEGER PRIMARY KEY, h INTEGER NOT NULL, md5 BLOB NOT NULL, qq INTEGER NOT NULL, grp INTEGER NOT NULL, t INTEGER NOT NULL, kind INTEGER NOT NULL, actor INTEGER NOT NULL, msg NOT NULL);" +
            "CREATE TABLE qqmap(k INTEGER PRIMARY KEY, key TEXT NOT NULL, qq NOT NULL)";
        private const string ArchiveIndexes = "CREATE UNIQUE INDEX sources_h ON sources(h)";

        private static bool _noWal;                              // 打开数据库之前定下来（不能写成字段的初始值：那时 AppDir 还没有值）
        private static bool OnNetworkDrive(string dir) { try { return dir.StartsWith("\\\\") || new DriveInfo(Path.GetPathRoot(dir)).DriveType == DriveType.Network; } catch { return false; } }

        private static SqlDb _ixDb, _arDb;                       // 写入用的连接
        private static volatile bool _ixBroken, _arBroken;       // 运行中发现文件坏了：停止写入，下次启动时修
        private static readonly ConcurrentBag<SqlDb>[] _readers = { new ConcurrentBag<SqlDb>(), new ConcurrentBag<SqlDb>() }; // 图片索引 / 来源档案

        // ---------- 指纹 ----------
        private static long MixHash(ulong h)
        {
            h ^= h >> 33; h *= 0xff51afd7ed558ccdUL; h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL; h ^= h >> 33;
            return (long)h;
        }
        /// <summary>s[from, to) 不分大小写的 64 位指纹。几十万条里撞上的概率约亿分之二，撞上了时间和大小也对不上，只会重新读一次。</summary>
        private static long UpperKey(string s, int from, int to)
        {
            ulong h = 14695981039346656037UL;
            for (int i = from; i < to; i++)
            {
                char c = s[i];
                if (c >= 'a' && c <= 'z') c = (char)(c - 32); else if (c >= 128) c = char.ToUpperInvariant(c);
                h ^= c; h *= 1099511628211UL;
            }
            return MixHash(h);
        }
        private static long PathKey(string path) { return UpperKey(path, 0, path.Length); }
        private static long TextKey(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
            return MixHash(h);
        }

        // ---------- 打开 ----------
        private static SqlDb OpenWriter(string path, bool create, bool full)
        {
            var db = new SqlDb(path, false, create);
            try
            {
                using (var s = db.Prepare("PRAGMA journal_mode=" + (_noWal ? "TRUNCATE" : "WAL"))) s.Step();
                db.Exec("PRAGMA synchronous=" + (full ? "FULL" : "NORMAL"));
                db.Exec("PRAGMA cache_size=-8000");
                // 图片索引库：攒到约 64 MB 再整理进库（默认 4 MB），索引很大时新扫能快两三成。断电最多要重读最后几千张；来源档案库不这样做
                if (!full) using (var s = db.Prepare("PRAGMA wal_autocheckpoint=16000")) s.Step();
                using (var s = db.Prepare("PRAGMA journal_size_limit=33554432")) s.Step();
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        private static void CreateSchema(SqlDb db, bool archive, bool withIndexes)
        {
            db.Transaction(delegate
            {
                db.Exec(archive ? ArchiveTables : IndexTables);
                if (withIndexes) db.Exec(archive ? ArchiveIndexes : IndexIndexes);
                SetDbMeta(db, "schema", (archive ? ArchiveSchemaVer : IndexSchemaVer).ToString());
            });
        }

        private static void SetDbMeta(SqlDb db, string k, string v) { var s = db.Cached("INSERT OR REPLACE INTO meta(k,v) VALUES(?,?)"); s.Bind(1, k).Bind(2, v); s.Run(); }
        private static string GetDbMeta(SqlDb db, string k)
        {
            var s = db.Cached("SELECT v FROM meta WHERE k=?"); s.Bind(1, k);
            string r = s.Step() ? s.Text(0) : null; s.Reset(); return r;
        }

        /// <summary>打开已经建好的库；不是我们的库 / 版本更新时抛异常。</summary>
        private static SqlDb OpenExisting(string path, bool archive)
        {
            var db = OpenWriter(path, false, archive);
            try
            {
                int ver; string v = null;
                try { v = GetDbMeta(db, "schema"); } catch (SqlError ex) { if (ex.Code != 1) throw; } // 连 meta 表都没有（空文件、被截到不到一页）：当成坏的来修，不要一直打不开
                if (!int.TryParse(v, out ver)) throw new SqlError(Sqlite3.NOTADB, "数据库里没有版本记录：" + Path.GetFileName(path));
                if (ver > (archive ? ArchiveSchemaVer : IndexSchemaVer)) throw new ImportStopped("这份数据是更新的版本建的，这一版打不开。请更新到最新版再打开。\n（" + Path.GetFileName(path) + "）");
                CheckTables(db, archive);
                return db;
            }
            catch { db.Dispose(); throw; }
        }
        /// <summary>每张表都在、列都对得上。对不上说明文件第一页（目录）坏了：SQLite 只说「没有这张表」，不算损坏，不在这里查的话会一直说「可能被占用」，也不会去修。</summary>
        private static void CheckTables(SqlDb db, bool archive)
        {
            foreach (string t in (archive ? ArchiveTables : IndexTables).Split(';')) // CREATE TABLE 名字(列 类型, 列 类型…)
            {
                int a = t.IndexOf('('); string cols = string.Join(",", t.Substring(a + 1).Split(',').Select(c => c.Trim().Split(' ', ')')[0]).ToArray());
                try { using (db.Prepare("SELECT " + cols + " FROM " + t.Substring(13, a - 13))) { } }
                catch (SqlError ex) { if (ex.Code == 1) throw new SqlError(Sqlite3.NOTADB, ex.Message); throw; }
            }
        }

        private static void UseIndexDb(SqlDb db)
        {
            // 名称表读得出来才算打开了：先当成打开了的话，读不出来时不会去修，来源和模型会一直是空的，新图也存不进去
            try { lock (db.Sync) LoadNameTables(db); }
            catch { db.Dispose(); throw; }
            _ixDb = db; _ixBroken = false;
        }

        // ---------- 读：连接池 ----------
        private static T IxRead<T>(T fallback, string what, Func<SqlDb, T> f) { return DbRead(false, fallback, what, f); }
        private static T ArRead<T>(T fallback, string what, Func<SqlDb, T> f) { return DbRead(true, fallback, what, f); }
        private static T DbRead<T>(bool archive, T fallback, string what, Func<SqlDb, T> f)
        {
            var pool = _readers[archive ? 1 : 0]; SqlDb db = null; bool ok = false;
            try
            {
                if (!pool.TryTake(out db)) { db = new SqlDb(archive ? ArchiveDbPath : IndexDbPath, false, false); db.Exec("PRAGMA query_only=1"); }
                T r = f(db); ok = true;
                return r;
            }
            catch (SqlError ex) { DbFailed(ex, archive, what); return fallback; }
            finally
            {
                if (db != null) { if (ok && _running) { db.ResetAll(); pool.Add(db); } else db.Dispose(); }
            }
        }

        /// <summary>把 64 位的键分成几段，几个连接同时读（整张表顺着读一遍用）。body(连接, 从, 到, 第几段)；有一段出错就返回 false。</summary>
        private static bool IxReadParallel(string what, int parts, Action<SqlDb, long, long, int> body)
        {
            int bad = 0;
            Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) }, i =>
            {
                long lo, hi; KeyRange(i, parts, out lo, out hi);
                if (!IxRead(false, what, db => { body(db, lo, hi, i); return true; })) Interlocked.Exchange(ref bad, 1);
            });
            return bad == 0;
        }
        /// <summary>parts 是 2 的幂：第 i 段键的范围（两头都含）。</summary>
        private static void KeyRange(int i, int parts, out long lo, out long hi)
        {
            ulong step = parts == 1 ? 0 : (ulong.MaxValue / (ulong)parts) + 1;
            lo = (long)(step * (ulong)i ^ 0x8000000000000000UL);
            hi = i == parts - 1 ? long.MaxValue : (long)((step * (ulong)(i + 1) ^ 0x8000000000000000UL) - 1);
        }

        // ---------- 写 ----------
        private static bool IxWrite(string what, Action<SqlDb> body) { return DbWrite(_ixDb, false, what, body); }
        private static bool ArWrite(string what, Action<SqlDb> body) { return DbWrite(_arDb, true, what, body); }

        /// <summary>在一个事务里写一批：要么全写进去，要么一条都没写（返回 false，原因已记日志并在网页顶部提示）。</summary>
        private static bool DbWrite(SqlDb db, bool archive, string what, Action<SqlDb> body)
        {
            if (db == null || (archive ? _arBroken : _ixBroken)) return false;
            try
            {
                lock (db.Sync)
                {
                    db.WaitWhenBusy(unchecked(Environment.TickCount - _busyTick[archive ? 1 : 0]) < 15000 ? 100 : 3000); // 刚才还被别的程序占着：不再每次都等
                    try { db.Transaction(delegate { body(db); }); }
                    catch { if (!archive) { try { LoadNameTables(db); } catch { } } throw; } // 事务撤销了：刚分配的编号也作废
                }
                if (!archive) _ixRetryAt = 0;
                ClearDataWarning(archive ? "ar" : "ix");
                return true;
            }
            catch (SqlError ex) { if (!archive) _ixRetryAt = unchecked(Environment.TickCount + 15000) | 1; DbFailed(ex, archive, what); return false; }
            catch (ObjectDisposedException) { return false; } // 正在退出
        }

        private static readonly int[] _busyTick = { Environment.TickCount - 60000, Environment.TickCount - 60000 }; // 上次写的时候被别的程序占住的时间
        private static volatile int _ixRetryAt; // 图片索引刚写失败过：攒着的小表等到这个时间再试，不要每算好一张图就试一次；0 = 没有失败过
        private static bool IxWaiting { get { int t = _ixRetryAt; return t != 0 && unchecked(t - Environment.TickCount) > 0; } }

        /// <summary>每 4 秒的后台任务里叫一次：图片索引写失败过、又到了时间，就把攒着的补写进去；没有攒着的也写一行试试，写进去了网页顶部的提示才会消失。</summary>
        private static void RetryIxWrites()
        {
            if (_ixRetryAt == 0 || IxWaiting || _ixBroken) return;
            FlushSimIndex(); FlushAnimIndex(); FlushPrmIndex(); FlushSameIndex();
            if (_ixRetryAt != 0 && !IxWaiting) IxWrite("补写", db => SetDbMeta(db, "retry", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
        }

        private static readonly Dictionary<string, int[]> _dbErrSeen = new Dictionary<string, int[]>(); // 哪种错误 → 上次记日志的时间、之后又有几次
        /// <summary>同一种错误一分钟只记一条，下一条带上中间又有几次：写不进去时会一直重试，全记下来会把日志里有用的内容冲掉。</summary>
        private static void LogDbError(string msg, SqlError ex)
        {
            string k = msg + ex.Code; int[] s;
            lock (_dbErrSeen)
            {
                if (_dbErrSeen.TryGetValue(k, out s) && unchecked(Environment.TickCount - s[0]) < 60000) { s[1]++; return; }
                _dbErrSeen[k] = new[] { Environment.TickCount, 0 };
            }
            LogError(msg + (s != null && s[1] > 0 ? "（上次记录以后又有 " + s[1] + " 次）" : ""), ex);
        }

        private static string RepairFlagPath(bool archive) { return (archive ? ArchiveDbPath : IndexDbPath) + ".repair"; }

        private static void DbFailed(SqlError ex, bool archive, string what)
        {
            string name = archive ? "来源档案" : "图片索引";
            if (ex.IsCorrupt)
            {
                bool first = !(archive ? _arBroken : _ixBroken);
                if (archive) _arBroken = true; else _ixBroken = true;
                if (first) LogError(name + "数据库损坏（" + what + "），这次运行不再写入，下次启动时自动修复", ex);
                try { File.WriteAllText(RepairFlagPath(archive), ex.Message); } catch { }
                AddDataWarning(archive ? "ar" : "ix", name + "的数据库文件损坏了，已经停止写入，免得越写越坏。请从托盘退出后重新打开程序，启动时会自动修复（图片文件不受影响）。");
                return;
            }
            int c = ex.Code & 0xFF;
            if (c == Sqlite3.BUSY) _busyTick[archive ? 1 : 0] = Environment.TickCount;
            LogDbError(name + "数据库" + what + "失败", ex);
            AddDataWarning(archive ? "ar" : "ix", name + (c == Sqlite3.FULL ? "写不进去：磁盘满了，请清出一些空间。" : c == Sqlite3.READONLY ? "写不进去：数据库文件是只读的。请在程序文件夹里右键 " + Path.GetFileName(archive ? ArchiveDbPath : IndexDbPath) + " →「属性」，去掉「只读」，再重新打开程序。" : "暂时读写不了（可能被别的程序占用），稍后会自动再试；一直这样请重新打开程序。"));
        }

        /// <summary>退出时：等写入的写完再关，WAL 里的内容会并回主文件。</summary>
        private static void CloseDatabases(int timeoutMs)
        {
            SqlDb r;
            foreach (var pool in _readers) while (pool.TryTake(out r)) r.Dispose();
            foreach (var db in new[] { _ixDb, _arDb })
            {
                if (db == null) continue;
                if (!Monitor.TryEnter(db.Sync, timeoutMs)) { LogWarn("退出时数据库正忙，没有等它（已提交的内容不会丢）：" + Path.GetFileName(db.Path)); continue; }
                try { db.Dispose(); } catch (Exception ex) { LogWarn("关闭数据库失败：" + ex.Message); }
                finally { Monitor.Exit(db.Sync); }
            }
        }

        // ---------- 文件夹 / 来源 / 模型 / QQ 号：用编号存 ----------
        private static ConcurrentDictionary<int, string> _dirById = new ConcurrentDictionary<int, string>(), _strById = new ConcurrentDictionary<int, string>();
        private static Dictionary<string, int> _dirIds = new Dictionary<string, int>(), _strIds = new Dictionary<string, int>(); // 在写连接的 Sync 里用

        private static void LoadNameTables(SqlDb db)
        {
            var d = new ConcurrentDictionary<int, string>(); var di = new Dictionary<string, int>(StringComparer.Ordinal);
            var s = new ConcurrentDictionary<int, string>(); var si = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var q = db.Prepare("SELECT id, path FROM dirs")) while (q.Step()) { string v = q.Text(1); d[q.Int(0)] = v; di[v] = q.Int(0); }
            using (var q = db.Prepare("SELECT id, s FROM strs")) while (q.Step()) { string v = string.Intern(q.Text(1)); s[q.Int(0)] = v; si[v] = q.Int(0); }
            _dirById = d; _dirIds = di; _strById = s; _strIds = si;
        }

        private static int DirId(SqlDb db, string dir)
        {
            int id;
            if (_dirIds.TryGetValue(dir, out id)) return id;
            id = _dirIds.Count == 0 ? 1 : MaxKey(_dirById) + 1;
            var s = db.Cached("INSERT INTO dirs(id, path) VALUES(?,?)"); s.Bind(1, id).Bind(2, dir); s.Run();
            _dirIds[dir] = id; _dirById[id] = dir;
            return id;
        }
        /// <summary>0 = 空字符串。</summary>
        private static int StrId(SqlDb db, string v)
        {
            int id;
            if (string.IsNullOrEmpty(v)) return 0;
            if (_strIds.TryGetValue(v, out id)) return id;
            v = string.Intern(v);
            id = _strIds.Count == 0 ? 1 : MaxKey(_strById) + 1;
            var s = db.Cached("INSERT INTO strs(id, s) VALUES(?,?)"); s.Bind(1, id).Bind(2, v); s.Run();
            _strIds[v] = id; _strById[id] = v;
            return id;
        }
        private static int MaxKey(ConcurrentDictionary<int, string> d) { int m = 0; foreach (var kv in d) if (kv.Key > m) m = kv.Key; return m; }
        private static string DirOf(int id) { string s; return _dirById.TryGetValue(id, out s) ? s : ""; }
        private static string StrOf(int id) { string s; return id != 0 && _strById.TryGetValue(id, out s) ? s : ""; }
        private static string JoinDir(string dir, string f) { return dir.Length == 0 ? f : dir + "\\" + f; }
    }
}
