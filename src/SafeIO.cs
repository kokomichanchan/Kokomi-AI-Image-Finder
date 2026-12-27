using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 数据文件安全读写（2026-12-02，代码审查 D1 / D4~D6 / 自动备份）===
    // 写：先写 .tmp 并刷盘 → （小文件）旧正式文件复制为 .bak → MoveFileEx 原子替换。替换中途被结束，正式文件要么是旧的要么是新的，不会是半截。
    // 读：正式文件 → .tmp → .bak 依次尝试；读不了（被占用）时本次运行禁止写入该文件，绝不用空数据覆盖。
    internal static partial class Program
    {
        // 与旧代码一致：UTF-8 带 BOM（File.WriteAllText(..., Encoding.UTF8) 的格式），旧版 exe 读取不受影响
        private static readonly UTF8Encoding Utf8WithBom = new UTF8Encoding(true);

        /// <summary>把文本原子写入 path。失败时抛异常，正式文件保持原样（完整的新内容留在 .tmp，下次启动读取时会被恢复）。</summary>
        private static void WriteTextAtomic(string path, string content, bool keepBak)
        {
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                using (var sw = new StreamWriter(fs, Utf8WithBom, 65536))
                {
                    sw.Write(content);
                    sw.Flush();
                    fs.Flush(true); // 先落盘再替换，断电也不会换上一个空文件
                }
            }
            ReplaceFileAtomic(tmp, path, keepBak);
        }

        /// <summary>旧名字（QceControl.cs 保存一键更新进度时调用）：现在同样是原子写入并保留 .bak。</summary>
        private static void WriteFileAtomic(string path, string content) { WriteTextAtomic(path, content, true); }

        /// <summary>用已写好并刷盘的 tmp 原子替换 path；keepBak 时先把旧正式文件复制成 path.bak（一代）。</summary>
        private static void ReplaceFileAtomic(string tmp, string path, bool keepBak)
        {
            if (keepBak && File.Exists(path))
            {
                try { File.Copy(path, path + ".bak", true); } catch (Exception ex) { LogWarn("备份 " + Path.GetFileName(path) + " 失败：" + ex.Message); }
            }
            int err = 0;
            for (int i = 0; i < 12; i++)
            {
                if (NativeMethods.MoveFileEx(tmp, path, NativeMethods.MOVEFILE_REPLACE_EXISTING | NativeMethods.MOVEFILE_WRITE_THROUGH)) return;
                err = Marshal.GetLastWin32Error();
                Thread.Sleep(50 + i * 40); // 杀毒软件 / 索引服务短暂占用时重试
            }
            throw new IOException("替换文件失败（Windows 错误 " + err + "）：" + path + "，新内容保留在 " + Path.GetFileName(tmp));
        }

        /// <summary>读整个文件，超过 max 字节的不读、返回 null（0 = 不限）。允许别的程序同时在写 / 删除（QQ 正在下载原图时 File.ReadAllBytes 会因共享冲突失败）。</summary>
        private static byte[] ReadAllBytesShared(string path, long max = 0)
        {
            byte[] all;
            try { all = ReadAllBytesCore(path, max); }
            catch (Exception ex) { NoteDiskBad(path, ex, false); throw; } // 在硬盘坏点上的记下来，后台不再反复读（DiskBad.cs）
            if (all != null) ForgetDiskBad(path);
            return all;
        }

        private static byte[] ReadAllBytesCore(string path, long max)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            {
                long len = fs.Length;
                if (max > 0 && len > max) return null;
                if (len > int.MaxValue) throw new IOException("文件过大：" + path);
                var buf = new byte[len];
                int got = ReadExact(fs, buf, 0, (int)len);
                if (got < len) Array.Resize(ref buf, got);
                return buf;
            }
        }

        /// <summary>超过 300 MB 的图片文件：不为了缩略图、指纹、检查混淆图把它整个读进内存（要占文件三四倍的内存，几个一起就可能把电脑拖垮）。点开看大图、复制、移动照常。</summary>
        private const long MaxDecodeBytes = 300L << 20;
        private static bool TooBigToDecode(string path)
        {
            try { return new FileInfo(path).Length > MaxDecodeBytes; } catch (Exception) { return false; }
        }

        // ---------- 读取 ----------
        private const int LoadMissing = 0;    // 文件不存在（全新）
        private const int LoadOk = 1;          // 正式文件读取成功
        private const int LoadRecovered = 2;   // 正式文件缺失 / 损坏，已从 .tmp / .bak 恢复并写回
        private const int LoadIoError = -1;    // 文件存在但读不了（被占用 / 权限）：本次不得写入
        private const int LoadCorrupt = -2;    // 正式文件损坏且无法恢复：已把坏文件改名保留，调用方可从空数据开始

        /// <summary>
        /// 读取 JSON 类数据文件。parse 收到文件文本，解析成功（并在闭包里保存结果）时返回 true。
        /// 依次尝试正式文件、.tmp（上次替换未完成时留下的完整新内容）、.bak（上一代）。
        /// </summary>
        private static int LoadDataFile(string path, string what, Func<string, bool> parse)
        {
            bool mainExists = File.Exists(path);
            bool mainCorrupt = false;
            Exception ioErr = null;
            if (mainExists)
            {
                string text = null;
                for (int attempt = 0; attempt < 4 && text == null; attempt++)
                {
                    try { text = File.ReadAllText(path, Encoding.UTF8); ioErr = null; }
                    catch (Exception ex) { ioErr = ex; Thread.Sleep(120 + attempt * 120); }
                }
                if (text != null)
                {
                    if (SafeParse(parse, text)) return LoadOk;
                    mainCorrupt = true;
                }
            }
            if (ioErr != null)
            {
                LogError("读取" + what + "失败（文件可能被其它程序占用），本次运行不会写入该文件以免覆盖：" + path, ioErr);
                return LoadIoError;
            }

            foreach (string cand in new string[] { path + ".tmp", path + ".bak" })
            {
                if (!File.Exists(cand)) continue;
                string t;
                try { t = File.ReadAllText(cand, Encoding.UTF8); } catch { continue; }
                if (!SafeParse(parse, t)) continue;
                try
                {
                    if (mainCorrupt) MoveAsideCorrupt(path);
                    string restoreTmp = path + ".restore";
                    File.Copy(cand, restoreTmp, true);
                    ReplaceFileAtomic(restoreTmp, path, false);
                }
                catch (Exception ex) { LogError("用 " + Path.GetFileName(cand) + " 恢复" + what + "后写回失败", ex); }
                LogWarn(what + (mainCorrupt ? "已损坏" : "不存在") + "，已从 " + Path.GetFileName(cand) + " 恢复：" + path);
                AddDataWarning("restore:" + path, what + (mainCorrupt ? "损坏" : "丢失") + "，已自动从备份恢复（" + Path.GetFileName(cand) + "）。");
                return LoadRecovered;
            }

            if (mainCorrupt)
            {
                string kept = MoveAsideCorrupt(path);
                LogWarn(what + "已损坏且没有可用备份，坏文件已改名保留为 " + kept);
                AddDataWarning("corrupt:" + path, what + "已损坏且没有可用备份，坏文件已改名保留（" + Path.GetFileName(kept) + "），已从空白开始。");
                return LoadCorrupt;
            }
            return LoadMissing;
        }

        private static bool SafeParse(Func<string, bool> parse, string text)
        {
            if (text == null) return false;
            try { return parse(text); } catch { return false; }
        }

        private static string MoveAsideCorrupt(string path)
        {
            string kept = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            try { File.Move(path, kept); } catch (Exception ex) { LogError("改名保留损坏文件失败 " + path, ex); }
            return kept;
        }

        // ---------- 数据问题提示（显示在网页顶部） ----------
        private static readonly ConcurrentDictionary<string, string> _dataWarnings = new ConcurrentDictionary<string, string>();
        private static void AddDataWarning(string key, string msg) { _dataWarnings[key] = msg; }
        private static void ClearDataWarning(string key) { string dummy; _dataWarnings.TryRemove(key, out dummy); }
        private static List<string> GetDataWarnings() { return _dataWarnings.Values.Distinct().ToList(); }

        // ---------- 自动备份（2026-12-02，审查功能建议 11）----------
        // 每天首次启动把小数据文件复制到 backup_auto\日期\，保留最近 10 份。
        // 来源档案数据库也每天备份一份（等图库载入完再做，BackupArchiveDaily），保留最近 3 份；备份好的要检查过才算数。
        private static string AutoBackupRoot { get { return Path.Combine(AppDir, "backup_auto"); } }
        private static readonly string[] SmallDataFiles = new string[]
        {
            "tiefsee_filter_config.json", "image_stars.json", "image_trash.json", "qq_people.json", "qq_groups.json", "qce_export_state.json", "qce_synced_files.json"
        };

        private static void RunAutoBackup()
        {
            try
            {
                string root = AutoBackupRoot;
                Directory.CreateDirectory(root);
                string verFile = Path.Combine(root, "last_version.txt");
                string lastVer = "";
                try { if (File.Exists(verFile)) lastVer = File.ReadAllText(verFile).Trim(); } catch { }
                string curVer = AppVersionText + " " + KokomiBuild.BuildInfo.BuiltAt;
                bool versionChanged = lastVer != curVer;
                string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                bool hasToday = Directory.GetDirectories(root, today + "*").Length > 0;
                if (hasToday && !versionChanged) return;

                string name = today + (versionChanged ? "_" + AppVersionText + "首次启动" : "");
                string dir = Path.Combine(root, name);
                if (Directory.Exists(dir)) dir = dir + "_" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
                Directory.CreateDirectory(dir);
                int copied = 0;
                var files = new List<string>(SmallDataFiles);
                foreach (string f in files)
                {
                    string src = Path.Combine(AppDir, f);
                    if (!File.Exists(src)) continue;
                    try { File.Copy(src, Path.Combine(dir, f), true); copied++; }
                    catch (Exception ex) { LogWarn("自动备份 " + f + " 失败：" + ex.Message); }
                }
                try { File.WriteAllText(verFile, curVer); } catch { }

                // 轮换：按名字（日期开头）排序，保留最近 10 份
                var dirs = Directory.GetDirectories(root).Where(d => Path.GetFileName(d) != MergeBackupDir).OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
                for (int i = 10; i < dirs.Count; i++)
                {
                    if (File.Exists(Path.Combine(dirs[i], Path.GetFileName(ArchiveDbPath)))) continue; // 来源档案的备份只留 3 份，由 BackupArchive 删旧的。它坏了、备份做不成又一直开着的时候，这里照删的话，十天后最后那份好的也没了
                    try { Directory.Delete(dirs[i], true); } catch { }
                }
                LogInfo("自动备份完成：" + dir + "（" + copied + " 个文件" + (versionChanged ? "，版本变化：" + (lastVer.Length > 0 ? lastVer : "首次") + " → " + curVer : "") + "）");
            }
            catch (Exception ex) { LogError("自动备份失败", ex); }
        }

        /// <summary>来源档案的备份，新的在前。</summary>
        private static List<string> ArchiveBackups()
        {
            try { return Directory.GetDirectories(AutoBackupRoot).Select(d => Path.Combine(d, Path.GetFileName(ArchiveDbPath))).Where(File.Exists).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList(); }
            catch { return new List<string>(); }
        }

        /// <summary>每天一次：图库载入完以后把来源档案整个复制一份，再把复制出来的检查一遍；顺便检查图片索引。坏的不会顶掉以前好的备份。</summary>
        private static void BackupArchiveDaily()
        {
            if (ArchiveBackedUpToday()) return;
            Thread.Sleep(5000);
            while (_running) { bool busy; lock (_stateLock) busy = _scanning; if (!busy) break; Thread.Sleep(1000); }
            BackupArchiveNow();
        }

        private static readonly object _arBackupLock = new object();
        private static bool ArchiveBackedUpToday() { var have = ArchiveBackups(); return have.Count > 0 && File.GetLastWriteTime(have[0]).Date == DateTime.Now.Date; }
        /// <summary>今天还没备份过就备份一份（合并之前也用，DbMerge.cs）。</summary>
        private static void BackupArchiveNow() { lock (_arBackupLock) if (_running && !_arBroken && !ArchiveBackedUpToday()) BackupArchive(); }

        private static void BackupArchive()
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string dir = Directory.GetDirectories(AutoBackupRoot, today + "*").OrderBy(d => d, StringComparer.Ordinal).LastOrDefault() ?? Path.Combine(AutoBackupRoot, today);
            Directory.CreateDirectory(dir);
            string dst = Path.Combine(dir, Path.GetFileName(ArchiveDbPath)), tmp = dst + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            if (!ArRead(false, "备份", db => { db.BackupTo(tmp); return true; })) return;
            string bad; using (var c = new SqlDb(tmp, true, false)) bad = c.QuickCheck(true); // 丢了补不回来的数据，查细一点
            if (bad != null)
            {
                File.Delete(tmp);
                DbFailed(new SqlError(Sqlite3.CORRUPT, "备份时检查没通过：" + bad), true, "备份"); return;
            }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
            foreach (string old in ArchiveBackups().Skip(3)) try { File.Delete(old); } catch { }
            long ms = sw.ElapsedMilliseconds;
            string ix = IxRead(null, "检查", db => db.QuickCheck());
            if (ix != null) DbFailed(new SqlError(Sqlite3.CORRUPT, ix), false, "检查");
            LogInfo("来源档案已备份（" + (new FileInfo(dst).Length >> 20) + " MB，" + ms + " ms）；图片索引检查" + (ix == null ? "没有问题" : "发现损坏") + "，" + (sw.ElapsedMilliseconds - ms) + " ms");
        }
    }
}
