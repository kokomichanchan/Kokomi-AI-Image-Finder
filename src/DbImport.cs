using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 打开数据库；第一次打开时从原来的文本文件导入；坏了在启动时修 ===
    // · 导入：旧文件只读不改，随时能换回旧版（DbUpgrade.cs）。先写进 xxx.db.importing，条数核对过才改成正式的名字；中途被关掉，下次从头再来。
    // · 修复：坏的文件改名留着（.corrupt-时间），能读出来的行都救回来——每行都带着自己的指纹，对不上的（读出来是乱的）不要；
    //   来源档案再从最近的备份、旧文件里把缺的补上；图片索引缺的从旧文件补，再缺的扫描时重新读图。
    internal static partial class Program
    {
        private static string _importFrom, _exportTo;             // 命令行指定的；_importFrom = "" 是从空白开始
        private static bool _quietForTest, _noSqliteForTest;
        private static FileStream _instanceLock;                  // 一个文件夹同时只能开一个：两个程序各记各的编号会乱
        private const string OldCacheName = "tiefsee_filter_cache.jsonl", OldSourcesName = "image_sources.tsv";

        private sealed class ImportStopped : Exception { internal ImportStopped(string msg) : base(msg) { } }

        /// <summary>返回 false = 打不开 / 用户不继续，程序退出。</summary>
        private static bool OpenDatabasesCore()
        {
            _noWal = OnNetworkDrive(AppDir);
            string why = _noSqliteForTest ? "测试" : SqlDb.Unavailable();
            if (why != null) return AskAfterFailure("这个版本要用 Windows 10 / 11 自带的 SQLite 组件，这台电脑上没有（" + why + "），所以打不开。", true, false);
            for (int i = 0; _instanceLock == null; i++)
            {
                try { _instanceLock = new FileStream(IndexDbPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
                catch (UnauthorizedAccessException) { return AskAfterFailure("程序所在的文件夹不能写入，没法保存数据：\n" + AppDir + "\n\n请把程序放到别的文件夹再打开。", false, false); }
                catch (IOException) // 上一个可能正在退出：先等一秒，还占着就看是不是在别的端口上开着，是就打开它的网页
                {
                    int other = i == 5 || i == 20 ? FindSameFolderInstance() : 0;
                    if (other != 0) { LogInfo("这个文件夹里的检索器已经在端口 " + other + " 上开着了，没有再开一个"); if (_openBrowserOnStart) OpenBrowser("http://127.0.0.1:" + other); return false; }
                    if (i >= 40) return AskAfterFailure("这个文件夹里的检索器已经开着了（看看右下角托盘）。", false, false);
                    Thread.Sleep(200);
                }
            }
            while (true)
            {
                bool upgrade = false; Exception err;
                try { err = TryOpenDatabases(out upgrade); }
                catch (ImportStopped ex) { err = ex; } // 已经写清楚原因的（例如数据是更新的版本建的）：照原样说，不要说成「被占用」
                catch (Exception ex) { err = new ImportStopped("数据库打不开，可能正被别的程序占用（杀毒软件、同步盘等）。\n\n原因：" + ex.Message); LogError("打开数据库", ex); }
                if (err == null) break;
                if (!(err is ImportStopped)) LogError("准备数据库", err);
                foreach (var db in new[] { _ixDb, _arDb }) if (db != null) db.Dispose();
                _ixDb = _arDb = null;
                foreach (string t in new[] { IndexDbPath, ArchiveDbPath }) try { DeleteDbFiles(t + ".importing"); DeleteDbFiles(t + ".salvage"); } catch { }
                var sq = err as SqlError;
                if (!AskAfterFailure(err is ImportStopped ? err.Message : sq != null && (sq.Code & 0xFF) == Sqlite3.FULL ? "硬盘写满了，请清出一些空间，再点「再试一次」。" : "准备数据时出错：" + err.Message, upgrade, true)) return false;
            }
            if (_exportTo == null) return true;
            try { LogInfo(ExportLegacy(_exportTo)); } catch (Exception ex) { AskAfterFailure("导出失败：" + ex.Message, false, false); }
            CloseDatabases(5000);
            return false;
        }

        /// <summary>打开两个库；没有就从旧文件转换（upgrade = true），坏了就修。返回没做成的原因。</summary>
        private static Exception TryOpenDatabases(out bool upgrade)
        {
            bool haveIx = File.Exists(IndexDbPath), haveAr = File.Exists(ArchiveDbPath);
            bool fixIx = File.Exists(RepairFlagPath(false)), fixAr = File.Exists(RepairFlagPath(true)), first = !haveIx && !haveAr;
            string src = null, sig = ""; upgrade = false;
            // 图片索引换上了、来源档案做好了却还没换上：上次升级正好在最后一步断电或被结束。照样重新做一份，只是按「升级好了」告诉用户，不说「文件不见了」
            bool lastStep = haveIx && !haveAr && File.Exists(ArchiveDbPath + ".importing") && ArchiveBackups().Count == 0 && Directory.GetFiles(AppDir, Path.GetFileName(ArchiveDbPath) + ".corrupt-*").Length == 0;
            if (first)
            {
                src = _importFrom ?? (OldFiles(AppDir).Count > 0 ? AppDir : "");
                if (src.Length > 0 && OldFiles(src).Count == 0) return new ImportStopped("这个文件夹里没有检索器的数据：\n" + src);
                upgrade = src.Length > 0; first = _importFrom != null || ArchiveBackups().Count == 0; // 两个库都不见了，备份还在：从备份补
            }
            else
            {
                if (haveAr && !fixAr) try { _arDb = OpenExisting(ArchiveDbPath, true); } catch (SqlError ex) { if (!ex.IsCorrupt) throw; LogError("来源档案数据库打不开", ex); fixAr = true; }
                if (haveIx && !fixIx) try { UseIndexDb(OpenExisting(IndexDbPath, false)); } catch (SqlError ex) { if (!ex.IsCorrupt) throw; LogError("图片索引数据库打不开", ex); fixIx = true; }
                if (_arDb != null) src = GetDbMeta(_arDb, "import_from");
                if (src == null && _ixDb != null) src = GetDbMeta(_ixDb, "import_from");
            }
            if (_ixDb == null || _arDb == null)
            {
                bool own = string.Equals(NormDir(src), NormDir(AppDir), StringComparison.OrdinalIgnoreCase), fromOld = first && upgrade, newAr = _arDb == null; if (own) sig = OldFilesSig();
                var err = RunWithProgress(fromOld ? "正在升级数据，只需要做这一次" : "正在整理数据", fromOld ? "原来的文件会留着。请先不要关机。" : "请先不要关机。",
                    p => PrepareDatabases(p, src, haveIx, haveAr, first), "还没做完。现在停下的话，下次打开会从头再来，数据不会丢。", 1200);
                if (err != null) return err;
                lock (_arDb.Sync)
                {
                    // 只修了图片索引时没有重新读旧文件，不能记成读过了。对照表正被占用、没读到时记成空的：打开以后后台会当成旧文件变过，自动补进来（RefillFromOldFiles；那时还占着就下次打开再补），没补上之前也不会清理旧文件
                    if (own && newAr) SetDbMeta(_arDb, "old_sig", _oldQqMapBusy ? "" : sig);
                    MarkOldSince(_arDb); // 修过数据库也重新算两天
                }
                lastStep &= own && !fixIx && OldFiles(AppDir).Count > 0; if (lastStep) ClearDataWarning("repaired");
                if (fromOld && own || lastStep) _upgradeNote = "数据已经升级好了，星标、图库和设置都在。原来的文件（" + MbText(OldFiles(AppDir).Sum(f => f.Length)) + "）先留着，" + (CanAutoClean() ? "用两天没有问题，就自动放进系统回收站。" : "用一阵没问题以后，可以在「选项」里清理。");
            }
            _qqMapNeedsRebuild = GetDbMeta(_arDb, "rebuild") == "1";
            LogInfo("数据库已打开（SQLite " + SqlDb.LibVersion() + (_noWal ? "，网络硬盘" : "") + "）：图片索引 " + (new FileInfo(IndexDbPath).Length >> 20) + " MB，来源档案 " + (new FileInfo(ArchiveDbPath).Length >> 20) + " MB");
            return null;
        }

        private static void PrepareDatabases(ImportProgress p, string src, bool haveIx, bool haveAr, bool first)
        {
            if (!string.IsNullOrEmpty(src) && !Directory.Exists(src)) { LogWarn("原来导入数据的文件夹不在了：" + src); src = ""; }
            string ixTmp = IndexDbPath + ".importing", arTmp = ArchiveDbPath + ".importing";
            DeleteDbFiles(ixTmp); DeleteDbFiles(arTmp); // 上次没做完的：从头再来
            bool doIx = _ixDb == null, doAr = _arDb == null; CheckFreeSpace(src, doIx && haveIx, doAr && haveAr);
            string ixMsg = "", arMsg = "";
            var sw = Stopwatch.StartNew();
            if (doAr) arMsg = BuildArchive(p, arTmp, haveAr ? ArchiveDbPath : null, src, first);
            if (doIx) ixMsg = BuildIndex(p, ixTmp, haveIx ? IndexDbPath : null, src, first);
            p.Set("正在收尾…", 98);
            if (first && !string.IsNullOrEmpty(src)) ImportSmallFiles(src);
            foreach (string t in new[] { doIx ? ixTmp : null, doAr ? arTmp : null }) // 两个都先真正写到磁盘上，再紧挨着换：中间断电的机会最小
                if (t != null) RetryIo(delegate { using (var fs = new FileStream(t, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) fs.Flush(true); });
            if (doIx) PutInPlace(ixTmp, IndexDbPath, haveIx);
            if (doAr) try { PutInPlace(arTmp, ArchiveDbPath, haveAr); } catch { if (first) DeleteDbFiles(IndexDbPath); throw; } // 来源档案最后换上：两个都在才算完成。换不上就把刚换上的图片索引也撤掉，下次整个重来
            if (doAr) _arDb = OpenExisting(ArchiveDbPath, true);
            if (doIx) UseIndexDb(OpenExisting(IndexDbPath, false));
            foreach (string f in new[] { IndexDbPath, ArchiveDbPath }) DeleteDbFiles(f + ".salvage");
            LogInfo((first ? "第一次打开，数据已准备好" : "数据库已修好") + "，用时 " + (sw.ElapsedMilliseconds / 1000.0).ToString("F1") + " 秒。" + arMsg + ixMsg);
            if (!first) AddDataWarning("repaired", (doAr && haveAr || doIx && haveIx ? "数据库文件损坏了，已经自动修好。" + arMsg + ixMsg + "坏的文件改名留在程序文件夹里（带 .corrupt 字样）。" : "数据库文件不见了，已经重新建好。" + arMsg + ixMsg));
        }

        /// <summary>新做好的数据库（已经写到磁盘上了）换到正式的位置；坏的那个连同没合并的日志一起改名留着。</summary>
        private static void PutInPlace(string tmp, string path, bool keepOld)
        {
            string kept = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            try
            {
                foreach (string ext in new[] { "-wal", "-shm", "" })
                    if (keepOld) { if (File.Exists(path + ext)) RetryIo(delegate { File.Move(path + ext, kept + ext); }); }
                    else if (ext.Length > 0) File.Delete(path + ext);
                RetryIo(delegate { File.Move(tmp, path); });
            }
            catch // 换不上去：把坏的改回原来的名字，下次打开接着修。不改回来的话，下次会当成「文件不见了」，能救回来的就丢了
            {
                try { if (keepOld) foreach (string ext in new[] { "", "-wal", "-shm" }) if (File.Exists(kept + ext) && !File.Exists(path + ext)) File.Move(kept + ext, path + ext); }
                catch (Exception ex) { LogError("把坏的数据库改回原名失败：" + kept, ex); }
                throw;
            }
            File.Delete(path + ".repair");
        }
        /// <summary>杀毒、同步软件可能正在看刚写好的文件：每 0.2 秒试一次，最多等 3 秒。</summary>
        private static void RetryIo(Action act) { for (int i = 0; ; i++) try { act(); return; } catch (Exception) { if (i >= 15) throw; Thread.Sleep(200); } }

        /// <summary>要新建的库：不写日志、不等磁盘（做坏了整个扔掉重来），做完再一次性落盘。</summary>
        private static SqlDb NewBuildDb(string tmp, bool archive)
        {
            var db = new SqlDb(tmp, false, true);
            try
            {
                db.Exec("PRAGMA journal_mode=OFF"); db.Exec("PRAGMA synchronous=OFF"); db.Exec("PRAGMA cache_size=-65536");
                CreateSchema(db, archive, archive); // 来源档案靠唯一索引去重，先建好；图片索引的最后再建，快一些
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        // ---------- 来源档案 ----------
        private static string BuildArchive(ImportProgress p, string tmp, string broken, string src, bool first)
        {
            long saved = 0, fromBackup = 0, fromOld = 0, qqs = 0; int bad = 0; bool rebuild = false; string backup = null;
            using (var db = NewBuildDb(tmp, true))
            {
                db.Transaction(delegate
                {
                    if (broken != null) { p.Set("来源档案损坏了，正在把能读的救回来…", 3); using (var s = OpenBroken(broken, true)) saved = CopyArchiveRows(p, s, db, ref bad); }
                    if (!first)
                        foreach (string b in ArchiveBackups())
                        {
                            p.Set("正在从备份补回来源档案…", 8); int badB = 0;
                            try { using (var s = new SqlDb(b, true, false)) fromBackup = CopyArchiveRows(p, s, db, ref badB); backup = b; } catch (ImportStopped) { throw; } catch (Exception ex) { LogWarn("备份用不了：" + b + "：" + ex.Message); continue; }
                            if (badB == 0) break;
                        }
                    if (!string.IsNullOrEmpty(src))
                    {
                        var keys = first ? new HashSet<long>() : null; int badLines = 0, n = 0;
                        long before = db.ScalarLong("SELECT count(*) FROM sources");
                        ReadOldLines(p, Path.Combine(src, OldSourcesName), "正在导入来源档案", 5, 15, line =>
                        {
                            if (line.Length == 0 || line[0] == '#') return;
                            var c = line.Split('\t');
                            if (!PutSourceIn(db, c)) { badLines++; return; }
                            n++; if (keys != null) keys.Add(SightingKey(c[0], c[6], c[4][0], long.Parse(c[1]), long.Parse(c[5])));
                        });
                        long after = db.ScalarLong("SELECT count(*) FROM sources");
                        fromOld = after - before;
                        if (badLines > 0) LogWarn("来源档案里有 " + badLines + " 行写坏了，跳过");
                        if (keys != null && keys.Count != after) throw new ImportStopped("来源档案核对条数对不上（应该 " + keys.Count + " 条，写进去 " + after + " 条），没有导入。");

                        p.Set("正在导入 QQ 对照表…", 16);
                        var oldCfg = ReadOldConfig(src); var all = ReadOldQqMaps(src, oldCfg, ref rebuild);
                        if (rebuild) LogWarn("QQ 对照表读不出来，下次同步 QCE 时会重新整理");
                        if (first) SetDbMeta(db, "merge_libs", LibListText(oldCfg)); // 当时那边有哪些图库：以后合并时认得出哪些是新加的
                        foreach (var kv in all.OrderBy(x => UpperKey(x.Key, 0, x.Key.Length))) // 按编号排好再写：快，文件紧凑，坏一块也只影响一小段
                        {
                            if (!first) { var q = db.Cached("SELECT 1 FROM qqmap WHERE k=?"); q.Bind(1, UpperKey(kv.Key, 0, kv.Key.Length)); bool has = q.Step(); q.Reset(); if (has) continue; } // 救回来的比旧文件新
                            PutQqIn(db, kv.Key, kv.Value);
                        }
                        qqs = db.ScalarLong("SELECT count(*) FROM qqmap");
                        if (first && qqs != all.Count) throw new ImportStopped("QQ 对照表核对条数对不上（应该 " + all.Count + " 条，写进去 " + qqs + " 条），没有导入。");
                    }
                    if (!first) rebuild = true; // 缺的那些，下次同步 QCE 时把全部导出文件重新过一遍补上
                    SetDbMeta(db, "import_from", src ?? ""); if (first) SetDbMeta(db, "import_time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    SetDbMeta(db, "rebuild", rebuild ? "1" : "0");
                });
                string chk = db.QuickCheck(); if (chk != null) throw new ImportStopped("新建的来源档案没通过检查：" + chk);
                long total = db.ScalarLong("SELECT count(*) FROM sources");
                if (first) return "来源档案 " + total + " 条，QQ 对照表 " + qqs + " 条。";
                return "来源档案共 " + total + " 条（救回 " + saved + " 条" + (backup != null ? "，从 " + File.GetLastWriteTime(backup).ToString("M 月 d 日") + "的备份补回 " + fromBackup + " 条" : "") + (fromOld > 0 ? "，从原来的文件补回 " + fromOld + " 条" : "") + "）；要是还有缺的，下次同步 QCE 时会自动补。";
            }
        }

        private static long CopyArchiveRows(ImportProgress p, SqlDb s, SqlDb db, ref int bad)
        {
            long before = db.ScalarLong("SELECT count(*) FROM sources");
            {
                bad += Salvage(p, s, "SELECT id,h,md5,qq,grp,t,kind,actor,msg FROM sources", "id", false, q =>
                {
                    var md5 = q.Blob(2); string msg = q.TextOrInt(8); char kind = (char)q.Int(6);
                    if (md5.Length != 16 || SightingKey(HexOf(md5), msg, kind, q.Long(3), q.Long(7)) != q.Long(1)) return false; // 指纹对不上：这行读出来是乱的
                    var w = db.Cached("INSERT OR IGNORE INTO sources(id,h,md5,qq,grp,t,kind,actor,msg) VALUES(?,?,?,?,?,?,?,?,?)");
                    w.Bind(1, q.Long(0)).Bind(2, q.Long(1)).Bind(3, md5).Bind(4, q.Long(3)).Bind(5, q.Long(4)).Bind(6, q.Long(5)).Bind(7, kind).Bind(8, q.Long(7)).BindTextOrInt(9, msg); w.Run();
                    if (db.Changes == 0) // 编号被别的行用了（备份之后又收过新的）：已经有的会再次跳过，没有的排到最后
                    {
                        w = db.Cached("INSERT OR IGNORE INTO sources(h,md5,qq,grp,t,kind,actor,msg) VALUES(?,?,?,?,?,?,?,?)");
                        w.Bind(1, q.Long(1)).Bind(2, md5).Bind(3, q.Long(3)).Bind(4, q.Long(4)).Bind(5, q.Long(5)).Bind(6, kind).Bind(7, q.Long(7)).BindTextOrInt(8, msg); w.Run();
                    }
                    return true;
                });
                bad += Salvage(p, s, "SELECT k,key,qq FROM qqmap", "k", true, q =>
                {
                    string key = q.Text(1); if (UpperKey(key, 0, key.Length) != q.Long(0)) return false;
                    var w = db.Cached("INSERT OR IGNORE INTO qqmap(k,key,qq) VALUES(?,?,?)"); w.Bind(1, q.Long(0)).Bind(2, key).BindTextOrInt(3, q.TextOrInt(2)); w.Run(); return true;
                });
            }
            return db.ScalarLong("SELECT count(*) FROM sources") - before;
        }

        /// <summary>
        /// 从（可能坏了的）库里尽量把一张表读出来：从头往后读到坏的地方，再从尾往前读到坏的地方，中间剩下的分成 16 段分别再试，
        /// 一直分到只剩几行为止。先试大段再试小段，次数用完时丢的只是最碎的。返回没读出来的段数。
        /// </summary>
        private static int Salvage(ImportProgress p, SqlDb from, string select, string key, bool hashed, Func<SqlStmt, bool> take)
        {
            int bad = 0, tries = 0, rows = 0; bool any = false; ulong bias = hashed ? 0x8000000000000000UL : 0; // hashed：编号是散开的 64 位指纹；否则是 1、2、3……
            var todo = new Queue<KeyValuePair<ulong, ulong>>();
            if (hashed) todo.Enqueue(new KeyValuePair<ulong, ulong>(0, ulong.MaxValue));
            else for (ulong a = 0, b = 16; a < 1UL << 34; a = b, b *= 16) todo.Enqueue(new KeyValuePair<ulong, ulong>(a, b - 1)); // 编号从 1 开始连着排：按大小一级一级分。一整段从 0 分到 170 亿的话，第一页和最后一页都坏时，要分很多次才碰得到中间好的
            ulong small = hashed ? 1UL << 46 : 4;
            while (todo.Count > 0)
            {
                var r = todo.Dequeue(); ulong lo = r.Key, hi = r.Value; bool done = false;
                // 试了 300 段，没有一段读得出来：整张表都没了（文件内容全是 0 这类），不再耗时间。只要读出来过就一直试到底——试过「连着 3000 段没有就停」，坏得厉害时会少救几千到几万条
                if (++tries > 20000 || tries > 300 && !any) { bad += todo.Count + 1; break; }
                if ((tries & 15) == 0) p.Set(p.Text, p.Pct); // 点了「停下」就停
                for (int desc = 0; desc < 2 && !done; desc++)
                    try
                    {
                        using (var q = from.Prepare(select + " WHERE " + key + " BETWEEN ? AND ? ORDER BY " + key + (desc == 1 ? " DESC" : "")))
                        {
                            q.Bind(1, (long)(lo ^ bias)).Bind(2, (long)(hi ^ bias));
                            bool got = false, messy = false; ulong lo0 = lo, hi0 = hi; // lo0 / hi0：读到上一行之前的位置
                            while (!done && q.Step())
                            {
                                any = got = true; if ((++rows & 0x3FFF) == 0) p.Set(p.Text, p.Pct);
                                if (!take(q)) bad++;
                                ulong at = (ulong)q.Long(0) ^ bias;
                                if (at < lo || at > hi) // 顺序乱了：这一行、或前面某几行的编号读出来是错的（坏了一个位、整页写成了别页的内容）。退回去，剩下的从另一头读、再分段试；多读几遍没关系，已经有的会跳过
                                {
                                    bad++; messy = true;
                                    if (desc == 0) lo = at < r.Key ? lo0 : Math.Min(lo0, at); else hi = at > r.Value ? hi0 : Math.Max(hi0, at);
                                    break;
                                }
                                lo0 = lo; hi0 = hi;
                                if (at == (desc == 0 ? hi : lo)) done = true; else if (desc == 0) lo = at + 1; else hi = at - 1;
                            }
                            any = true;
                            if (desc == 1 && !got && !messy) done = true; // 从头读到「没有了」还不算完，要从尾部确认一次：中间有一行的编号读出来偏大时，查询会以为已经到头
                        }
                    }
                    catch (SqlError ex) { if (!ex.IsCorrupt) throw; }
                if (done) continue;
                ulong size = hi - lo;
                if (size < small) { bad++; continue; }
                ulong step = size / 16 + 1;
                for (int i = 0; i < 16; i++)
                {
                    ulong a = lo + step * (ulong)i; if (a < lo || a > hi) break;
                    ulong b = a + step - 1; if (i == 15 || b > hi || b < a) b = hi;
                    todo.Enqueue(new KeyValuePair<ulong, ulong>(a, b));
                }
            }
            return bad;
        }

        /// <summary>
        /// 打开坏了的库来救数据（读的是一份副本，坏的原样留着）。最前面一页（文件头 + 各张表从第几页开始）坏了时整个库都打不开，
        /// 但表总是在新建的空库里按固定顺序建的，每张表的第一页都一样，所以拿一个空库的第一页换上去就能接着读。
        /// </summary>
        private static SqlDb OpenBroken(string path, bool archive)
        {
            string copy = path + ".salvage"; DeleteDbFiles(copy);
            File.Copy(path, copy); if (File.Exists(path + "-wal")) File.Copy(path + "-wal", copy + "-wal");
            for (int i = 0; ; i++)
            {
                var db = new SqlDb(copy, false, false);
                try
                {
                    db.Exec("PRAGMA writable_schema=ON"); // 文件被截短、目录里有坏的内容时也照样打开
                    CheckTables(db, archive);
                    db.ScalarLong(archive ? "SELECT count(*) FROM (SELECT id FROM sources LIMIT 1)" : "SELECT count(*) FROM (SELECT k FROM files LIMIT 1)");
                    return db;
                }
                catch (SqlError ex) { if (!ex.IsCorrupt || i > 0) { if (ex.IsCorrupt) return db; db.Dispose(); throw; } db.Dispose(); }
                string empty = path + ".empty"; DeleteDbFiles(empty);
                using (NewBuildDb(empty, archive)) { }
                byte[] page = new byte[4096]; using (var fs = File.OpenRead(empty)) fs.Read(page, 0, page.Length);
                DeleteDbFiles(empty);
                using (var fs = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite)) { long n = fs.Length / 4096; for (int b = 0; b < 4; b++) page[28 + b] = (byte)(n >> (24 - 8 * b)); fs.Write(page, 0, page.Length); }
            }
        }
        private static void DeleteDbFiles(string path) { foreach (string ext in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + ext); }

        // ---------- 图片索引 ----------
        private static string BuildIndex(ImportProgress p, string tmp, string broken, string src, bool first)
        {
            long saved = 0, total = 0, fromOld = 0;
            using (var db = NewBuildDb(tmp, false))
            {
                db.Transaction(delegate
                {
                    LoadNameTables(db);
                    if (broken != null) { p.Set("图片索引损坏了，正在把能读的救回来…", 25); saved = CopyIndexRows(p, broken, db); }
                    if (!string.IsNullOrEmpty(src)) fromOld = ImportOldIndex(p, db, src, first);
                    if (GetDbMeta(db, "n") == null) SetDbMeta(db, "n", db.ScalarLong("SELECT max(n) FROM files").ToString());
                    SetDbMeta(db, "import_from", src ?? "");
                    p.Set("正在建目录…", 94);
                    db.Exec(IndexIndexes);
                });
                string chk = db.QuickCheck(); if (chk != null) throw new ImportStopped("新建的图片索引没通过检查：" + chk);
                total = db.ScalarLong("SELECT count(*) FROM files");
            }
            if (first) return "图片索引 " + total + " 条。";
            return "图片索引共 " + total + " 条（救回 " + saved + " 条" + (fromOld > 0 ? "，从原来的文件补回 " + fromOld + " 条" : "") + "），缺的会重新读图补上。";
        }

        private static long CopyIndexRows(ImportProgress p, string from, SqlDb db)
        {
            using (var s = OpenBroken(from, false))
            {
                try
                {
                    foreach (string t in new[] { "dirs", "strs" })
                    {
                        var names = new Dictionary<long, string>(); var clash = new HashSet<long>(); // 同一个编号读出两个名字：有一个的编号坏了，两个都不要，用到它的图重新读——不然会配上别的图的来源、模型
                        Salvage(p, s, "SELECT id," + (t == "dirs" ? "path" : "s") + " FROM " + t, "id", false, q => { string v = q.Text(1), had; if (names.TryGetValue(q.Long(0), out had) && had != v) clash.Add(q.Long(0)); names[q.Long(0)] = v; return true; });
                        foreach (var kv in names) if (!clash.Contains(kv.Key)) { var w = db.Cached("INSERT INTO " + t + " VALUES(?,?)"); w.Bind(1, kv.Key).Bind(2, kv.Value); w.Run(); }
                    }
                    LoadNameTables(db);
                    Salvage(p, s, "SELECT k,d,f,t,s,v,mv,src,mdl,qq,pk,n FROM files", "k", true, q =>
                    {
                        string dir, f = q.Text(2);
                        if (!_dirById.TryGetValue(q.Int(1), out dir) || PathKey(JoinDir(dir, f)) != q.Long(0)) return false;
                        foreach (int c in new[] { 7, 8, 9 }) if (q.Int(c) != 0 && !_strById.ContainsKey(q.Int(c))) return false;
                        var w = db.Cached("INSERT OR IGNORE INTO files(k,d,f,t,s,v,mv,src,mdl,qq,pk,n) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)");
                        for (int c = 0; c < 12; c++) if (c == 2) w.Bind(3, f); else w.Bind(c + 1, q.Long(c));
                        w.Run(); return true;
                    });
                    Salvage(p, s, "SELECT k,pr FROM prompts", "k", true, q =>
                    {
                        string pr = q.Text(1); long pk = (long)PromptKeyOf(new CacheEntry { pr = pr });
                        var f = db.Cached("SELECT pk FROM files WHERE k=?"); f.Bind(1, q.Long(0)); bool same = f.Step() && f.Long(0) == pk; f.Reset();
                        if (!same) return false;
                        var w = db.Cached("INSERT OR IGNORE INTO prompts(k,pr) VALUES(?,?)"); w.Bind(1, q.Long(0)).Bind(2, pr); w.Run(); return true;
                    });
                    db.Exec("DELETE FROM files WHERE pk<>0 AND k NOT IN (SELECT k FROM prompts)"); // 提示词没救回来的：当没读过，重新读图
                    Salvage(p, s, "SELECT k,key,p,d FROM sim", "k", true, q => { string key = q.Text(1); if (SimKeyHash(key) != q.Long(0)) return false; PutSimIn(db, q.Long(0), key, ReadSimVal(q, 2)); return true; });
                    Salvage(p, s, "SELECT k,a FROM anim", "k", true, q => { char a = (char)q.Int(1); if (a != 'g' && a != 'w' && a != '-') return false; PutAnimIn(db, q.Long(0), a); return true; });
                    foreach (string t in new[] { "prm", "same", "tomato", "tomato_meta" })
                    {
                        string col = t == "same" ? "grp" : "val";
                        Salvage(p, s, "SELECT k,key," + col + " FROM " + t, "k", true, q =>
                        {
                            string key = q.Text(1); if ((t == "same" ? SimKeyHash(key) : TextKey(key)) != q.Long(0)) return false;
                            PutKvIn(db, t, col, q.Long(0), key, q.Text(2)); return true;
                        });
                    }
                    string ver = GetDbMeta(s, "same_ver"); if (ver != null) SetDbMeta(db, "same_ver", ver);
                }
                catch (SqlError ex) { if (!ex.IsCorrupt) throw; LogWarn("有的表整个读不出来：" + ex.Message); }
            }
            return db.ScalarLong("SELECT count(*) FROM files");
        }

        /// <summary>从旧文件导入；不是第一次（修复）时只补缺的。返回补进去的图片条数。</summary>
        private static long ImportOldIndex(ImportProgress p, SqlDb db, string src, bool first)
        {
            // 图片缓存：一行一条，后写的为准；先后（n）按第一次出现算，和原来读进内存时一样
            var at = new Dictionary<long, int>(1 << 20); var rows = new List<FileRow>(1 << 20); var names = new List<string>(1 << 20); var prompts = new Dictionary<int, string>();
            var sb = new StringBuilder(); int badLines = 0; var jss = NewJson(); long n0 = first ? 0 : db.ScalarLong("SELECT max(n) FROM files");
            ReadOldLines(p, Path.Combine(src, OldCacheName), "正在读取原来的图片索引", 20, 45, line =>
            {
                if (line.Length == 0) return;
                CacheEntry ce = null;
                try { ce = ParseCacheLineFast(line, sb); } catch { }
                if (ce == null) try { ce = jss.Deserialize<CacheEntry>(line); } catch { }
                if (ce == null || string.IsNullOrEmpty(ce.p)) { badLines++; return; } // 正好写到一半的最后一行也算在这里：那张图会重新读
                long k = PathKey(ce.p); int i;
                if (!at.TryGetValue(k, out i)) { at[k] = i = rows.Count; rows.Add(new FileRow { N = (int)n0 + i + 1 }); names.Add(null); }
                bool none = string.IsNullOrEmpty(ce.src) || ce.src == "none";
                rows[i] = new FileRow { K = k, T = ce.t, S = ce.s, V = ce.v, Mv = none ? 0 : ce.mv, Src = none ? 0 : StrId(db, ce.src), Mdl = StrId(db, ce.mdl), Qq = StrId(db, ce.qq), D = DirId(db, DirPart(ce.p)), N = rows[i].N };
                names[i] = NamePart(ce.p);
                if (string.IsNullOrEmpty(ce.pr)) prompts.Remove(i); else prompts[i] = ce.pr;
            });
            if (badLines > 0) LogWarn("原来的图片索引里有 " + badLines + " 行读不懂，跳过（对应的图会重新读）");
            p.Set("正在整理提示词…", 46);
            var pks = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
            System.Threading.Tasks.Parallel.ForEach(prompts, kv => pks[kv.Key] = (long)PromptKeyOf(new CacheEntry { pr = kv.Value }));
            var order = Enumerable.Range(0, rows.Count).ToArray(); Array.Sort(rows.Select(r => r.K).ToArray(), order); // 按编号排好再写：快，文件也紧凑
            long added = 0, sumT = 0, sumS = 0, sumN = 0; int done = 0;
            using (var ins = db.Prepare("INSERT OR IGNORE INTO files(k,d,f,t,s,v,mv,src,mdl,qq,pk,n) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)")) // 要放在 using 里：中途停下、硬盘写满时没释放的话，文件一直被自己占着，「再试一次」总是失败
            using (var insP = db.Prepare("INSERT OR REPLACE INTO prompts(k,pr) VALUES(?,?)"))
            foreach (int i in order)
            {
                if (++done % 20000 == 0) p.Set("正在写入图片索引 " + done + " / " + rows.Count, 47 + (int)(done * 28L / rows.Count));
                var r = rows[i]; long pk; pks.TryGetValue(i, out pk);
                ins.Bind(1, r.K).Bind(2, r.D).Bind(3, names[i]).Bind(4, r.T).Bind(5, r.S).Bind(6, r.V).Bind(7, r.Mv).Bind(8, r.Src).Bind(9, r.Mdl).Bind(10, r.Qq).Bind(11, pk).Bind(12, r.N).Run();
                if (db.Changes == 0) continue;
                added++; sumT += r.T % 1000003; sumS += r.S; sumN += r.N;
                if (pk != 0) insP.Bind(1, r.K).Bind(2, prompts[i]).Run();
            }
            if (first)
            {
                p.Set("正在核对…", 76);
                using (var q = db.Prepare("SELECT count(*),sum(t%1000003),sum(s),sum(n) FROM files"))
                    if (!q.Step() || q.Long(0) != at.Count || q.Long(1) != sumT || q.Long(2) != sumS || q.Long(3) != sumN) throw new ImportStopped("图片索引核对不上（应该 " + at.Count + " 条，写进去 " + q.Long(0) + " 条），没有导入。");
                int same = 0;
                using (var q = db.Prepare("SELECT k,pr FROM prompts")) while (q.Step()) { int i; string pr; if (at.TryGetValue(q.Long(0), out i) && prompts.TryGetValue(i, out pr) && pr == q.Text(1)) same++; }
                if (same != prompts.Count) throw new ImportStopped("提示词核对不上（应该 " + prompts.Count + " 条，一样的 " + same + " 条），没有导入。");
            }
            SetDbMeta(db, "n", (n0 + rows.Count).ToString());
            at = null; rows = null; names = null; prompts = null;

            // 其它几张小表：都能重新算，写坏的行直接跳过
            var sim = new Dictionary<long, KeyValuePair<string, SimVal>>();
            ReadOldLines(p, Path.Combine(src, "image_hashes.tsv"), "正在导入相似图指纹", 78, 81, line =>
            {
                var c = line.Split('\t'); ulong a, b; if (c.Length < 2 || c[0].Length < 3) return;
                long k = SimKeyHash(c[0]);
                if (c[1] == "x") sim[k] = new KeyValuePair<string, SimVal>(c[0], new SimVal());
                else if (c[1] == "-") sim.Remove(k);
                else if (c.Length >= 3 && ulong.TryParse(c[1], System.Globalization.NumberStyles.HexNumber, null, out a) && ulong.TryParse(c[2], System.Globalization.NumberStyles.HexNumber, null, out b)) sim[k] = new KeyValuePair<string, SimVal>(c[0], new SimVal { P = a, D = b, Ok = true });
            });
            WriteOldTable(db, "sim", first, sim, (k, v) => PutSimIn(db, k, v.Key, v.Value));
            var anim = new Dictionary<long, char>();
            ReadOldLines(p, Path.Combine(src, "image_anim.tsv"), "正在导入动图识别结果", 81, 85, line =>
            {
                int t = line.LastIndexOf('\t'); if (t <= 0 || t != line.Length - 2) return;
                char c = line[t + 1]; if (c == 'g' || c == 'w' || c == '-') anim[TextKey(line.Substring(0, t))] = c;
            });
            WriteOldTable(db, "anim", first, anim, (k, v) => PutAnimIn(db, k, v));
            foreach (var t in new[] { new[] { "prm", "image_params.tsv" }, new[] { "same", "image_same.tsv" }, new[] { "tomato", "tomato_checked.tsv" }, new[] { "tomato_meta", "tomato_meta.tsv" } })
            {
                var kv = new Dictionary<long, KeyValuePair<string, string>>(); bool isSame = t[0] == "same", head = isSame, use = true;
                ReadOldLines(p, Path.Combine(src, t[1]), "正在导入参数和分组", 86, 90, line =>
                {
                    if (head) { head = false; use = line == "#same\t" + SameIndexVer; return; }
                    int tab = line.IndexOf('\t'); if (!use || tab < 1 || isSame && (tab < 3 || tab >= line.Length - 3)) return;
                    string key = line.Substring(0, tab), val = line.Substring(tab + 1);
                    if (t[0] == "prm" && val.Split('\t').Length < 9 || t[0] == "tomato" && !(val.StartsWith("0") || val.StartsWith("1"))) return;
                    kv[isSame ? SimKeyHash(key) : TextKey(key)] = new KeyValuePair<string, string>(key, val);
                });
                WriteOldTable(db, t[0], first, kv, (k, v) => PutKvIn(db, t[0], isSame ? "grp" : "val", k, v.Key, v.Value));
                if (isSame) SetDbMeta(db, "same_ver", SameIndexVer);
            }
            if (first)
            {
                var ph = new Dictionary<long, KeyValuePair<int, string>>(); string sig = null;
                ReadOldLines(p, Path.Combine(src, "image_ph.tsv"), "正在导入过滤结果", 91, 93, line =>
                {
                    if (sig == null) { sig = line; return; }
                    var c = line.Split('\t'); ulong k; int len;
                    if (c.Length == 3 && ulong.TryParse(c[0], System.Globalization.NumberStyles.HexNumber, null, out k) && int.TryParse(c[1], out len)) ph[(long)k] = new KeyValuePair<int, string>(len, c[2]);
                });
                WriteOldTable(db, "ph", true, ph, (k, v) => PutPhIn(db, (ulong)k, v.Key, v.Value));
                if (sig != null) SetDbMeta(db, "ph_sig", sig);
            }
            return added;
        }

        private static void WriteOldTable<T>(SqlDb db, string table, bool first, Dictionary<long, T> rows, Action<long, T> put)
        {
            if (!first) using (var q = db.Prepare("SELECT k FROM " + table)) while (q.Step()) rows.Remove(q.Long(0)); // 救回来的比旧文件新
            var keys = rows.Keys.ToArray(); Array.Sort(keys);
            foreach (long k in keys) put(k, rows[k]);
            if (first && db.ScalarLong("SELECT count(*) FROM " + table) != rows.Count) throw new ImportStopped("核对条数对不上（" + table + "），没有导入。");
        }

        // ---------- 读旧文件（只读，旧版可能正开着、正往后面加内容） ----------
        private static void ReadOldLines(ImportProgress p, string path, string what, int from, int to, Action<string> each)
        {
            if (!File.Exists(path)) return;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                using (var rd = new StreamReader(fs, Encoding.UTF8, true, 1 << 16))
                {
                    string line, prev = null; bool half = false; int n = 0, waits = 0; long len = Math.Max(1, fs.Length); p.Set(what + "…", from);
                    while (true)
                    {
                        if ((line = rd.ReadLine()) != null)
                        {
                            if (half) { prev += line; half = false; continue; }
                            if (prev != null) each(prev);
                            prev = line; if (++n % 20000 == 0) p.Set(what + " " + n + " 条…", from + (int)((to - from) * fs.Position / len));
                            continue;
                        }
                        if (prev == null) return;
                        fs.Seek(-1, SeekOrigin.Current);
                        if (fs.ReadByte() == '\n' || ++waits > 5) { each(prev); return; }
                        half = true; Thread.Sleep(100); // 末尾没有换行：旧版可能正写到这行的一半，等它写完接着读
                    }
                }
            }
            catch (IOException ex) { throw new ImportStopped("读不了原来的文件 " + Path.GetFileName(path) + "：" + ex.Message + "\n这次没有导入，稍后再试一次。"); }
        }

        /// <summary>旧的 json：正式文件 → .tmp → .bak 依次试，只读（LoadDataFile 会改名、写回，不能用在别人的文件夹里）。都没有返回 null。</summary>
        private static string ReadOldJson(string path, string what, Func<string, bool> parse)
        {
            bool any = false; string err = "";
            foreach (string f in new[] { path, path + ".tmp", path + ".bak" })
            {
                if (!File.Exists(f)) continue;
                any = true;
                for (int i = 0; i < 4; i++)
                {
                    string t;
                    try { using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var rd = new StreamReader(fs, Encoding.UTF8)) t = rd.ReadToEnd(); }
                    catch (IOException ex) { err = ex.Message; Thread.Sleep(200); continue; }
                    if (SafeParse(parse, t)) return t;
                    err = "内容不完整"; break;
                }
            }
            if (any) LogWarn("原来的" + what + "读不出来（" + err + "）：" + path);
            return null;
        }

        private static bool _oldQqMapBusy; // 转换时那个文件夹里的 qq_map.json 一直被别的程序占着，没读到（内容坏了不算）
        private static Dictionary<string, string> ReadOldQqMaps(string src, AppConfig oldCfg, ref bool bad)
        {
            _oldQqMapBusy = false;
            var maps = new List<string> { Path.Combine(src, "qq_map.json") }; var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (oldCfg != null && !string.IsNullOrEmpty(oldCfg.qq_map_path) && !string.Equals(oldCfg.qq_map_path, maps[0], StringComparison.OrdinalIgnoreCase)) maps.Add(oldCfg.qq_map_path); // 用户选过别处的一份：后面的优先
            foreach (string m in maps)
            {
                if (!File.Exists(m)) continue;
                bool read = false; Dictionary<string, string> d = null; ReadOldJson(m, "QQ 对照表", t => { read = true; d = ParseQqMapJson(t); return true; });
                if (d == null) { bad = true; if (!read && m == maps[0]) _oldQqMapBusy = true; continue; }
                foreach (var kv in d) all[kv.Key] = kv.Value;
            }
            return all;
        }

        private static AppConfig ReadOldConfig(string src)
        {
            AppConfig c = null;
            ReadOldJson(Path.Combine(src, Path.GetFileName(ConfigPath)), "配置", t => (c = NewJson().Deserialize<AppConfig>(t)) != null);
            return c;
        }

        /// <summary>星标、名录、QCE 进度照抄一份；配置里会和那一份打架的开关关掉（只有用 --import-from 从别处导入时才用到）。回收站不带过来（到时间会真的删图）。</summary>
        private static void ImportSmallFiles(string src)
        {
            if (string.Equals(NormDir(src), NormDir(AppDir), StringComparison.OrdinalIgnoreCase)) return; // 程序就放在原来的文件夹里：本来就是这些文件
            foreach (string f in new[] { "image_stars.json", "qq_people.json", "qq_groups.json", "qce_export_state.json", "qce_synced_files.json", "meta_recheck.json" })
            {
                string dst = Path.Combine(AppDir, f), from = Path.Combine(src, f);
                if (File.Exists(dst) || !File.Exists(from) && !File.Exists(from + ".bak")) continue;
                string t = ReadOldJson(from, f, x => NewJson().DeserializeObject(x) != null);
                if (t != null) WriteTextAtomic(dst, t, false);
                else if (f == "image_stars.json") throw new ImportStopped("原来的星标文件读不出来，这次没有导入，稍后再打开一次。");
            }
            var c = ReadOldConfig(src);
            if (c == null || File.Exists(ConfigPath)) return;
            c.auto_check_update = false; c.lan_enabled = false; c.lan_port = new AppConfig().lan_port; c.lan_devices = new List<LanDevice>(); c.lan_pc_id = ""; // 手机访问默认关，配对也分开
            c.qce_auto_control = false; // 不让两个程序都去开关 QQ
            c.qq_map_path = "";         // 已经并进数据库了
            WriteTextAtomic(ConfigPath, NewJson().Serialize(c), false);
        }

        // ---------- 进度窗口 ----------
        private sealed class ImportProgress
        {
            internal volatile string Text = "正在准备…"; internal volatile int Pct; internal volatile bool Cancel, NoCancel; private string _logged = ""; // NoCancel：已经开始写了，不能停在中间
            internal void Set(string text, int pct)
            {
                if (Cancel && !NoCancel) throw new ImportStopped("已取消，没有改动任何数据。");
                if (text.EndsWith("…") && !char.IsDigit(text[Math.Max(0, text.Length - 5)]) && text != _logged) { _logged = text; LogInfo("准备数据：" + text); }
                Text = text; Pct = pct;
            }
        }

        /// <summary>在后台线程里做，同时开一个进度窗口；delay = 先等这么多毫秒，做完了就不弹（启动时用）。返回 null = 做完了，否则是出的错。</summary>
        private static Exception RunWithProgress(string head, string note, Action<ImportProgress> work, string askStop, int delay)
        {
            var p = new ImportProgress(); Exception err = null; bool done = false, asking = false;
            var th = new Thread(delegate () { try { work(p); } catch (Exception ex) { err = ex; } done = true; }) { IsBackground = true, Name = "Import" };
            if (delay > 0) { th.Start(); if (th.Join(delay)) return err; }
            using (var f = NewDialog(460))
            {
                var text = new Label { Left = 20, Top = 46, Width = 420, Height = 22, Text = p.Text }; var bar = new ProgressBar { Left = 20, Top = 74, Width = 420, Height = 18 };
                f.Controls.Add(new Label { Left = 20, Top = 16, Width = 420, Height = 24, Text = head, Font = new Font(f.Font, FontStyle.Bold) }); f.Controls.Add(text); f.Controls.Add(bar);
                if (note != null) f.Controls.Add(new Label { Left = 20, Top = 102, Width = 420, Height = 22, Text = note, ForeColor = SystemColors.GrayText });
                f.ClientSize = new Size(460, note != null ? 134 : 112); f.MinimizeBox = true;
                if (_quietForTest) { f.Opacity = 0; f.ShowInTaskbar = false; } else if (!_startedByAutoStart) FrontOnShow(f); // 开机自动启动时不抢到最前面
                f.FormClosing += (s, e) =>
                {
                    if (done || !_running || (e.CloseReason == CloseReason.WindowsShutDown && !p.NoCancel)) return; // 做完了，程序正在退出，或者电脑正在关机（没换上去之前旧文件都没动，下次打开重新转）
                    e.Cancel = true;
                    if (asking || p.NoCancel) return;
                    asking = true;
                    try { if (MessageBox.Show(f, askStop + "\n\n要停下吗？", AppTitle, MessageBoxButtons.YesNo) == DialogResult.Yes) p.Cancel = true; } finally { asking = false; }
                };
                using (var tm = new System.Windows.Forms.Timer { Interval = 100 })
                {
                    tm.Tick += delegate { text.Text = p.Text; bar.Value = Math.Max(0, Math.Min(100, p.Pct)); if (done && !asking) { tm.Stop(); f.Close(); } }; // 正问着「要停下吗」就做完了：等回答完再关，那时关会被上面拦下，窗口就再也关不掉
                    f.Shown += delegate { if (delay <= 0) th.Start(); tm.Start(); };
                    f.ShowDialog();
                }
            }
            th.Join();
            return err;
        }
    }
}
