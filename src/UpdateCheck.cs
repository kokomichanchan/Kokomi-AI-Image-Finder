using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 检查更新（v3.2，2026-12-03，清单 E1）===
    // 启动约 30 秒后（之后每 24 小时）读一次 GitHub 上发布仓库的最新版本：
    //   https://api.github.com/repos/kokomichanchan/Kokomi-AI-Image-Finder/releases/latest
    // 只是一个公开的 GET 请求，不带任何用户信息（User-Agent 是固定的程序名）；配置 auto_check_update = false 可以关掉。
    // 有新版本时网页顶部提示；用户点「下载并安装」时网页先让后台重新查一次（/api/update_check，免得装上的是几小时前查到、已经不是最新的版本），确认后才下载安装包（只认这个仓库 Releases 里名字符合「Kokomi-AI-Image-Finder-Setup-v版本号.exe」或「扣扣米原图检索器_安装升级_v版本号.exe」的文件），
    // 核对大小（GitHub 提供 sha256 时也核对），然后以 --dir=本程序目录 --auto 运行安装包：安装包会关掉本程序、换上新版、再启动。
    // 国内备用（2026-12-05）：GitHub 查不到（连不上、超时、次数用完）时改查 Gitee 上的同名镜像仓库；下载时一个地址失败就换另一个。
    // Gitee 的接口不给文件大小和校验码，校验码从更新说明里「SHA-256」那串 64 位十六进制取；既没有校验码也不知道大小时不自动安装。
    internal static partial class Program
    {
        private const string UpdateRepo = "kokomichanchan/Kokomi-AI-Image-Finder";
        private const string UpdatePage = "https://github.com/" + UpdateRepo + "/releases";
        private const string GiteeRepo = "kokomichan/Kokomi-AI-Image-Finder";
        private const string GiteePage = "https://gitee.com/" + GiteeRepo + "/releases";
        internal static bool _updNoGithubForTest;   // 测试用：命令行 --update-no-github，当作 GitHub 连不上（查版本和下载都跳过 GitHub）
        private static readonly Regex Sha256InNotesRe = new Regex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])", RegexOptions.Compiled);
        // GitHub 可能改掉附件名里的中文，所以 Releases 里用英文名「Kokomi-AI-Image-Finder-Setup-v版本号.exe」（2026-12-03 v1.0 起），中文名也照样认
        private static readonly Regex UpdateAssetRe = new Regex(@"^(扣扣米原图检索器_安装升级_|Kokomi-AI-Image-Finder-Setup-)v\d+(\.\d+){1,2}\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly object _updLock = new object();
        private static Dictionary<string, object> _updInfo;       // 最近一次检查的结果
        private static int _updBusy;                               // 1 = 正在下载 / 安装
        private static string _updProgress = "";

        private static void StartUpdateChecker()
        {
            var th = new Thread(() =>
            {
                try
                {
                    Thread.Sleep(30000);   // 等启动时载入图库那一阵忙完
                    while (_running)
                    {
                        bool failed = false;
                        if (_config.auto_check_update)
                            try { var r = CheckUpdateNow(); object ok; failed = !(r.TryGetValue("ok", out ok) && true.Equals(ok)) || r.ContainsKey("check_error"); }
                            catch (Exception ex) { failed = true; LogError("检查更新", ex); }
                        for (int i = 0; i < (failed ? 30 : 24 * 60) && _running; i++) Thread.Sleep(60000); // 没查成（刚开机还没连上网）：半小时后再查
                    }
                }
                catch (Exception ex) { LogError("检查更新线程", ex); }
            }) { IsBackground = true, Name = "UpdateCheck", Priority = ThreadPriority.BelowNormal };
            th.Start();
        }

        /// <summary>比较版本号「3.1」「3.10」「4.0.1」：a 比 b 新返回 1。</summary>
        private static int CompareVersions(string a, string b)
        {
            var pa = (a ?? "").Trim().TrimStart('v', 'V').Split('.');
            var pb = (b ?? "").Trim().TrimStart('v', 'V').Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int x = 0, y = 0;
                if (i < pa.Length) int.TryParse(pa[i], out x);
                if (i < pb.Length) int.TryParse(pb[i], out y);
                if (x != y) return x > y ? 1 : -1;
            }
            return 0;
        }

        private static HttpWebRequest NewGitHubRequest(string url, int timeoutMs)
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2（.NET 4.x 默认可能没开）
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "KokomiImageFinder-UpdateCheck";
            req.Accept = url.IndexOf("api.github.com", StringComparison.OrdinalIgnoreCase) >= 0 ? "application/vnd.github+json" : "application/json";
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            return req;
        }

        private static bool IsUpdateHostAllowed(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".githubusercontent.com") || host == "gitee.com" || host.EndsWith(".gitee.com");
        }

        private static bool IsGitHubHost(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".github.com") || host.EndsWith(".githubusercontent.com");
        }

        /// <summary>读一个来源（GitHub / Gitee）的最新版本。连不上返回 null 并给出 err；「还没有发布过版本」也算读到了。</summary>
        private static Dictionary<string, object> FetchLatestRelease(bool github, string current, out string err)
        {
            err = "";
            string api = github ? "https://api.github.com/repos/" + UpdateRepo + "/releases/latest" : "https://gitee.com/api/v5/repos/" + GiteeRepo + "/releases/latest";
            var res = new Dictionary<string, object> { { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }, { "source", github ? "github" : "gitee" }, { "page", github ? UpdatePage : GiteePage } };
            if (github && _updNoGithubForTest) { err = "测试：当作连不上"; return null; }
            string json;
            try
            {
                var req = NewGitHubRequest(api, 10000);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                var hr = ex.Response as HttpWebResponse;
                if (hr != null && hr.StatusCode == HttpStatusCode.NotFound) { res["ok"] = true; res["newer"] = false; res["none"] = true; res["msg"] = "还没有发布过版本"; return res; }
                err = ex.Message; return null;
            }
            catch (Exception ex) { err = ex.Message; return null; }
            IDictionary<string, object> d = null;
            try { d = NewJson().DeserializeObject(json) as IDictionary<string, object>; } catch { }   // 代理、加速工具可能塞回来一个网页：当作看不懂，去查另一个来源
            if (d == null || JStr(d, "tag_name").Length == 0)
            {
                if (!github && json.Trim() == "null") { res["ok"] = true; res["newer"] = false; res["none"] = true; res["msg"] = "还没有发布过版本"; return res; }
                err = "返回的内容看不懂"; return null;
            }
            string tag = JStr(d, "tag_name"), latest = tag.TrimStart('v', 'V');
            bool newer = latest.Length > 0 && CompareVersions(latest, current) > 0;
            string body = JStr(d, "body"), notes = body;
            if (notes.Length > 3000) notes = notes.Substring(0, 3000) + "…";
            res["ok"] = true; res["latest"] = latest; res["newer"] = newer; res["name"] = JStr(d, "name"); res["notes"] = notes;
            res["url"] = github ? JStr(d, "html_url") : "https://gitee.com/" + GiteeRepo + "/releases/tag/" + tag;
            res["published"] = github ? JStr(d, "published_at") : JStr(d, "created_at");
            var assets = JGet(d, "assets") as System.Collections.IList;
            if (assets != null)
                foreach (object o in assets)
                {
                    var a = o as IDictionary<string, object>;
                    if (a == null || !UpdateAssetRe.IsMatch(JStr(a, "name"))) continue;
                    long size; long.TryParse(ToInvariantString(JGet(a, "size")), out size);   // Gitee 不给大小（0 = 不知道）
                    string name = JStr(a, "name");
                    res["asset_name"] = name; res["asset_url"] = JStr(a, "browser_download_url"); res["asset_size"] = size;
                    res["digest"] = JStr(a, "digest");   // GitHub 新增的「sha256:…」，旧的发布和 Gitee 没有
                    // 另一个来源上同名附件的地址：一个下载失败时换另一个（校验码 / 大小照样核对）
                    res["alt_url"] = github ? "https://gitee.com/" + GiteeRepo + "/releases/download/" + tag + "/" + Uri.EscapeDataString(name)
                                            : "https://github.com/" + UpdateRepo + "/releases/download/" + tag + "/" + Uri.EscapeDataString(name);
                    break;
                }
            if (!(res.ContainsKey("digest") && ((string)res["digest"]).Length > 0))
            {
                var m = Sha256InNotesRe.Match(body ?? "");   // 发布说明里都写了「SHA-256：`…`」
                if (m.Success) res["digest"] = "sha256:" + m.Value.ToLowerInvariant();
            }
            return res;
        }

        private static Dictionary<string, object> CheckUpdateNow()
        {
            string current = KokomiBuild.BuildInfo.AppVersion;
            string ghErr, geErr;
            var res = FetchLatestRelease(true, current, out ghErr);
            if (res == null)
            {
                res = FetchLatestRelease(false, current, out geErr);   // 国内连不上 GitHub 时改查 Gitee
                if (res != null && res.ContainsKey("none")) { geErr = "上面没有找到发布的版本"; res = null; }   // GitHub 上明明发布过：Gitee 那边还没同步，不能说成「还没有发布过」
                if (res != null) { res["github_error"] = ghErr; LogInfo("检查更新：连不上 GitHub（" + ghErr + "），改查 Gitee"); }
                else
                {
                    string msg = "连不上 GitHub（" + ghErr + "），Gitee 也连不上（" + geErr + "）";
                    // 以前查到过结果时留着它（网页上的新版本提示不消失，「下载并安装」照样按它装），只记下这次没查成
                    lock (_updLock)
                    {
                        var prev = _updInfo;
                        if (prev != null && prev.ContainsKey("ok") && prev["ok"] is bool && (bool)prev["ok"])
                        {
                            res = new Dictionary<string, object>(prev);
                            res["check_error"] = msg; res["check_error_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                        }
                        else
                            res = new Dictionary<string, object> { { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }, { "page", UpdatePage },
                                { "ok", false }, { "error", msg } };
                        _updInfo = res;
                    }
                    LogInfo("检查更新：" + msg + (res.ContainsKey("check_error") ? "（沿用 " + res["checked_at"] + " 查到的结果）" : ""));
                    return res;
                }
            }
            lock (_updLock) { _updInfo = res; }
            string src = (res["source"] as string) == "gitee" ? "（来自 Gitee）" : "";
            if (res.ContainsKey("none")) LogInfo("检查更新：" + res["msg"] + src);
            else LogInfo("检查更新：最新 v" + res["latest"] + "，当前 v" + current + ((bool)res["newer"] ? "（有新版本）" : "") + src);
            return res;
        }

        private static Dictionary<string, object> GetUpdateStatus()
        {
            Dictionary<string, object> info;
            lock (_updLock) { info = _updInfo; }
            return new Dictionary<string, object>
            {
                { "current", KokomiBuild.BuildInfo.AppVersion }, { "auto_check", _config.auto_check_update }, { "skip_version", _config.skip_update_version ?? "" },
                { "info", info }, { "busy", _updBusy == 1 }, { "progress", _updProgress }, { "page", info != null && info.ContainsKey("page") ? info["page"] : UpdatePage }
            };
        }

        private static Dictionary<string, object> SaveUpdateSettings(Dictionary<string, object> body)
        {
            if (body.ContainsKey("auto_check")) _config.auto_check_update = GetBodyBool(body, "auto_check", true);
            if (body.ContainsKey("skip_version")) _config.skip_update_version = GetBodyStr(body, "skip_version", "").Trim();
            SaveConfig();
            return GetUpdateStatus();
        }

        /// <summary>下载新版安装包、核对，然后运行它升级本程序（安装包会关掉本程序、换新版、再启动）。</summary>
        private static Dictionary<string, object> StartUpdateInstall()
        {
            Dictionary<string, object> info;
            lock (_updLock) { info = _updInfo; }
            if (info == null || !(info.ContainsKey("newer") && info["newer"] is bool && (bool)info["newer"])) return new Dictionary<string, object> { { "error", "没有可以安装的新版本，请先检查更新。" } };
            string page = info.ContainsKey("page") ? (info["page"] as string ?? UpdatePage) : UpdatePage;
            string name = info.ContainsKey("asset_name") ? (info["asset_name"] as string ?? "") : "";
            var urls = new List<string>();
            foreach (string k in new[] { "asset_url", "alt_url" })
            {
                string u0 = info.ContainsKey(k) ? (info[k] as string ?? "") : "";
                Uri uu;
                if (u0.Length == 0 || !Uri.TryCreate(u0, UriKind.Absolute, out uu) || uu.Scheme != "https" || !IsUpdateHostAllowed(uu.Host)) continue;
                if (_updNoGithubForTest && IsGitHubHost(uu.Host)) continue;
                urls.Add(u0);
            }
            if (urls.Count == 0 || !UpdateAssetRe.IsMatch(name)) return new Dictionary<string, object> { { "error", "这个版本没有附带安装包，请到发布页手动下载。" }, { "page", page } };
            long expectSize = info.ContainsKey("asset_size") ? Convert.ToInt64(info["asset_size"]) : 0;
            string digest = info.ContainsKey("digest") ? (info["digest"] as string ?? "") : "";
            bool hasDigest = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64;
            if (!hasDigest && expectSize <= 0) return new Dictionary<string, object> { { "error", "这个版本没有校验码，没法确认下载的文件完整无误，请到发布页手动下载。" }, { "page", page } };
            if (Interlocked.CompareExchange(ref _updBusy, 1, 0) != 0) return new Dictionary<string, object> { { "error", "正在下载，请稍等。" } };
            string verText = info.ContainsKey("latest") ? " v" + info["latest"] : "";
            _updProgress = "正在下载新版" + verText + " 安装包…";
            var th = new Thread(() =>
            {
                try
                {
                    string dir = Path.Combine(Path.GetTempPath(), "KokomiUpdate");
                    Directory.CreateDirectory(dir);
                    string part = Path.Combine(dir, name + ".part"), file = Path.Combine(dir, name);
                    // 上次没装成的安装窗口还开着时，这个文件删不掉：先说清楚，不要白下载一遍
                    try { if (File.Exists(file)) File.Delete(file); }
                    catch (Exception ex) { LogWarn("删不掉上次下载的安装包：" + ex.Message); throw new IOException("上次的安装窗口还开着，请在那个窗口里点「重试」，或者关掉它再更新"); }
                    long got = 0; string fails = "";
                    for (int ui = 0; ui < urls.Count; ui++)
                    {
                        string url = urls[ui];
                        string where = IsGitHubHost(new Uri(url).Host) ? "GitHub" : "Gitee";
                        _updProgress = (ui == 0 ? "" : "上一个地址失败，") + "正在从 " + where + " 下载新版" + verText + " 安装包…";
                        try
                        {
                            got = DownloadUpdateFile(url, part, expectSize, where, ui + 1 < urls.Count);
                            if (expectSize > 0 && got != expectSize) throw new IOException("下载不完整（" + got + " / " + expectSize + " 字节）");
                            if (hasDigest)
                            {
                                string hex;
                                using (var sha = SHA256.Create()) using (var fs = File.OpenRead(part)) hex = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                                if (!string.Equals(hex, digest.Substring(7).Trim(), StringComparison.OrdinalIgnoreCase)) throw new IOException("校验码对不上，文件可能被改过，已删除");
                            }
                            fails = ""; break;
                        }
                        catch (Exception ex)
                        {
                            fails += (fails.Length > 0 ? "；" : "") + where + "：" + ex.Message;
                            LogWarn("下载新版安装包：" + where + " 失败（" + ex.Message + "）" + (ui + 1 < urls.Count ? "，换下一个地址" : ""));
                            try { if (File.Exists(part)) File.Delete(part); } catch { }
                        }
                    }
                    if (fails.Length > 0) throw new IOException(fails);
                    if (File.Exists(file)) File.Delete(file);
                    File.Move(part, file);
                    // 用 --port 指定了端口（隔离测试的副本）：安装完不自动启动，免得安装包为了腾端口去关别处的检索器。默认端口被别的软件占着、自动换了端口的照常启动
                    // 不要给安装包加 --log：带了它，没装成时窗口会直接关掉，用户看不到原因（Setup.cs 的 CloseOnError）
                    _updProgress = "下载完成，正在启动安装包（检索器会自动关闭并换成新版）…";
                    LogInfo("检查更新：已下载 " + name + "（" + got + " 字节），启动安装包升级");
                    using (var p = Process.Start(new ProcessStartInfo(file, "--dir=\"" + AppDir.TrimEnd('\\') + "\" --auto" + (_portFromArgs ? " --no-launch" : "")) { UseShellExecute = true, WorkingDirectory = dir }))
                    {
                        // 装的时候会关掉本程序。安装窗口都关了本程序还开着 = 没装成：复位，让用户能再试
                        if (p == null) { Interlocked.Exchange(ref _updBusy, 0); return; }
                        p.WaitForExit();
                        for (int i = 0; i < 10 && _running; i++) Thread.Sleep(200);
                        if (!_running) return;
                        throw new IOException(p.ExitCode == 0 ? "新版已经放好，但旧版没有自动退出。请从右下角托盘退出检索器，再重新打开" : "安装包没有装上，可以在「帮助」里再点一次「下载并安装」");
                    }
                }
                catch (Exception ex)
                {
                    _updProgress = "更新失败：" + ex.Message;
                    LogError("下载 / 运行新版安装包", ex);
                    try { foreach (string f in Directory.GetFiles(Path.Combine(Path.GetTempPath(), "KokomiUpdate"), "*.part")) File.Delete(f); } catch { }
                    Interlocked.Exchange(ref _updBusy, 0);
                }
            }) { IsBackground = true, Name = "UpdateInstall" };
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "progress", _updProgress } };
        }

        /// <summary>把一个地址下载到 part 文件，返回字节数。hasNext = 后面还有别的地址：太慢就放弃这个（最后一个不限，网速本来就慢的人也要能下完）。</summary>
        private static long DownloadUpdateFile(string url, string part, long expectSize, string where, bool hasNext)
        {
            var req = NewGitHubRequest(url, 30000);
            req.Accept = "application/octet-stream";
            long got = 0;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                string ctype = resp.ContentType ?? "";
                if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) throw new IOException("拿到的是网页而不是安装包（可能要求登录）");
                long total = resp.ContentLength > 0 ? resp.ContentLength : expectSize;
                var buf = new byte[65536];
                int n;
                var sw = Stopwatch.StartNew();
                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, n); got += n;
                    if (hasNext && sw.ElapsedMilliseconds >= 20000 && got * 1000 / sw.ElapsedMilliseconds < 20 * 1024) throw new IOException("下载太慢");
                    if (got > 300L * 1024 * 1024) throw new IOException("文件大得不正常");
                    if (total > 0) _updProgress = "正在从 " + where + " 下载新版安装包… " + (got * 100 / total) + "%";
                }
            }
            return got;
        }

        // === 安卓 App 最新安装包的地址（2026-12-25）：网页上的下载二维码直接指向它，手机扫了就开始下载 ===
        // 文件名带版本号，没有固定不变的地址，所以打开下载窗口时查一次；查到的记一小时。先查 Gitee（国内手机下得动），连不上再查 GitHub。
        // 和检查更新一样只是公开的 GET 请求，不带任何用户信息。
        private const string AndroidRepoName = "Kokomi-AI-Image-Finder-Android";
        private static readonly Regex AndroidAssetRe = new Regex(@"^Kokomi-AI-Image-Finder-Android-v(\d+(\.\d+){1,2})\.apk$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly object _apkLock = new object();
        private static Dictionary<string, object> _apkInfo;
        private static DateTime _apkAtUtc;

        private static Dictionary<string, object> GetAndroidApp()
        {
            lock (_apkLock)
                if (_apkInfo != null && (DateTime.UtcNow - _apkAtUtc).TotalMinutes < 60) return _apkInfo;
            string err = "";
            foreach (bool github in new[] { false, true })
            {
                if (github && _updNoGithubForTest) continue;
                string root = github ? "https://github.com/kokomichanchan/" + AndroidRepoName : "https://gitee.com/kokomichan/" + AndroidRepoName;
                try
                {
                    string json;
                    var req = NewGitHubRequest(github ? "https://api.github.com/repos/kokomichanchan/" + AndroidRepoName + "/releases/latest" : "https://gitee.com/api/v5/repos/kokomichan/" + AndroidRepoName + "/releases/latest", 5000);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        json = sr.ReadToEnd();
                    var assets = JGet(NewJson().DeserializeObject(json) as IDictionary<string, object>, "assets") as System.Collections.IList;
                    if (assets != null)
                        foreach (object o in assets)
                        {
                            var a = o as IDictionary<string, object>;
                            var m = a == null ? Match.Empty : AndroidAssetRe.Match(JStr(a, "name"));
                            string url = m.Success ? JStr(a, "browser_download_url") : "";
                            if (!url.StartsWith(root + "/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;   // 只认自己仓库里的安装包
                            var res = new Dictionary<string, object> { { "ok", true }, { "version", m.Groups[1].Value }, { "url", url }, { "source", github ? "github" : "gitee" } };
                            lock (_apkLock) { _apkInfo = res; _apkAtUtc = DateTime.UtcNow; }
                            return res;
                        }
                    err = "没有找到安装包";
                }
                catch (Exception ex) { err = ex.Message; }   // 连不上、返回的不是 JSON：换另一个来源
            }
            LogInfo("取安卓 App 下载地址失败：" + err);
            return new Dictionary<string, object> { { "ok", false }, { "msg", err } };   // 网页会退回到显示发布页的二维码
        }
    }
}
