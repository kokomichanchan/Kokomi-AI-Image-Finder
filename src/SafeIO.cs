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

        /// <summary>读整个文件，允许别的程序同时在写 / 删除（QQ 正在下载原图时 File.ReadAllBytes 会因共享冲突失败）。</summary>
        private static byte[] ReadAllBytesShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            {
                long len = fs.Length;
                if (len > int.MaxValue) throw new IOException("文件过大：" + path);
                var buf = new byte[len];
                int got = ReadExact(fs, buf, 0, (int)len);
                if (got < len) Array.Resize(ref buf, got);
                return buf;
            }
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
        // 每天首次启动把小数据文件复制到 backup_auto\日期\；版本变化（升级 / 降级后首次启动）时连同来源档案一起备份。
        // 保留最近 10 份；来源档案（约 46MB）只在最近 2 份里保留。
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
                if (versionChanged) files.Add("image_sources.tsv");
                foreach (string f in files)
                {
                    string src = Path.Combine(AppDir, f);
                    if (!File.Exists(src)) continue;
                    try { File.Copy(src, Path.Combine(dir, f), true); copied++; }
                    catch (Exception ex) { LogWarn("自动备份 " + f + " 失败：" + ex.Message); }
                }
                try { File.WriteAllText(verFile, curVer); } catch { }

                // 轮换：按名字（日期开头）排序，保留最近 10 份；来源档案只留最近 2 份
                var dirs = Directory.GetDirectories(root).OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
                for (int i = 10; i < dirs.Count; i++) { try { Directory.Delete(dirs[i], true); } catch { } }
                int tsvKept = 0;
                foreach (string d in dirs.Take(10))
                {
                    string tsv = Path.Combine(d, "image_sources.tsv");
                    if (!File.Exists(tsv)) continue;
                    if (++tsvKept > 2) { try { File.Delete(tsv); } catch { } }
                }
                LogInfo("自动备份完成：" + dir + "（" + copied + " 个文件" + (versionChanged ? "，版本变化：" + (lastVer.Length > 0 ? lastVer : "首次") + " → " + curVer : "") + "）");
            }
            catch (Exception ex) { LogError("自动备份失败", ex); }
        }
    }
}
