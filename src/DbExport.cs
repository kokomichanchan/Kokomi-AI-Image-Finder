using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 导出成旧版的文本文件：换回旧版、或给直接读这些文件的工具用（提示词收集器读 tiefsee_filter_cache.jsonl 和 image_params.tsv）===
    // 写到一个新文件夹里，不碰别的文件；格式和旧版写的一样，放回旧版的文件夹就能用。
    internal static partial class Program
    {
        private static void ExportLegacyFromTray()
        {
            string dir;
            using (var d = new FolderBrowserDialog { Description = "导出到哪里？会在里面新建一个文件夹，不会覆盖别的文件。" }) { if (d.ShowDialog() != DialogResult.OK) return; dir = d.SelectedPath; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                string msg;
                try { msg = ExportLegacy(Path.Combine(dir, "检索器数据导出_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"))); } catch (Exception ex) { LogError("导出", ex); msg = "导出失败：" + ex.Message; }
                try { _uiForm.BeginInvoke((MethodInvoker)delegate { MessageBox.Show(msg, AppTitle); }); } catch { }
            });
        }

        private const string SourceCols = "md5,qq,grp,t,kind,actor,msg";
        /// <summary>来源档案的一条，写成 image_sources.tsv 里的一行（前七列是 SourceCols）。</summary>
        private static string SourceLine(SqlStmt q) { return HexOf(q.Blob(0)) + "\t" + q.Long(1) + "\t" + q.Long(2) + "\t" + q.Long(3) + "\t" + (char)q.Int(4) + "\t" + q.Long(5) + "\t" + q.TextOrInt(6); }

        private static string ExportLegacy(string dir)
        {
            Directory.CreateDirectory(dir);
            if (File.Exists(Path.Combine(dir, OldCacheName))) throw new IOException("这个文件夹里已经有 " + OldCacheName + " 了，换一个空文件夹");
            FlushSimIndex(); FlushAnimIndex(); FlushPrmIndex(); FlushSameIndex();
            int files = 0, sources = 0; var utf8 = new UTF8Encoding(false); var animKeys = new Dictionary<long, string>();
            Func<string, StreamWriter> open = f => new StreamWriter(Path.Combine(dir, f), false, utf8, 1 << 16);
            bool ok = IxRead(false, "导出", db =>
            {
                var sb = new StringBuilder();
                using (var w = open(OldCacheName))
                using (var q = db.Prepare("SELECT " + FileCols + ",f,(SELECT pr FROM prompts WHERE prompts.k=files.k) FROM files ORDER BY n"))
                    while (q.Step())
                    {
                        var r = ReadFileRow(q); string p = JoinDir(DirOf(r.D), q.Text(11));
                        w.WriteLine(SerializeCacheEntry(new CacheEntry { p = p, t = r.T, s = r.S, v = r.V, mv = r.Mv, src = SrcOf(r.Src), mdl = StrOf(r.Mdl), qq = StrOf(r.Qq), pr = q.IsNull(12) ? "" : q.Text(12) }, sb));
                        string ak = p.ToLowerInvariant() + "|" + r.T + "|" + r.S; animKeys[TextKey(ak)] = ak; files++;
                    }
                using (var w = open("image_hashes.tsv")) using (var q = db.Prepare("SELECT key,p,d FROM sim"))
                    while (q.Step()) { var v = ReadSimVal(q, 1); w.WriteLine(q.Text(0) + "\t" + (v.Ok ? v.P.ToString("x16") + "\t" + v.D.ToString("x16") : "x")); }
                using (var w = open("image_anim.tsv")) using (var q = db.Prepare("SELECT k,a FROM anim"))
                    while (q.Step()) { string k; if (animKeys.TryGetValue(q.Long(0), out k)) w.WriteLine(k + "\t" + (char)q.Int(1)); }
                foreach (var t in new[] { new[] { "prm", "val", "image_params.tsv" }, new[] { "same", "grp", "image_same.tsv" }, new[] { "tomato", "val", "tomato_checked.tsv" }, new[] { "tomato_meta", "val", "tomato_meta.tsv" } })
                    using (var w = open(t[2]))
                    {
                        if (t[0] == "same") w.WriteLine("#same\t" + SameIndexVer);
                        using (var q = db.Prepare("SELECT key," + t[1] + " FROM " + t[0])) while (q.Step()) w.WriteLine(q.Text(0) + "\t" + q.Text(1));
                    }
                return true;
            });
            ok &= ArRead(false, "导出", db =>
            {
                using (var w = open(OldSourcesName))
                {
                    w.WriteLine("#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id");
                    using (var q = db.Prepare("SELECT " + SourceCols + " FROM sources ORDER BY id"))
                        while (q.Step()) { w.WriteLine(SourceLine(q)); sources++; }
                }
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var q = db.Prepare("SELECT key,qq FROM qqmap")) while (q.Step()) map[q.Text(0)] = q.TextOrInt(1);
                WriteTextAtomic(Path.Combine(dir, "qq_map.json"), NewJson().Serialize(map), false);
                return true;
            });
            // 回收站清单不带（和 ImportSmallFiles 一样）：另一份检索器拿着它，到时间会真的删图，哪怕这边已经还原了。设置也不带：里面有手机配对、自动开关 QCE，两份一起用会打架
            foreach (string f in new[] { "image_stars.json", "qq_people.json", "qq_groups.json", "qce_export_state.json", "qce_synced_files.json", "meta_recheck.json" })
                if (File.Exists(Path.Combine(AppDir, f))) File.Copy(Path.Combine(AppDir, f), Path.Combine(dir, f), true);
            if (!ok) throw new IOException("数据库没能完整读出来，导出的文件不完整，请不要用它");
            return "导出好了：图片 " + files + " 条，来源档案 " + sources + " 条，还有 QQ 对照表、星标、名录。\n" + dir + "\n\n没有导出：设置、过滤规则、手机配对、回收站记录。\n要换回旧版，把这些文件放回检索器原来的文件夹就行，没导出的那几样还在那里。\n放到别的文件夹单独用的话，还在回收站里的图会重新出现在列表里。";
        }
    }
}
