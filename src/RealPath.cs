using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TiefseeFilterApp
{
    // === 文件夹真正的位置：同一个文件夹有几种写法时（文件夹链接 mklink /J、/D，网络路径写法），认出它们是同一个 ===
    // · 扫描：链接指到的地方已经在图库里列过就跳过，不然同一个文件列成两张，删掉「多余的一张」原图就没了；绕回上级的不往里走（Scanner.cs）。
    // · 移动 / 复制：目标其实就是图原来所在的文件夹时跳过（ViewerExport.cs）。
    // · 删除：同一个文件在别的图库里也列着时一起收进回收站、一起还原；彻底删除前再看一眼，还在别处显示着就不删（ImageTrash.cs）。
    // 认的是「文件夹 + 文件名」，不是文件编号：硬链接的两份是两个名字，删掉一份另一份还在，不算同一个文件。
    internal static partial class Program
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder buf, uint size, uint flags);
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct FileIdInfo { public uint attr; public long created, accessed, written; public uint vol, sizeHi, sizeLo, links, idHi, idLo; }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle h, out FileIdInfo info);

        /// <summary>文件夹真正的位置（链接都走完）。Path 可能是空的（没有盘符的盘）；Id = 卷序列号 + 文件夹编号（问不出来是空的）。</summary>
        private sealed class RealLoc { public string Path = "", Id = ""; }

        /// <summary>只问属性，不占用文件夹。打不开（不在、没权限、盘没接上）返回 null。</summary>
        private static RealLoc RealOf(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) return null;
                if (dir.Length == 2 && dir[1] == ':') dir += "\\";
                using (var h = CreateFileW(dir, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) // 0x02000000：允许打开文件夹
                {
                    if (h.IsInvalid) return null;
                    var r = new RealLoc(); FileIdInfo i;
                    if (GetFileInformationByHandle(h, out i) && i.vol != 0 && (i.idHi | i.idLo) != 0) r.Id = i.vol + ":" + i.idHi + ":" + i.idLo;
                    var sb = new StringBuilder(1024);
                    uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                    if (n >= sb.Capacity) { sb = new StringBuilder((int)n + 1); n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0); if (n >= sb.Capacity) n = 0; }
                    string p = n == 0 ? "" : sb.ToString();
                    if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p.Substring(8);
                    else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p.Substring(4);
                    r.Path = p.TrimEnd('\\');
                    return r;
                }
            }
            catch (Exception) { return null; }
        }

        private static bool IsUncPath(string p) { return p.StartsWith(@"\\", StringComparison.Ordinal); }

        /// <summary>两个写法是不是同一个文件夹。一边是网络写法、一边是本机路径时按编号认。每个文件夹只问一次，记在 cache 里；问不出来时只比文字。</summary>
        private static bool SameDir(string a, string b, Dictionary<string, RealLoc> cache)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            RealLoc x, y;
            if (!cache.TryGetValue(a, out x)) cache[a] = x = RealOf(a);
            if (!cache.TryGetValue(b, out y)) cache[b] = y = RealOf(b);
            if (x == null || y == null) return false;
            if (x.Path.Length > 0 && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase)) return true;
            return x.Id.Length > 0 && x.Id == y.Id && IsUncPath(x.Path) != IsUncPath(y.Path);
        }

        // ---------- 硬链接 ----------
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileNameW(string file, uint flags, ref uint len, StringBuilder name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileNameW(IntPtr h, ref uint len, StringBuilder name);
        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr h);
        /// <summary>同一个文件的全部硬链接（从 \ 开头、不带盘符）。问不出来（网络盘、不是 NTFS）返回空的。</summary>
        private static List<string> HardLinksOf(string path)
        {
            var res = new List<string>(); var sb = new StringBuilder(32768); uint n = (uint)sb.Capacity;
            IntPtr h = FindFirstFileNameW(path, 0, ref n, sb);
            if (h == new IntPtr(-1)) return res;
            try { do { res.Add(sb.ToString()); n = (uint)sb.Capacity; } while (FindNextFileNameW(h, ref n, sb)); }
            finally { FindClose(h); }
            return res;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle h, int cls, ref uint info, int size);
        /// <summary>删掉一个只读的硬链接，另外几个链接（原图）的只读属性不受影响。Windows 10 1809 以前的系统不支持，返回 false。</summary>
        private static bool DeleteIgnoreReadOnly(string path)
        {
            using (var h = CreateFileW(path, 0x00010000, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero)) // 只要「删除」权限；文件是符号链接时不跟过去
            {
                uint flags = 0x13; // FILE_DISPOSITION_DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
                return !h.IsInvalid && SetFileInformationByHandle(h, 21, ref flags, 4); // 21 = FileDispositionInfoEx
            }
        }

        // ---------- 扫描时遇到的文件夹链接 ----------
        private sealed class DirLinks
        {
            internal int Token;   // 列整个图库时填那次扫描的编号：用户换了图库就不再往下列。0 = 只列一个新出现的文件夹
            internal bool Any;    // 遇到过链接
            internal string OwnThumbs; // 图库里有程序自己的缩略图文件夹（跳过了）
            internal readonly List<KeyValuePair<string, string>> In = new List<KeyValuePair<string, string>>();      // 收进来的（指到图库外面）：图库里的写法 → 真正的位置
            internal readonly List<KeyValuePair<string, string>> Skipped = new List<KeyValuePair<string, string>>(); // 跳过的：图库里的写法 → 那个地方在图库里已经列过的写法
            internal bool Cancelled { get { return Token != 0 && Token != _scanToken; } }
        }
        private static volatile List<string> _skippedDirs = new List<string>(); // 当前图库里跳过的文件夹（以 \ 结尾）
        /// <summary>在跳过的文件夹里：图已经按另一种写法列着了，不再收一份。</summary>
        private static bool InSkippedDir(string path)
        {
            foreach (string d in _skippedDirs) if (PathUnder(path, d)) return true;
            return false;
        }

        /// <summary>
        /// 旧版会把链接里的图也列一遍。第一次跳过一个链接时：只打在链接那份上的星标、「不是占位图」给留下来的那份也记上（原来的不删），
        /// 再去掉链接那份的索引，不然「相同 2 张」和全部图库的列表里还有它。链接里的文件夹自己也是「已有图库」时索引不动。
        /// </summary>
        private static void MergeSkippedDirs(string folder, DirLinks links)
        {
            try { MergeSkippedDirsCore(folder, links); } catch (Exception ex) { LogError("处理重复的文件夹链接", ex); }
        }
        private static void MergeSkippedDirsCore(string folder, DirLinks links)
        {
            if (links.OwnThumbs != null && AnyFilesUnder(links.OwnThumbs + "\\") && DropIndexUnder(links.OwnThumbs + "\\", null) > 0) LogInfo("旧版把程序自己的缩略图也当成图片收进来了，已从索引里去掉：" + links.OwnThumbs);
            if (links.Skipped.Count == 0) return;
            string cur = NormDir(folder);
            var others = FolderFavsSnapshot().Select(x => NormDir(x.path)).Where(p => p.Length > 0 && !string.Equals(p, cur, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var l in links.Skipped)
            {
                string mark = "link " + l.Key.ToLowerInvariant(), to = l.Value.ToLowerInvariant(), from = l.Key + "\\"; int stars = 0;
                bool shared = others.Any(o => PathUnder(o + "\\", from) || PathUnder(from, o + "\\"));
                if (IxRead(to, "查合并过的链接", db => GetDbMeta(db, mark)) == to && (shared || !AnyFilesUnder(from))) continue; // 做过了（读不了库也先不做，下次扫描再说）
                Func<string, string, string> moved = (key, head) => head + l.Value.ToLowerInvariant() + "\\" + key.Substring(head.Length + from.Length);
                lock (_starLock)
                {
                    var dict = EnsureStarsLoadedLocked(); if (dict == null) continue; // 星标文件这会儿读不了：下次扫描再说
                    string head = "path:" + from;
                    foreach (var kv in dict.Where(x => x.Key.StartsWith(head, StringComparison.OrdinalIgnoreCase)).ToList()) { string k = moved(kv.Key, "path:"); if (!dict.ContainsKey(k)) { dict[k] = kv.Value; stars++; } }
                    if (stars > 0) { try { SaveStarsLocked(dict); } catch (Exception ex) { LogError("跳过的链接里的星标没能记到留下来的那份上", ex); continue; } }
                }
                if (_config.ph_exceptions != null) CopyPhExceptions(_config.ph_exceptions.Where(k => k.StartsWith("p:" + from, StringComparison.OrdinalIgnoreCase)).Select(k => new KeyValuePair<string, string>(k.Substring(2), moved(k, "p:").Substring(2))).ToList());
                int rows = DropIndexUnder(shared ? null : from, db => SetDbMeta(db, mark, to));
                if (rows < 0 || rows + stars == 0) continue;
                _simGlobalDirty = _simGlobalMust = true; RootLoc gone; _rootLoc.TryRemove(cur, out gone);
                LogInfo("文件夹链接 " + l.Key + " 指到的地方已经在图库里，不再重复列：去掉 " + rows + " 条索引" + (stars > 0 ? "，" + stars + " 个星标记到 " + l.Value : ""));
            }
        }

        /// <summary>去掉一个文件夹里全部图的索引，返回去掉了几条；写不进去返回 -1。</summary>
        private static int DropIndexUnder(string dirWithSlash, Action<SqlDb> also)
        {
            var dirs = dirWithSlash == null ? new List<int>() : DirIdsUnder(dirWithSlash); int rows = 0;
            bool ok = IxWrite("去掉不该列的图的索引", db =>
            {
                rows = 0;
                foreach (int d in dirs)
                {
                    var q = db.Cached("DELETE FROM prompts WHERE k IN (SELECT k FROM files WHERE d=?)"); q.Bind(1, d); q.Run();
                    q = db.Cached("DELETE FROM files WHERE d=?"); q.Bind(1, d); q.Run(); rows += db.Changes;
                }
                if (also != null) also(db);
            });
            if (ok && rows > 0) _simGlobalDirty = _simGlobalMust = true;
            return ok ? rows : -1;
        }

        // ---------- 同一个文件在各个图库里的其它路径 ----------
        private sealed class RootLoc
        {
            public RealLoc Loc; public int Tick, Keep; // 图库真正的位置（null = 打不开）、什么时候问的、多少毫秒内不用再问
            public List<KeyValuePair<string, RealLoc>> Links = new List<KeyValuePair<string, RealLoc>>(); public int LinksTick, LinksDirs = -1; // 图库里的文件夹链接、什么时候查的、那时索引里有几个文件夹
        }
        private static readonly ConcurrentDictionary<string, RootLoc> _rootLoc = new ConcurrentDictionary<string, RootLoc>(StringComparer.OrdinalIgnoreCase);

        /// <summary>图库里有图的文件夹链接 → 真正的位置。按索引里记着的文件夹找，这次运行没打开过的图库也查得到。</summary>
        private static List<KeyValuePair<string, RealLoc>> LinksUnder(string root)
        {
            var res = new List<KeyValuePair<string, RealLoc>>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); string prefix = root + "\\";
            foreach (string d in _dirById.Values)
                if (PathUnder(d, prefix))
                    for (string p = d; p.Length > prefix.Length && seen.Add(p); p = DirPart(p))
                        try
                        {
                            int a = (int)new DirectoryInfo(p).Attributes; // 不在了 = -1
                            if (a == -1 || (a & (int)FileAttributes.ReparsePoint) == 0) continue;
                            var loc = RealOf(p);
                            if (loc != null && loc.Path.Length > 0 && !loc.Path.Equals(p, StringComparison.OrdinalIgnoreCase) && AnyFilesUnder(p + "\\")) res.Add(new KeyValuePair<string, RealLoc>(p, loc));
                        }
                        catch (Exception) { } // 路径太长之类
            return res;
        }
        private static bool AnyFilesUnder(string dirWithSlash)
        {
            var dirs = DirIdsUnder(dirWithSlash);
            return IxRead(true, "查文件夹里有没有图", db =>
            {
                foreach (int d in dirs) { var q = db.Cached("SELECT 1 FROM files WHERE d=? LIMIT 1"); q.Bind(1, d); bool any = q.Step(); q.Reset(); if (any) return true; }
                return false;
            });
        }

        /// <summary>「已有图库」和当前图库各自真正的位置。断开的网络盘可能要等很久才回答：一次最多等 1.5 秒，问得慢的 10 分钟内不再问。</summary>
        private static List<KeyValuePair<string, RealLoc>> LibraryRoots(int waitMs = 1500)
        {
            string cur; lock (_stateLock) { cur = _currentFolder ?? ""; }
            var roots = FolderFavsSnapshot().Select(f => NormDir(f.path)).Concat(new[] { NormDir(cur) }).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var tasks = new List<Task>();
            foreach (string root in roots)
            {
                string p = root; RootLoc l; int now = Environment.TickCount;
                if (_rootLoc.TryGetValue(p, out l) && unchecked(now - l.Tick) < l.Keep) continue;
                var r = l ?? new RootLoc();
                _rootLoc[p] = new RootLoc { Loc = r.Loc, Tick = now, Keep = 600000, Links = r.Links, LinksTick = r.LinksTick, LinksDirs = r.LinksDirs };
                tasks.Add(Task.Factory.StartNew(delegate
                {
                    var loc = RealOf(p); int end = Environment.TickCount;
                    var got = new RootLoc { Loc = loc, Tick = end, Keep = unchecked(end - now) > 500 ? 600000 : 2000, Links = r.Links, LinksTick = r.LinksTick, LinksDirs = r.LinksDirs };
                    _rootLoc[p] = got;
                    int dirs = _dirById.Count;
                    if (loc == null || got.LinksDirs == dirs && unchecked(end - got.LinksTick) < 600000) return;
                    var links = LinksUnder(p); // 文件夹很多时要一会儿，所以不是每次都查
                    _rootLoc[p] = new RootLoc { Loc = loc, Tick = end, Keep = got.Keep, Links = links, LinksTick = end, LinksDirs = dirs };
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }
            if (tasks.Count > 0) { try { Task.WaitAll(tasks.ToArray(), waitMs); } catch (Exception ex) { LogError("查图库真正的位置", ex); } }
            var res = new List<KeyValuePair<string, RealLoc>>();
            foreach (string p in roots) { RootLoc l; if (_rootLoc.TryGetValue(p, out l) && l.Loc != null) { res.Add(new KeyValuePair<string, RealLoc>(p, l.Loc)); res.AddRange(l.Links); } }
            return res;
        }

        /// <summary>同一个文件在各个图库里的其它路径（图库本身是链接、网络写法，或图库里有指过来的链接）。绝大多数人没有。每个文件夹只查一次，记在 cache 里。</summary>
        private static List<string> OtherPathsOf(string file, Dictionary<string, List<string>> cache)
        {
            string dir = Path.GetDirectoryName(file) ?? "", name = Path.GetFileName(file); List<string> dirs;
            if (!cache.TryGetValue(dir, out dirs)) cache[dir] = dirs = OtherDirsOf(dir);
            return dirs.Select(d => d + "\\" + name).ToList();
        }
        /// <summary>移动、复制的目标文件夹其实在图库里，只是换了种写法（文件夹链接、网络路径、映射的盘）：换成图库里的写法，不然列表和按路径记的星标对不上。用不着换的原样返回。</summary>
        private static string LibraryWayOf(string dir)
        {
            string cur; lock (_stateLock) { cur = NormDir(_currentFolder ?? "") + "\\"; }
            Func<string, bool> inCur = p => cur.Length > 1 && PathUnder(p + "\\", cur) && !InSkippedDir(p + "\\");
            if (inCur(dir)) return dir;
            var ways = OtherDirsOf(dir);
            return ways.FirstOrDefault(inCur) ?? (FolderFavsSnapshot().Any(f => PathUnder(dir + "\\", NormDir(f.path) + "\\")) ? dir : ways.FirstOrDefault() ?? dir);
        }
        private static List<string> OtherDirsOf(string dir)
        {
            var dirs = new List<string>(); var me = RealOf(dir); var now = new Dictionary<string, RealLoc>(StringComparer.OrdinalIgnoreCase);
            if (me == null || me.Path.Length == 0) return dirs;
            List<KeyValuePair<string, string>> ups = null; // 各级上级文件夹和它的编号：一边是网络写法、一边是本机路径时才要
            foreach (var root in LibraryRoots())
            {
                string alias = null; var rl = root.Value;
                if (rl.Path.Length > 0 && PathUnder(me.Path + "\\", rl.Path + "\\")) alias = root.Key + me.Path.Substring(rl.Path.Length);
                else if (rl.Id.Length > 0 && IsUncPath(rl.Path) != IsUncPath(me.Path))
                {
                    if (ups == null)
                    {
                        ups = new List<KeyValuePair<string, string>>();
                        for (string p = me.Path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p)) { var u = RealOf(p); if (u != null && u.Id.Length > 0) ups.Add(new KeyValuePair<string, string>(p.TrimEnd('\\'), u.Id)); }
                    }
                    foreach (var u in ups) if (u.Value == rl.Id) { alias = root.Key + me.Path.Substring(u.Key.Length); break; }
                }
                if (alias != null && !string.Equals(alias, dir, StringComparison.OrdinalIgnoreCase) && !dirs.Contains(alias, StringComparer.OrdinalIgnoreCase)
                    && SameDir(alias, dir, now)) dirs.Add(alias); // 链接指到哪是几分钟前记的，可能已经改指别处、去掉了：现在再核对一遍，不然图会进错文件夹
            }
            return dirs;
        }
    }
}
