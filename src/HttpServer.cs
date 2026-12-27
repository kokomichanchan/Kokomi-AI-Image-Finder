using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // === 本地 HTTP 服务 ===
        private static void AcceptLoop()
        {
            _firstLoadStarted.WaitOne(3000); // 平时只等几十毫秒；图库在断开的网络盘上时最多等 3 秒
            while (_running) { try { var c = _listener.AcceptTcpClient(); NativeMethods.DisableHandleInheritance(c.Client); ThreadPool.QueueUserWorkItem(delegate { HandleClient(c, false); }); } catch { if (!_running) break; } }
        }

        /// <param name="lan">true = 手机访问端口（LanAccess.cs）上的连接：要配对凭据、只能用白名单里的接口</param>
        /// <param name="pre">已经收下来的开头部分（手机访问端口先不占线程地收完请求再交过来，见 LanAccess.cs 的 LanReceiveStart）</param>
        private static void HandleClient(TcpClient client, bool lan, byte[] pre = null)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 10000; client.SendTimeout = 60000;
                    using (var ns = client.GetStream())
                    {
                        byte[] buf = new byte[8192];
                        var ms = new MemoryStream();
                        int headerEnd = -1;
                        if (pre != null) { ms.Write(pre, 0, pre.Length); headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length); }
                        while (headerEnd < 0 && ms.Length < 65536)
                        {
                            int n = ns.Read(buf, 0, buf.Length); if (n <= 0) break;
                            ms.Write(buf, 0, n);
                            headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                        }
                        if (headerEnd < 0) return;

                        byte[] rawAll = ms.ToArray();
                        string[] lines = Encoding.ASCII.GetString(rawAll, 0, headerEnd).Split(new string[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0) return;
                        string[] reqLine = lines[0].Split(' ');
                        if (reqLine.Length < 2) return;
                        string method = reqLine[0].ToUpperInvariant(), rawUrl = reqLine[1];

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                        }
                        // 手机访问的配对限次数按来源地址算（放在解析完请求头之后写，客户端自己带同名头也会被覆盖）
                        var remoteEp = lan ? client.Client.RemoteEndPoint as IPEndPoint : null;
                        headers["X-Kokomi-Remote-Ip"] = remoteEp != null && remoteEp.Address != null ? remoteEp.Address.ToString() : "";
                        int contentLength = 0;
                        int.TryParse(GetHeader(headers, "Content-Length"), out contentLength);

                        string path = rawUrl, query = "";
                        int qIdx = rawUrl.IndexOf('?');
                        if (qIdx >= 0) { path = rawUrl.Substring(0, qIdx); query = rawUrl.Substring(qIdx + 1); }
                        // 先做安全检查再读请求体（审查 H4）
                        bool lanAuthed = false;
                        string reject = lan ? CheckLanRequest(method, path, headers, out lanAuthed) : CheckRequestAllowed(method, path, headers);
                        if (reject != null) { SendStatus(ns, 403, reject); return; }

                        string bodyStr = "";
                        bool isDropUpload = !lan && method == "POST" && path == "/api/inspect_drop"; // 拖进网页的图片：请求体是图片本身（DropInspect.cs）
                        if (contentLength >= (isDropUpload ? MaxDropBytes : lan ? (lanAuthed ? 1024 * 1024 : LanWaitMaxBody) : 10 * 1024 * 1024)) { SendStatus(ns, 413, isDropUpload ? "图片太大（最大 200MB）" : "请求体过大"); return; }
                        if (contentLength > 0)
                        {
                            byte[] bodyBytes = new byte[contentLength];
                            int bodyStart = headerEnd + 4, already = Math.Min(contentLength, rawAll.Length - bodyStart);
                            if (already > 0) Buffer.BlockCopy(rawAll, bodyStart, bodyBytes, 0, already);
                            int got = Math.Max(0, already);
                            while (got < contentLength) { int n = ns.Read(bodyBytes, got, contentLength - got); if (n <= 0) break; got += n; }
                            if (got < contentLength) { SendStatus(ns, 400, "请求体不完整"); return; }
                            if (isDropUpload)
                            {
                                try { SendJson(ns, InspectDroppedImage(query, bodyBytes, got)); }
                                catch (Exception ex)
                                {
                                    if (IsClientDisconnect(ex)) throw;
                                    LogError("读取拖入的图片出错", ex);
                                    try { SendJson(ns, new Dictionary<string, object> { { "error", "读取这张图出错：" + ex.Message } }); } catch { }
                                }
                                return;
                            }
                            bodyStr = Encoding.UTF8.GetString(bodyBytes, 0, got);
                        }
                        if (isDropUpload) { SendJson(ns, new Dictionary<string, object> { { "error", "没有收到图片内容" } }); return; }

                        try { if (lan) RouteLanRequest(ns, method, path, query, bodyStr, headers, lanAuthed); else RouteRequest(ns, method, path, query, bodyStr); }
                        catch (Exception ex)
                        {
                            if (IsClientDisconnect(ex)) throw;
                            // 业务代码出错：记日志并回一个错误，而不是让浏览器一直等（审查 H1）
                            LogError("处理请求出错 " + method + " " + path, ex);
                            try { SendBytes(ns, 500, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", "程序内部出错：" + ex.Message } })), "Cache-Control: no-store\r\n"); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!IsClientDisconnect(ex)) LogError("处理 HTTP 请求出错", ex); // 浏览器中途断开连接属正常现象，不记
                }
            }
        }

        /// <summary>是否只是浏览器断开了连接（写回应时网络出错），而不是文件读写等业务异常。</summary>
        private static bool IsClientDisconnect(Exception ex)
        {
            if (ex is SocketException || ex is ObjectDisposedException) return true;
            var io = ex as IOException;
            return io != null && (io.InnerException is SocketException || io.InnerException is ObjectDisposedException);
        }

        private static string GetHeader(Dictionary<string, string> headers, string name)
        {
            string v; return headers.TryGetValue(name, out v) && v != null ? v : "";
        }

        // === 安全：只接受本机、本端口页面发起的请求（防恶意网页 CSRF 与 DNS 重绑定） ===
        private static string CheckRequestAllowed(string method, string path, Dictionary<string, string> headers)
        {
            string host = GetHeader(headers, "Host").ToLowerInvariant();
            if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) return "Forbidden: unexpected Host";
            string origin = GetHeader(headers, "Origin").ToLowerInvariant();
            if (origin.Length > 0 && origin != "http://127.0.0.1:" + Port && origin != "http://localhost:" + Port) return "Forbidden: cross-origin request";
            // 其他网站嵌入 <img> / 发起 fetch 时浏览器会带 Sec-Fetch-Site: cross-site；首页 "/" 允许外部链接直接打开
            if (path != "/" && GetHeader(headers, "Sec-Fetch-Site").Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return "Forbidden: cross-site request";
            // POST 必须是 application/json：跨站「简单请求」（表单 / text/plain）无法伪造此类型而不触发预检
            // 按媒体类型精确比较（以前是子串匹配，"text/plain; x=application/json" 也能通过，审查 H4）
            if (method == "POST")
            {
                string ct = GetHeader(headers, "Content-Type");
                int semi = ct.IndexOf(';');
                if (semi >= 0) ct = ct.Substring(0, semi);
                // 拖入图片上传：application/octet-stream 同样会触发跨站预检；再要求必须带本页的 Origin
                if (path == "/api/inspect_drop")
                {
                    if (!ct.Trim().Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)) return "Forbidden: image body required";
                    if (origin.Length == 0) return "Forbidden: origin required";
                }
                else if (!ct.Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)) return "Forbidden: JSON body required";
            }
            else if (method != "GET") return "Forbidden: method not allowed";
            return null;
        }

        private static int FindHeaderEnd(byte[] b, int len, int from = 0)
        {
            for (int i = Math.Max(0, from); i <= len - 4; i++) if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            return -1;
        }

        private static void RouteRequest(NetworkStream ns, string method, string path, string query, string bodyStr)
        {
            if (method == "GET")
            {
                // 禁止被其它网页嵌入（点击劫持，审查 H4）
                if (path == "/") { SendBytes(ns, 200, "text/html; charset=utf-8", GetIndexHtmlBytes(), "Cache-Control: no-store, no-cache\r\nX-Frame-Options: DENY\r\nContent-Security-Policy: frame-ancestors 'none'\r\nX-Content-Type-Options: nosniff\r\n"); return; }
                if (path == "/m") { SendBytes(ns, 200, "text/html; charset=utf-8", GetMobileHtmlBytes(), "Cache-Control: no-store, no-cache\r\nX-Frame-Options: DENY\r\nContent-Security-Policy: frame-ancestors 'none'\r\nX-Content-Type-Options: nosniff\r\n"); return; } // 手机网页（电脑上也能打开预览）
                if (path == "/api/m/info") { SendJson(ns, GetMobileInfo()); return; }
                if (path == "/api/lan/status") { SendJson(ns, GetLanStatus()); return; }
                if (path == "/api/lan/ask_wait") { SendJson(ns, LanAskWait(ParseQueryInt(query, "seq", -1))); return; } // 网页等手机来请求配对（长轮询，LanPairAsk.cs） // 手机访问（LanAccess.cs）：只有本机端口能用
                if (path == "/api/old_files") { SendJson(ns, OldFilesInfo()); return; } // 旧版留下的数据文件（DbUpgrade.cs）
                if (path == "/api/autostart") { SendJson(ns, AutoStartStatus(null)); return; } // 开机自动启动（AutoStart.cs）
                if (path == "/api/move_undo_info") { SendJson(ns, GetMoveUndoInfo()); return; }
                if (path == "/api/sync_health") { SendJson(ns, GetSyncHealth()); return; }
                if (path == "/api/tiefsee_icon") { byte[] tico = GetTiefseeIconPng(); if (tico == null) { SendStatus(ns, 404, "Not Found"); return; } SendBytes(ns, 200, "image/png", tico, "Cache-Control: max-age=86400\r\n"); return; }
                if (path == "/favicon.ico")
                {
                    byte[] ico = GetAppIconBytes();
                    if (ico == null) { SendStatus(ns, 404, "Not Found"); return; }
                    SendBytes(ns, 200, "image/x-icon", ico, "Cache-Control: no-cache\r\n");
                    return;
                }
                if (path == "/api/config")
                {
                    List<QqFavorite> favSnap;
                    lock (_stateLock) { favSnap = _config.fav_qqs != null ? new List<QqFavorite>(_config.fav_qqs) : new List<QqFavorite>(); }
                    SendJson(ns, new Dictionary<string, object>
                    {
                        { "run_id", RunId }, { "pid", Process.GetCurrentProcess().Id }, { "version", AppVersionText }, { "build", KokomiBuild.BuildInfo.BuiltAt }, { "app_dir", AppDir }, { "handle_noinherit", _listenerNoInherit }, { "tiefsee_exe", _config.tiefsee_exe ?? "" }, { "use_tiefsee", _config.use_tiefsee },
                        { "page_size", ClampPageSize(_config.page_size) }, { "grid_cols", ClampGridCols(_config.grid_cols) },
                        { "last_folder", _config.last_folder ?? "" }, { "qq_map_path", _config.qq_map_path ?? "" },
                        { "qce_export_dir", _config.qce_export_dir ?? DefaultQceExportsDir }, { "qce_launcher_path", _config.qce_launcher_path ?? "" }, { "qce_dir", _config.qce_dir ?? "" },
                        { "auto_sync_qce", _config.auto_sync_qce }, { "auto_watch_images", _config.auto_watch_images },
                        { "fast_alpha_only", _config.fast_alpha_only }, { "dedupe_ori_thumb", _config.dedupe_ori_thumb },
                        { "fav_qqs", favSnap }, { "fav_counts", GetFavCounts() },
                        { "thumb_cache_limit_mb", _config.thumb_cache_limit_mb },
                        { "folder_favs", FolderFavsSnapshot() }, { "first_run", IsFirstRun() }, { "seen_tips", _config.seen_tips ?? new List<string>() }
                    });
                    return;
                }
                if (path == "/api/thumb_cache") { SendJson(ns, GetThumbCacheInfo()); return; }
                if (path == "/api/month_folders") { SendJson(ns, GetMonthFolders()); return; }
                if (path == "/api/qq_detect") { SendJson(ns, DetectQqData()); return; }
                if (path == "/api/update_status") { SendJson(ns, GetUpdateStatus()); return; }
                if (path == "/api/tiefsee_detect") { SendJson(ns, DetectTiefseeForUi(ParseQueryInt(query, "quick", 0) == 1)); return; }
                if (path == "/api/tiefsee_env") { SendJson(ns, TiefseeEnvForUi()); return; }
                if (path == "/api/qce/find") { SendJson(ns, FindQceForUi()); return; }
                if (path == "/api/qce/status") { SendJson(ns, GetQceStatus()); return; }
                if (path == "/api/qce/qr")
                {
                    byte[] qrPng = TryReadQceQrPng();
                    if (qrPng == null) { SendStatus(ns, 404, "Not Found"); return; }
                    SendBytes(ns, 200, "image/png", qrPng, "Cache-Control: no-store\r\n");
                    return;
                }
                if (path == "/api/qce/groups") { SendJson(ns, GetQceGroupsForUi()); return; }
                if (path == "/api/image_sources") { SendJson(ns, GetImageSources(GetRecordById(ParseQueryInt(query, "id", -1)))); return; }
                if (path == "/api/export_meta_png")
                {
                    var rec = GetRecordById(ParseQueryInt(query, "id", -1));
                    string fileName, error;
                    byte[] png = BuildMetadataPng(rec != null ? MetaOf(rec) : null, out fileName, out error); // 自己没有参数、有带参数的同一张图：导出那份
                    if (png == null) { SendStatus(ns, 404, error ?? "导出失败"); return; }
                    SendBytes(ns, 200, "image/png", png, "Cache-Control: no-store\r\nContent-Disposition: " + BuildAttachmentDisposition(fileName) + "\r\n");
                    return;
                }
                if (path == "/api/facets") { SendJson(ns, GetFacets(GetQueryParam(query, "source"))); return; }
                if (path == "/api/star_scopes") { SendJson(ns, GetStarScopes()); return; } // 星标按钮旁的下拉：各图库的星标张数
                if (path == "/api/thumb")
                {
                    var rec = GetRecordById(ParseQueryInt(query, "id", -1));
                    if (rec == null || !File.Exists(rec.path)) { SendStatus(ns, 404, "Not Found"); return; }
                    if (IsTomatoRecord(rec)) // 小番茄混淆图：显示还原后的样子
                    {
                        string tmime; byte[] tth = GetTomatoThumb(rec, out tmime);
                        if (tth != null) { SendBytes(ns, 200, tmime, tth, "Cache-Control: private, max-age=86400\r\n"); return; }
                    }
                    byte[] th = GetOrCreateThumb(rec, true);
                    if (th != null) { SendBytes(ns, 200, "image/jpeg", th, "Cache-Control: private, max-age=86400\r\n"); return; }
                    if (TooBigToDecode(rec.path)) { SendStatus(ns, 404, "Too Large"); return; } // 没有缩略图，点开仍能看原图
                    if (DiskBadSkip(rec.path)) { SendStatus(ns, 404, "Unreadable"); return; } // 在硬盘坏点上：翻页时不反复读，点开大图才真的再读一次
                    byte[] orig = ReadAllBytesShared(rec.path); // 小图 / 无法解码时直接回退原图
                    SendBytes(ns, 200, DetectImageMime(orig, rec.path), orig, "Cache-Control: private, max-age=600\r\n");
                    return;
                }
                if (path == "/api/prompt_detail")
                {
                    var rec = GetRecordById(ParseQueryInt(query, "id", -1));
                    if (rec == null) { SendJson(ns, new Dictionary<string, object> { { "error", "记录不存在，请刷新后重试" } }); return; }
                    var twin = TwinOf(rec); // 自己没有参数、有带参数的同一张图：显示那份的参数，并写明是哪一份
                    var src = twin ?? rec;
                    var detail = BuildPromptDetail(src);
                    detail["id"] = rec.id;
                    detail["raw"] = src.prompt ?? "";
                    if (twin != null) { detail["borrowed"] = new Dictionary<string, object> { { "name", twin.name }, { "path", twin.path }, { "size", twin.size }, { "lib", TwinLibOf(SameOf(rec)) } }; }
                    if (rec.origin_tag != "drop") { try { detail["same_prompt"] = SamePromptEntries(rec).Count; } catch (Exception ex) { LogWarn("数同提示词的图失败：" + ex.Message); } }
                    try { detail["tok"] = BuildTokenCounts(src, detail); } catch (Exception ex) { LogWarn("计算提示词 token 数失败：" + ex.Message); } // 列表接口不再带完整提示词（审查 P6），复制全文 / 原始文本从这里取
                    SendJson(ns, detail);
                    return;
                }
                if (path == "/api/comfy_workflow")
                {
                    var rec = GetRecordById(ParseQueryInt(query, "id", -1));
                    string fileName = null;
                    byte[] json = rec != null ? ExportComfyWorkflow(MetaOf(rec), out fileName) : null;
                    if (json == null) { SendStatus(ns, 404, "该图片没有可导出的 ComfyUI 工作流"); return; }
                    SendBytes(ns, 200, "application/json; charset=utf-8", json, "Cache-Control: no-store\r\nContent-Disposition: " + BuildAttachmentDisposition(fileName) + "\r\n");
                    return;
                }
                if (path == "/api/scan_status")
                {
                    Dictionary<string, object> payload;
                    List<ImageRecord> recsNow, recsAll; Dictionary<string, int> statsNow; int dataVer, watchVer;
                    lock (_stateLock)
                    {
                        recsNow = _scanning ? null : _records; recsAll = _records; statsNow = _stats; dataVer = _dataVersion; watchVer = _watchVersion;
                        payload = new Dictionary<string, object>
                        {
                            { "scanning", _scanning }, { "total", _total }, { "done", _done },
                            { "deduped", _dedupedCount }, { "version", _dataVersion }, { "scan_gen", _scanGen }, { "sync_notice", _lastSyncNotice }, { "notice_seq", _syncNoticeSeq }, { "libs_version", _libsVersion }, { "upgrade_note", _upgradeNote },
                            // 前端据此判断后台是否已有该目录的数据（有则打开网页时不重扫），并同步复选框
                            { "folder", _currentFolder ?? "" }, { "recursive", _currentRecursive }, { "stealth", _currentStealth },
                            { "fast_alpha", _currentFastAlpha }, { "dedupe", _currentDedupe },
                            { "scan_error", _scanError ?? "" },
                            { "qq_library", _isQqLibrary },   // 不是 QQ 缓存图库时网页隐藏 QQ 专属功能
                            // 监控造成的变化：前端据此显示「有 N 张新图」提示条，而不是直接重排页面
                            { "watch_version", _watchVersion }, { "watch_added", _watchAddedTotal },
                            { "recheck_running", _rcRunning }, { "recheck_done", _rcDone }, { "recheck_total", _rcTotal }, { "recheck_found", _rcFound }, // 后台重查「无数据」的图（MetaRecheck.cs）
                            { "trash_count", _trashCount }, { "trash_version", _trashVersion },   // 来源下拉「回收站 (N)」
                            { "tomato_version", _tomatoVersion },   // 后台新认出了小番茄混淆图：网页刷新这一页的缩略图和标注
                            { "sim_done", _simDone }, { "sim_total", _simTotal }, { "sim_running", _simRunning }, { "sim_enabled", _config.sim_index },
                            { "sim_all_done", _simAllDone }, { "sim_all_total", _simAllTotal },
                            // 同一张图（SameImage.cs）：分组有变化时 same_version 加 1，网页刷新列表和张数
                            { "same_version", _sameVersion }, { "same_running", _sameRunning }, { "same_done", _sameDone }, { "same_total", _sameTotal },
                            // 动图识别进度：来源下拉「动图」的张数；网页正在看动图时 anim_version 变了就刷新
                            { "anim_count", _animCount }, { "anim_done", _animDone }, { "anim_total", _animTotal }, { "anim_running", _animRunning }, { "anim_version", _animVersion },
                            // 过滤图：规则 / 例外 / 参数变了 ph_version 就变，网页据此刷新计数和「过滤图」列表
                            { "ph_version", _phVer + _prmStatVer }, { "ph_filter", _config.ph_filter }, { "ph_params_done", _prmDone }, { "ph_params_total", _prmTotal }, { "ph_params_running", _prmRunning },
                            { "gen_version", _genVer }, // NAI 生成方式（图生图 / 重绘 / 参考 / Vibe）：后台又读出了一批
                            // 后台换了新版本（部署 / 升级后）：旧网页据此提示刷新
                            { "run_id", RunId }, { "build", KokomiBuild.BuildInfo.BuiltAt }, { "app_version", AppVersionText }
                        };
                    }
                    payload["stats"] = StatsWithPh(statsNow, recsAll, dataVer, watchVer);
                    if (recsNow != null) payload["tomato_count"] = TomatoCountIn(recsNow); // 来源下拉「混淆图 (N)」：当前图库里认出的混淆图张数（扫描中不给，网页保留上次的）
                    payload["data_warnings"] = GetDataWarnings();
                    payload["fav_counts"] = GetFavCounts();
                    SendJson(ns, payload);
                    return;
                }
                if (path == "/api/img")
                {
                    var rec = GetRecordById(ParseQueryInt(query, "id", -1));
                    if (ParseQueryInt(query, "par", 0) == 1) rec = TakeOutOf(rec); // 拖出去 / 下载 / 手机上分享：给带参数的那一份（只认 par=1：旧版手机 App 不知道会带参数，照旧给它自己那份）
                    if (rec == null || !File.Exists(rec.path)) { SendStatus(ns, 404, "Not Found"); return; }
                    byte[] imgBytes = null; string imgMime = null, imgName = null;
                    if (ParseQueryInt(query, "raw", 0) != 1 && IsTomatoRecord(rec)) // 小番茄混淆图：预览 / 大图 / 拖出都给还原后的 PNG（raw=1 = 原文件）
                    {
                        imgBytes = GetTomatoRestoredPng(rec);
                        if (imgBytes != null) { imgMime = "image/png"; imgName = TomatoRestoredName(rec); }
                    }
                    if (imgBytes == null) { imgBytes = ReadAllBytesShared(rec.path); imgMime = DetectImageMime(imgBytes, rec.path); imgName = DragFileName(rec, imgMime); }
                    // 带上原文件名：浏览器拖出 / 另存这张图时用它（dl=1 = 拖到资源管理器时由浏览器下载）
                    string disp = BuildContentDisposition(ParseQueryInt(query, "dl", 0) == 1 ? "attachment" : "inline", imgName);
                    SendBytes(ns, 200, imgMime, imgBytes, "Cache-Control: private, max-age=600\r\nContent-Disposition: " + disp + "\r\n");
                    return;
                }
                if (path == "/api/ph_rules" && method == "GET") { SendJson(ns, GetPhRulesPayload(ParseQueryInt(query, "quick", 0) == 1)); return; }   // 过滤图规则（PlaceholderFilter.cs）
                if (path == "/api/drag_info") { SendJson(ns, GetDragInfo(TakeOutOf(GetRecordById(ParseQueryInt(query, "id", -1))))); return; }
                if (path == "/api/drop_related") { SendJson(ns, DropRelated(GetRecordById(ParseQueryInt(query, "id", -1)), ParseQueryInt(query, "t", 90), ParseQueryInt(query, "rot", 1) == 1, ParseQueryInt(query, "flip", 1) == 1)); return; } // 拖进来的图：图库里和它有关的
                if (path == "/api/img_dims") { SendJson(ns, GetImageDims(GetRecordById(ParseQueryInt(query, "id", -1)))); return; }   // 分辨率（右栏 / 大图信息栏）
                SendStatus(ns, 404, "Not Found");
                return;
            }

            if (method == "POST")
            {
                var body = ParseJsonBody(bodyStr);
                // 按图片编号改东西的接口：请求里带了 run_id、又不是这次运行的，说明编号已经失效（重启后编号会变），不改，免得改到别的图上。
                // 没带的（旧版手机 App）照旧处理
                if (path == "/api/star" || path == "/api/tomato_mark" || path == "/api/ph_exception")
                {
                    string rid = GetBodyStr(body, "run_id", "");
                    if (rid.Length > 0 && rid != RunId) { SendJson(ns, new Dictionary<string, object> { { "error", "电脑上的检索器重新启动过，图片编号变了，这次没有改动。刷新列表后再试。" }, { "run_changed", true } }); return; }
                }
                // 只有电脑网页在用的几个也要查：勾选的图、列表里的图都是按编号说的，重启后同一个编号是另一张图，不查就会移走别的图。
                // 批量复制 / 移动、数张数、翻看连没带 run_id 的也不做：那是升级前就开着、一直没刷新的旧网页
                bool batch = path == "/api/batch_export" || path == "/api/count" || path == "/api/open_filtered_tiefsee";
                if (batch || path == "/api/open_tiefsee" || path == "/api/reveal" || path == "/api/copy_image" || path == "/api/copy_tomato" || path == "/api/takoma_import" || path == "/api/drop_untomato")
                {
                    string rid = GetBodyStr(body, "run_id", "");
                    if (rid != RunId && (batch || rid.Length > 0)) { SendJson(ns, new Dictionary<string, object> { { "error", "检索器重新启动过，这个网页里的图片编号已经失效，这次什么都没有做。请刷新网页后重新选择。" }, { "run_changed", true } }); return; }
                    // 写了 ids 却没有一个能用的编号：不能当成「没写 = 全部筛选结果」，不然会把整个图库移走
                    if (batch && JGet(body, "ids") != null && GetBodyIntList(body, "ids").Count == 0) { SendJson(ns, new Dictionary<string, object> { { "error", "没有收到要处理的图片，这次什么都没有做。" } }); return; }
                }
                if (path == "/api/pick_folder")
                {
                    // no_save：首次引导里选的文件夹先只填进路径框，点了「扫描 / 刷新」才记为上次的图库
                    string p = PickPathOnUiThread("folder", GetBodyStr(body, "initial_dir", ""), GetBodyStr(body, "title", ""));
                    if (!string.IsNullOrEmpty(p) && !GetBodyBool(body, "no_save", false)) { _config.last_folder = p; SaveConfig(); }
                    SendJson(ns, new Dictionary<string, object> { { "path", p } });
                    return;
                }
                if (path == "/api/m/switch") { SendJson(ns, SwitchLibraryFromMobile(GetBodyStr(body, "path", ""))); return; }
                if (path == "/api/autostart") { SendJson(ns, AutoStartStatus(SetAutoStart(GetBodyBool(body, "enabled", false)))); return; }
                if (path == "/api/tip_seen")   // 「新功能」介绍弹过了：记下来不再弹
                {
                    string key = GetBodyStr(body, "key", "").Trim();
                    if (key.Length > 0 && key.Length <= 40)
                        lock (_stateLock)
                        {
                            var list = new List<string>(_config.seen_tips ?? new List<string>());
                            if (!list.Contains(key)) { list.Add(key); _config.seen_tips = list; }
                        }
                    SaveConfig();
                    SendJson(ns, new Dictionary<string, object> { { "ok", true } });
                    return;
                }
                if (path == "/api/lan/config") { SendJson(ns, SetLanEnabled(GetBodyBool(body, "enabled", false))); return; }
                if (path == "/api/lan/pairing") { SendJson(ns, NewLanPairing()); return; }
                if (path == "/api/lan/remove") { SendJson(ns, RemoveLanDevice(GetBodyStr(body, "id", ""), GetBodyBool(body, "all", false))); return; }
                if (path == "/api/android_app") { SendJson(ns, GetAndroidApp()); return; }
                if (path == "/api/update_check") { CheckUpdateNow(); SendJson(ns, GetUpdateStatus()); return; }
                if (path == "/api/update_install") { SendJson(ns, StartUpdateInstall()); return; }
                if (path == "/api/update_settings") { SendJson(ns, SaveUpdateSettings(body)); return; }
                if (path == "/api/ph_rules") { SendJson(ns, SavePhRules(body)); return; }
                if (path == "/api/ph_preview") { SendJson(ns, PreviewPhRule(body)); return; }
                if (path == "/api/ph_exception") { SendJson(ns, SetPhException(body)); return; }
                if (path == "/api/ph_switch") { SendJson(ns, SavePhRules(new Dictionary<string, object> { { "filter_on", GetBodyBool(body, "on", false) } })); return; } // 只开关过滤（手机用，改不了规则）
                if (path == "/api/ph_reset") { SendJson(ns, ResetPhRules()); return; }
                if (path == "/api/tiefsee_store") { SendJson(ns, OpenTiefseeStorePage()); return; }
                if (path == "/api/tiefsee_set") { SendJson(ns, SetTiefseePath(GetBodyStr(body, "path", ""))); return; }
                if (path == "/api/qq_pick_root")
                {
                    string initial = GetBodyStr(body, "initial_dir", "");
                    if (!Directory.Exists(initial)) initial = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                    string p = PickPathOnUiThread("qq_root", initial, "");
                    if (string.IsNullOrEmpty(p)) { SendJson(ns, new Dictionary<string, object> { { "path", "" } }); return; }
                    string root = NormalizeQqRoot(p);
                    if (root == null) { SendJson(ns, new Dictionary<string, object> { { "path", p }, { "error", "这个文件夹里没找到 QQ 的聊天图片。要选的是 QQ 的数据文件夹（名字通常叫「Tencent Files」，里面有以 QQ 号命名的文件夹）。" } }); return; }
                    SendJson(ns, new Dictionary<string, object> { { "path", p }, { "root", root }, { "accounts", DescribeQqAccounts(root) } });
                    return;
                }
                if (path == "/api/qq_months")
                {
                    string pic = GetBodyStr(body, "pic", "").Trim();
                    if (pic.StartsWith("\\\\") || pic.StartsWith("//") || !Path.IsPathRooted(pic)) { SendJson(ns, new Dictionary<string, object> { { "error", "路径不对：" + pic } }); return; }
                    SendJson(ns, DescribeQqMonths(pic));
                    return;
                }
                if (path == "/api/merge_other") { SendJson(ns, OpenMergeFromPage()); return; } // 「选项」→「从另一份检索器合并」（DbMerge.cs）
                if (path == "/api/old_files/clean") { SendJson(ns, CleanOldFiles()); return; } // 「选项」→「清理旧数据文件」（DbUpgrade.cs）
                if (path == "/api/folder_favs/add") { SendJson(ns, AddFolderFav(GetBodyStr(body, "path", ""))); return; }
                if (path == "/api/folder_favs") { SendJson(ns, SaveFolderFavs(JGet(body, "folder_favs"))); return; }
                if (path == "/api/library_delete_preview") { SendJson(ns, PreviewLibraryDelete(GetBodyStr(body, "path", ""))); return; }
                if (path == "/api/library_delete") { SendJson(ns, DeleteLibrary(GetBodyStr(body, "path", ""))); return; }
                if (path == "/api/pick_tiefsee") { string p = PickPathOnUiThread("exe", "", ""); if (!string.IsNullOrEmpty(p)) { _config.tiefsee_exe = p; SaveConfig(); } SendJson(ns, new Dictionary<string, object> { { "path", p } }); return; }
                if (path == "/api/pick_qqmap") { string p = PickPathOnUiThread("json", "", ""); if (!string.IsNullOrEmpty(p)) { string bad = CheckPickedQqMap(p); if (bad != null) { SendJson(ns, new Dictionary<string, object> { { "error", bad } }); return; } _config.qq_map_path = p; SaveConfig(); } SendJson(ns, new Dictionary<string, object> { { "path", p } }); return; }
                if (path == "/api/pick_qce_dir") { string p = PickPathOnUiThread("qce_dir", _config.qce_export_dir, ""); if (!string.IsNullOrEmpty(p)) { _config.qce_export_dir = p; SaveConfig(); } SendJson(ns, new Dictionary<string, object> { { "path", p } }); return; }
                if (path == "/api/pick_qce_launcher") { string p = PickPathOnUiThread("qce_launcher", "", ""); if (!string.IsNullOrEmpty(p)) { _config.qce_launcher_path = p; SaveConfig(); } SendJson(ns, new Dictionary<string, object> { { "path", p } }); return; }
                if (path == "/api/open_qce") { SendJson(ns, OpenQceWebOrLauncher(true)); return; }
                if (path == "/api/qce/pick_dir")
                {
                    string p = PickPathOnUiThread("qce_root", Directory.Exists(_config.qce_dir ?? "") ? _config.qce_dir : "", "");
                    var info = DetectQce(p);
                    SendJson(ns, new Dictionary<string, object> { { "path", p ?? "" }, { "edition", info.Edition }, { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion } });
                    return;
                }
                if (path == "/api/qce/pick_export_dir") { string p = PickPathOnUiThread("qce_dir", _config.qce_export_dir, ""); SendJson(ns, new Dictionary<string, object> { { "path", p ?? "" } }); return; }
                if (path == "/api/qce/detect") { var info = DetectQce(GetBodyStr(body, "dir", "")); SendJson(ns, new Dictionary<string, object> { { "exists", info.Exists }, { "edition", info.Edition }, { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts } }); return; }
                if (path == "/api/qce/config")
                {
                    // QCE 目录只接受本机路径：网络路径会让检测 / 启动去访问别的电脑（审查 H4）
                    string qd = GetBodyStr(body, "qce_dir", "");
                    if (qd.StartsWith("\\\\") || qd.StartsWith("//")) { SendJson(ns, new Dictionary<string, object> { { "error", "QCE 目录需要是本机上的文件夹，不支持网络路径。" } }); return; }
                    SendJson(ns, SaveQceSettings(body));
                    return;
                }
                if ((path == "/api/qce/start" || path == "/api/qce/stop" || path == "/api/qce/update") && !QceAutoControlOn)
                {
                    SendJson(ns, new Dictionary<string, object> { { "error", "「自动开关 QCE / 一键更新」是实验功能，现在是关着的：它会结束并重新打开 QQ，从 QQ 里打开的程序可能被一起关掉。需要的话在「QCE 设置」里打开。\n不打开也能用：自己运行 QCE，在 QCE 网页里导出聊天记录，检索器会自动导入。" } });
                    return;
                }
                if (path == "/api/qce/open_dir")
                {
                    var qi = DetectQce(_config.qce_dir);
                    if (qi.Edition == "unknown") { SendJson(ns, new Dictionary<string, object> { { "error", "还没有设置 QCE 所在文件夹" } }); return; }
                    SendJson(ns, OpenFolderInExplorer(qi.Dir));
                    return;
                }
                if (path == "/api/qce/start") { SendJson(ns, StartQce(GetBodyBool(body, "close_qq", false), GetBodyBool(body, "keep_qq", false))); return; }
                if (path == "/api/qce/stop") { SendJson(ns, StopQce(GetBodyBool(body, "reopen_qq", true))); return; }
                if (path == "/api/qce/update")
                {
                    var groups = new List<string>();
                    var arr = JGet(body, "groups") as System.Collections.IList;
                    if (arr != null) foreach (object o in arr) { string g = ToInvariantString(o); if (PureQqRe.IsMatch(g)) groups.Add(g); }
                    SendJson(ns, StartQceUpdate(GetBodyBool(body, "close_qq", false), GetBodyBool(body, "keep_qq", false), groups));
                    return;
                }
                if (path == "/api/qce/cancel") { SendJson(ns, CancelQceUpdate()); return; }
                if (path == "/api/sync_qce_now") { SendJson(ns, SyncQceExportDir(true)); return; }
                if (path == "/api/save_favs")
                {
                    // 内容坏了不能当成「一个都不收藏」，不然收藏会被清空；用户自己删光时发的是空列表
                    if (!(JGet(body, "fav_qqs") is System.Collections.IList)) { SendJson(ns, new Dictionary<string, object> { { "error", "没有收到收藏列表" } }); return; }
                    var nextFavs = new List<QqFavorite>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    object rawListObj;
                    if (body.TryGetValue("fav_qqs", out rawListObj))
                    {
                        var arr = rawListObj as IEnumerable;
                        if (arr != null && !(rawListObj is string))
                            foreach (object item in arr)
                            {
                                var d = item as IDictionary<string, object>;
                                if (d == null) continue;
                                string q = (d.ContainsKey("qq") && d["qq"] != null) ? d["qq"].ToString().Trim() : "";
                                string note = (d.ContainsKey("note") && d["note"] != null) ? d["note"].ToString().Trim() : "";
                                if (string.IsNullOrEmpty(q) || !seen.Add(q)) continue;
                                if (note.Length > 40) note = note.Substring(0, 40);
                                nextFavs.Add(new QqFavorite { qq = q, note = note });
                            }
                    }
                    lock (_stateLock) { _config.fav_qqs = nextFavs; }
                    SaveConfig();
                    SendJson(ns, new Dictionary<string, object> { { "ok", true }, { "fav_qqs", nextFavs }, { "fav_counts", GetFavCounts() } });
                    return;
                }
                if (path == "/api/set_options")
                {
                    if (body.ContainsKey("use_tiefsee")) _config.use_tiefsee = GetBodyBool(body, "use_tiefsee", true);
                    if (body.ContainsKey("page_size")) _config.page_size = ClampPageSize(GetBodyInt(body, "page_size", 100));
                    if (body.ContainsKey("grid_cols")) _config.grid_cols = ClampGridCols(GetBodyInt(body, "grid_cols", 0));
                    if (body.ContainsKey("auto_sync_qce")) _config.auto_sync_qce = GetBodyBool(body, "auto_sync_qce", true);
                    if (body.ContainsKey("auto_watch_images")) { _config.auto_watch_images = GetBodyBool(body, "auto_watch_images", true); UpdateImageWatcher(_currentFolder, _currentRecursive, _config.auto_watch_images); }
                    if (body.ContainsKey("fast_alpha_only")) _config.fast_alpha_only = GetBodyBool(body, "fast_alpha_only", true);
                    if (body.ContainsKey("dedupe_ori_thumb")) _config.dedupe_ori_thumb = GetBodyBool(body, "dedupe_ori_thumb", true);
                    if (body.ContainsKey("thumb_cache_limit_mb")) { _config.thumb_cache_limit_mb = Math.Max(0, GetBodyInt(body, "thumb_cache_limit_mb", 2048)); MaybeTrimThumbCache(); }
                    if (body.ContainsKey("sim_index")) { _config.sim_index = GetBodyBool(body, "sim_index", true); if (_config.sim_index) ScheduleSimIndex(2000); else CancelSimIndex(); }
                    SaveConfig();
                    SendJson(ns, new Dictionary<string, object> { { "ok", true } });
                    return;
                }
                if (path == "/api/import_qq_export") { SendJson(ns, ImportQqExportFiles()); return; }
                if (path == "/api/thumb_cache_clear") { SendJson(ns, ClearThumbCache()); return; }
                if (path == "/api/star") { SendJson(ns, SetStars(GetBodyIntList(body, "ids"), GetBodyBool(body, "starred", true))); return; }
                if (path == "/api/copy_image" || path == "/api/copy_tomato")
                {
                    var crec = GetRecordById(GetBodyInt(body, "id", -1));
                    bool strip = path == "/api/copy_image" && GetBodyBool(body, "strip", false); // 复制图片（去掉参数）（CopyStrip.cs）
                    if (path == "/api/copy_image") crec = TakeOutOf(crec); // 有带参数的同一张图：复制那一份
                    if (crec != null && IsTomatoRecord(crec))
                    {
                        // 本身就是混淆图：复制图片 = 复制还原后的图；复制混淆图 = 把还原后的图重新混淆成 PNG
                        // （不再直接复制原文件：显示的这份可能被 QQ 缩小过，别人拿到也还原不了）
                        string rf = WriteTomatoRestoredFile(crec);
                        if (rf != null)
                        {
                            var rrec = new ImageRecord { id = crec.id, path = rf, name = path == "/api/copy_tomato" ? crec.name : Path.GetFileName(rf) };
                            SendJson(ns, path == "/api/copy_tomato" ? CopyTomatoToClipboard(rrec) : strip ? CopyStrippedToClipboard(rrec) : CopyImageToClipboard(rrec));
                            return;
                        }
                    }
                    SendJson(ns, path == "/api/copy_tomato" ? CopyTomatoToClipboard(crec) : strip ? CopyStrippedToClipboard(crec) : CopyImageToClipboard(crec));
                    return;
                }
                if (path == "/api/takoma_focus") { SendJson(ns, FocusTakoma()); return; } // 左上角 Takoma 图标：已开着就切过去，没开再新开
                if (path == "/api/takoma_import") { SendJson(ns, ImportToTakoma(TakeOutOf(GetRecordById(GetBodyInt(body, "id", -1))))); return; } // 复制图片 → 切到 Takoma → 替用户按 Ctrl+V
                if (path == "/api/tomato_flags") { SendJson(ns, GetTomatoFlags(GetBodyIntList(body, "ids"))); return; }
                if (path == "/api/tomato_mark") { SendJson(ns, MarkTomato(GetRecordById(GetBodyInt(body, "id", -1)), GetBodyBool(body, "tomato", false))); return; }
                if (path == "/api/drop_untomato") { SendJson(ns, ForceUntomatoDrop(GetRecordById(GetBodyInt(body, "id", -1)))); return; } // 拖入的图手动解混淆
                if (path == "/api/scan")
                {
                    string folder = CleanFolderPath(GetBodyStr(body, "folder", ""));
                    if (folder.Length == 0) { SendJson(ns, new Dictionary<string, object> { { "error", "请填写完整的路径，例如 D:\\图片" } }); return; }
                    if (!Directory.Exists(folder)) { SendJson(ns, new Dictionary<string, object> { { "error", "目录不存在" } }); return; }
                    if (IsLibraryBeingDeleted(folder)) { SendJson(ns, new Dictionary<string, object> { { "error", "这个图库正在删除，等删除完成再打开。" } }); return; }
                    bool fastAlpha = GetBodyBool(body, "fast_alpha", _config.fast_alpha_only), dedupe = GetBodyBool(body, "dedupe", _config.dedupe_ori_thumb);
                    bool recursive = GetBodyBool(body, "recursive", true), stealth = GetBodyBool(body, "stealth", true);
                    _config.last_folder = folder; _config.fast_alpha_only = fastAlpha; _config.dedupe_ori_thumb = dedupe;
                    _config.last_recursive = recursive; _config.last_stealth = stealth;
                    SaveConfig();
                    StartScan(folder, recursive, stealth, fastAlpha, dedupe);
                    AutoAddLibrary(folder, GetBodyStr(body, "kind", "")); // 扫描过的图库自动加入「已有图库」（v2.4）；kind = 引导里选的「QQ 聊天图片 / 图片文件夹」
                    SendJson(ns, new Dictionary<string, object> { { "ok", true }, { "folder", folder }, { "folder_favs", FolderFavsSnapshot() } });   // folder = 整理后的写法，网页记这个
                    return;
                }
                if (path == "/api/query") { SendJson(ns, QueryRecords(ParseFilterSpec(body), GetBodyInt(body, "page", 1), GetBodyInt(body, "page_size", _config.page_size), GetBodyStr(body, "jump_date", "").Trim(), GetBodyInt(body, "jump_id", -1))); return; }
                if (path == "/api/open_tiefsee")
                {
                    var rec = GetRecordById(GetBodyInt(body, "id", -1));
                    if (rec == null || !File.Exists(rec.path)) { SendJson(ns, new Dictionary<string, object> { { "error", "未找到该图片文件，请点刷新重新同步" } }); return; }
                    if (NeedInstallTiefsee(body)) { SendJson(ns, new Dictionary<string, object> { { "need_tiefsee", true } }); return; }
                    string viewPath = rec.path;
                    if (IsTomatoRecord(rec)) { try { viewPath = WriteTomatoRestoredFile(rec) ?? rec.path; } catch { } } // 混淆图：打开还原后的图
                    try { bool used = LaunchViewer(viewPath, GetBodyBool(body, "use_tiefsee", _config.use_tiefsee)); SendJson(ns, new Dictionary<string, object> { { "ok", true }, { "used_tiefsee", used }, { "tiefsee_exe", _config.tiefsee_exe ?? "" } }); }
                    catch (Exception ex) { SendJson(ns, new Dictionary<string, object> { { "error", "打开失败: " + ex.Message } }); }
                    return;
                }
                if (path == "/api/open_filtered_tiefsee")
                {
                    if (NeedInstallTiefsee(body)) { SendJson(ns, new Dictionary<string, object> { { "need_tiefsee", true } }); return; }
                    var vspec = ParseFilterSpec(body); var vids = GetBodyIntList(body, "ids");
                    var targets = ResolveTargetRecords(vspec, vids);
                    // 网格里叠起来的相同的图，翻看时也只看最上面那张（展开着的照常全部看）
                    if (vspec.stack && vids.Count == 0 && vspec.similar_to <= 0 && vspec.same_image_to <= 0 && vspec.ph_rule == null && !string.Equals(vspec.source, "trash", StringComparison.OrdinalIgnoreCase)) { Dictionary<ImageRecord, StackInfo> vi; Dictionary<int, ImageRecord> vh; targets = StackRecords(targets, vspec.open_stacks, out vi, out vh); }
                    SendJson(ns, OpenFilteredInViewer(targets, GetBodyInt(body, "selected_id", -1), GetBodyStr(body, "selected_path", ""), GetBodyInt(body, "fallback_id", -1), GetBodyBool(body, "use_tiefsee", _config.use_tiefsee)));
                    return;
                }
                if (path == "/api/batch_export")
                {
                    var ids = GetBodyIntList(body, "ids");
                    var xl = ResolveTargetRecords(ParseFilterSpec(body), ids);
                    if (GetBodyBool(body, "same_one", false) && GetBodyStr(body, "mode", "copy") != "move") xl = OnePerSame(xl); // 相同的图只复制一份
                    SendJson(ns, BatchExportMatched(GetBodyStr(body, "mode", "copy"), xl, ids.Count > 0, GetBodyStr(body, "target_dir", "").Trim(), GetBodyInt(body, "expected_count", -1), GetBodyStr(body, "expected_sig", "")));
                    return;
                }
                // 批量复制 / 移动先选目标文件夹，前端再弹确认框（写清张数、条件、目标），确认后带着 target_dir 与 expected_count 执行
                if (path == "/api/pick_export_dir")
                {
                    string title = GetBodyStr(body, "title", "选择目标文件夹");
                    string p = PickPathOnUiThread("export_folder", "", title.Length > 80 ? title.Substring(0, 80) : title);
                    SendJson(ns, new Dictionary<string, object> { { "path", p ?? "" } });
                    return;
                }
                if (path == "/api/undo_move") { SendJson(ns, UndoLastMove()); return; }
                // 删除图片 = 放进临时回收站（ImageTrash.cs），1 天后才彻底删除；期间可以还原
                if (path == "/api/delete_images") { SendJson(ns, MoveToTrash(body)); return; }
                if (path == "/api/trash/restore") { SendJson(ns, RestoreTrash(body)); return; }
                if (path == "/api/trash/purge") { SendJson(ns, PurgeTrashNow(body)); return; }
                if (path == "/api/count")
                {
                    var ids = GetBodyIntList(body, "ids");
                    var cl = ResolveTargetRecords(ParseFilterSpec(body), ids); var co = OnePerSame(cl);
                    SendJson(ns, new Dictionary<string, object> { { "count", cl.Count }, { "count_one", co.Count }, { "sig", RecordsSig(cl) }, { "sig_one", RecordsSig(co) } }); // count_one：相同的图只算一份；sig：是哪几张的校验值
                    return;
                }
                if (path == "/api/open_folder") { string dir = GetBodyStr(body, "dir", ""); SendJson(ns, OpenFolderInExplorer(dir)); return; }
                if (path == "/api/reveal") { var rec = GetRecordById(GetBodyInt(body, "id", -1)); SendJson(ns, RevealInExplorer(rec == null ? "" : rec.path)); return; }
                if (path == "/api/shutdown") { SendJson(ns, new Dictionary<string, object> { { "ok", true } }); ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(120); ShutdownApp(); }); return; }
            }
            SendStatus(ns, 404, "Not Found");
        }

        private static Dictionary<string, object> ParseJsonBody(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return new Dictionary<string, object>();
            try { var d = NewJson().DeserializeObject(s) as Dictionary<string, object>; return d ?? new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); }
        }
        private static string GetBodyStr(Dictionary<string, object> d, string k, string def) { object v; return (d.TryGetValue(k, out v) && v != null) ? v.ToString() : def; }
        private static bool GetBodyBool(Dictionary<string, object> d, string k, bool def) { object v; if (!d.TryGetValue(k, out v) || v == null) return def; if (v is bool) return (bool)v; bool b; return bool.TryParse(v.ToString(), out b) ? b : def; }
        private static int GetBodyInt(Dictionary<string, object> d, string k, int def) { object v; if (!d.TryGetValue(k, out v) || v == null) return def; int n; return int.TryParse(v.ToString(), out n) ? n : def; }
        private static int ParseQueryInt(string query, string key, int def)
        {
            if (string.IsNullOrEmpty(query)) return def;
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == key) { int n; if (int.TryParse(Uri.UnescapeDataString(part.Substring(eq + 1)), out n)) return n; }
            }
            return def;
        }
        private static void SendJson(NetworkStream ns, object obj) { SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(obj)), "Cache-Control: no-store\r\n"); }
        private static void SendStatus(NetworkStream ns, int code, string msg) { SendBytes(ns, code, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(msg), null); }
        private static void SendBytes(NetworkStream ns, int code, string contentType, byte[] data, string extraHeaders)
        {
            string reason = code == 200 ? "OK" : code == 302 ? "Found" : code == 401 ? "Unauthorized" : code == 403 ? "Forbidden" : code == 404 ? "Not Found" : "Error";
            string header = "HTTP/1.1 " + code + " " + reason + "\r\n" + "Content-Type: " + contentType + "\r\nContent-Length: " + data.Length + "\r\nConnection: close\r\n" + (extraHeaders ?? "") + "\r\n";
            byte[] hBytes = Encoding.ASCII.GetBytes(header);
            ns.Write(hBytes, 0, hBytes.Length);
            if (data.Length > 0) ns.Write(data, 0, data.Length);
        }

        // === Web 前端（web/index.html） ===
        // 正常使用编译时嵌入 exe 的版本（程序与页面版本始终一致）；
        // 以 --dev 启动时优先读 exe 同目录 web\index.html，改前端后刷新网页即可，无需重编译。
        private const string IndexResourceName = "TiefseeFilterApp.web.index.html";
        private static byte[] _embeddedIndexHtml;

        private static byte[] GetIndexHtmlBytes()
        {
            if (_devMode)
            {
                string diskPath = Path.Combine(AppDir, "web", "index.html");
                try { if (File.Exists(diskPath)) return InjectAppVersion(File.ReadAllBytes(diskPath)); } catch { }
            }
            if (_embeddedIndexHtml == null)
            {
                try
                {
                    using (var s = typeof(Program).Assembly.GetManifestResourceStream(IndexResourceName))
                    using (var ms = new MemoryStream())
                    {
                        if (s != null) s.CopyTo(ms);
                        _embeddedIndexHtml = InjectAppVersion(ms.ToArray());
                    }
                }
                catch { _embeddedIndexHtml = new byte[0]; }
            }
            if (_embeddedIndexHtml.Length == 0)
                return Encoding.UTF8.GetBytes("<!DOCTYPE html><meta charset='utf-8'><p>前端资源缺失：请确认 web\\index.html 存在，或重新运行「一键部署更新.bat」。</p>");
            return _embeddedIndexHtml;
        }

        /// <summary>页面里的占位符 __APP_VERSION__（标签页标题等）替换成对外版本号，如 v1.0。</summary>
        private static byte[] InjectAppVersion(byte[] html)
        {
            if (html == null || html.Length == 0) return html;
            string s = Encoding.UTF8.GetString(html);
            if (s.IndexOf("__APP_VERSION__", StringComparison.Ordinal) < 0) return html;
            return Encoding.UTF8.GetBytes(s.Replace("__APP_VERSION__", AppVersionText));
        }
    }
}
