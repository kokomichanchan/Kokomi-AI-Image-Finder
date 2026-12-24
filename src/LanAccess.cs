using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 手机访问：让同一个 Wi-Fi 里的手机用浏览器看电脑上的图库（只能看图、搜索、看参数、打星标、切换已有图库）。
    /// · 默认关；打开后另开一个端口（lan_port，默认 18800）监听所有网卡，原来只给本机用的 18742 不变。
    /// · 这个端口上的每个请求都要带配对凭据（Cookie kk_lan），否则只能打开配对页。配对：电脑网页上「手机访问」显示二维码（一次性长密钥）
    ///   和 6 位配对码（10 分钟有效，输错 5 次锁 1 分钟），成功后发一个长期凭据给手机，电脑只存它的 SHA-256。
    /// · 只认用 IP 地址打开的请求（挡住 DNS 重绑定），跨站请求和别的来源一律拒绝；能用的接口是白名单（LanGetPaths / LanPostPaths），
    ///   删图、移动、开关 QCE、选文件夹、关闭程序等一概不行。
    /// </summary>
    internal static partial class Program
    {
        private static TcpListener _lanListener;
        private static readonly object _lanLock = new object();
        private static string _lanError = "";
        private static string _lanCode = "", _lanKey = "";
        private static DateTime _lanCodeUntil = DateTime.MinValue, _lanLockUntil = DateTime.MinValue;
        private static int _lanFails, _lanPairSeq;
        private static string _lanLastPairName = "";
        private static bool _lanLoopbackForTest;   // --lan-loopback：手机访问端口只监听 127.0.0.1（测试用）
        private const int LanCodeMinutes = 10, LanMaxDevices = 20;
        private const string LanCookieName = "kk_lan";
        private const string MobileResourceName = "TiefseeFilterApp.web.mobile.html";
        private static byte[] _embeddedMobileHtml;

        private static readonly Regex LanHostRe = new Regex(@"^(\d{1,3}(\.\d{1,3}){3}|\[[0-9a-f:.]+\]):\d{1,5}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> LanGetPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/api/m/info", "/api/facets", "/api/thumb", "/api/img", "/api/prompt_detail", "/api/image_sources", "/api/img_dims", "/api/scan_status", "/api/star_scopes", "/favicon.ico"
        };
        // 手机上也能：打星标、切换图库、解混淆 /「不是混淆图」、删除（进回收站）/ 还原 / 彻底删除、过滤总开关 /「不是占位图」——和电脑网页一样的规则（删除要再点一次确认、run_id 要对得上）；改过滤规则只能在电脑上
        private static readonly HashSet<string> LanPostPaths = new HashSet<string>(StringComparer.Ordinal) { "/api/query", "/api/star", "/api/m/switch", "/api/tomato_flags", "/api/tomato_mark", "/api/delete_images", "/api/trash/restore", "/api/trash/purge", "/api/ph_switch", "/api/ph_exception" };

        /// <summary>这台电脑的固定编号（换了 IP 也不变；App 靠它找回电脑）。第一次用到时生成并存进配置。</summary>
        private static string LanPcId
        {
            get
            {
                if (string.IsNullOrEmpty(_config.lan_pc_id)) { _config.lan_pc_id = Guid.NewGuid().ToString("N"); SaveConfig(); }
                return _config.lan_pc_id;
            }
        }

        private static int LanPort { get { int p = _config.lan_port; return p >= 1024 && p <= 65535 && p != Port ? p : 18800; } }

        private static void StartLanAccessIfEnabled()
        {
            if (_config.lan_enabled) StartLanListener();
        }

        private static bool StartLanListener()
        {
            lock (_lanLock)
            {
                if (_lanListener != null) return true;
                int port = LanPort;
                TcpListener l = null;
                try
                {
                    l = new TcpListener(_lanLoopbackForTest ? IPAddress.Loopback : IPAddress.Any, port);
                    l.Start();
                    NativeMethods.DisableHandleInheritance(l.Server);
                    _lanListener = l; _lanError = "";
                    var t = new Thread(() => LanAcceptLoop(l)) { IsBackground = true, Name = "LanAccept" };
                    t.Start();
                    LogInfo("手机访问：开始监听端口 " + port);
                    return true;
                }
                catch (Exception ex)
                {
                    try { if (l != null) l.Stop(); } catch { }
                    var se = ex as SocketException;
                    _lanError = se != null && se.SocketErrorCode == SocketError.AddressAlreadyInUse ? "端口 " + port + " 被别的程序占用了" : ex.Message;
                    LogWarn("手机访问：监听端口 " + port + " 失败：" + ex.Message);
                    return false;
                }
            }
        }

        private static void StopLanListener()
        {
            lock (_lanLock)
            {
                _lanCode = ""; _lanKey = ""; _lanCodeUntil = DateTime.MinValue;
                if (_lanListener == null) return;
                try { _lanListener.Stop(); } catch { }
                _lanListener = null;
                LogInfo("手机访问：已关闭");
            }
            LanWaitClear();
        }

        private static void LanAcceptLoop(TcpListener l)
        {
            _firstLoadStarted.WaitOne(3000); // 同 AcceptLoop
            while (_running)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); }
                catch
                {
                    bool stopped; lock (_lanLock) { stopped = _lanListener != l; }
                    if (!_running || stopped) break;
                    Thread.Sleep(200); continue;
                }
                NativeMethods.DisableHandleInheritance(c.Client);
                LanReceiveStart(c);
            }
        }

        // === 还没把请求发完的连接（2026-12-23） ===
        // 以前一连上就占一个线程池线程等它发请求，局域网里谁连上来不说话，电脑版自己的网页也跟着变慢。
        // 现在收请求这一段用异步接收，不占线程，收完整了才交给线程池处理；一直不发完的按时间断开，同一个地址占得太多时断开它最早的那些
        // （不是拒绝新来的：正常的请求一连上就发完，不会排在这里）。
        private sealed class LanConn { public TcpClient client; public string ip; public DateTime at; public byte[] buf = new byte[4096]; public int len, need; }
        private static readonly LinkedList<LanConn> _lanWaiting = new LinkedList<LanConn>();
        private static Timer _lanWaitTimer;
        private static DateTime _lanWaitLogAt = DateTime.MinValue;
        private const int LanWaitPerIp = 100, LanWaitTotal = 400, LanWaitMaxBody = 65536;
        private const double LanWaitFirstSeconds = 10, LanWaitAllSeconds = 20;   // 一个字节都不发 / 没发完，最多等多久

        private static void LanReceiveStart(TcpClient c)
        {
            string ip = "";
            try { var ep = c.Client.RemoteEndPoint as IPEndPoint; if (ep != null) ip = ep.Address.ToString(); } catch { }
            var w = new LanConn { client = c, ip = ip, at = DateTime.UtcNow };
            LanConn kick = null;
            lock (_lanWaiting)
            {
                if (_lanWaiting.Count >= LanWaitPerIp)
                {
                    var by = _lanWaiting.GroupBy(x => x.ip).OrderByDescending(g => g.Count()).First();
                    int same = _lanWaiting.Count(x => x.ip == ip);
                    if (same >= LanWaitPerIp) kick = _lanWaiting.First(x => x.ip == ip);
                    else if (_lanWaiting.Count >= LanWaitTotal) kick = by.First();
                    if (kick != null) _lanWaiting.Remove(kick);
                }
                _lanWaiting.AddLast(w);
                if (_lanWaitTimer == null) _lanWaitTimer = new Timer(delegate { LanWaitSweep(); }, null, 1000, 1000);
            }
            if (kick != null)
            {
                if ((DateTime.UtcNow - _lanWaitLogAt).TotalMinutes > 10) { _lanWaitLogAt = DateTime.UtcNow; LogWarn("手机访问：" + kick.ip + " 连上来很多次却不发请求，已经断开最早的那些"); }
                try { kick.client.Close(); } catch { }
            }
            LanReceiveNext(w);
        }

        private static bool LanWaitRemove(LanConn w) { lock (_lanWaiting) return _lanWaiting.Remove(w); }
        private static void LanWaitDrop(LanConn w) { LanWaitRemove(w); try { w.client.Close(); } catch { } }

        private static void LanReceiveNext(LanConn w)
        {
            try { w.client.Client.BeginReceive(w.buf, w.len, w.buf.Length - w.len, SocketFlags.None, LanReceived, w); }
            catch { LanWaitDrop(w); }   // 已经被断开了
        }

        private static void LanReceived(IAsyncResult ar)
        {
            var w = (LanConn)ar.AsyncState;
            try
            {
                int n = w.client.Client.EndReceive(ar);
                if (n <= 0) { LanWaitDrop(w); return; }
                int from = w.len - 3;
                w.len += n;
                if (w.need == 0)
                {
                    int he = FindHeaderEnd(w.buf, w.len, from);
                    if (he >= 0)
                    {
                        int body = 0;
                        foreach (string line in Encoding.ASCII.GetString(w.buf, 0, he).Split('\n'))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line.Substring(15).Trim(), out body);
                        w.need = he + 4 + (body > 0 && body < LanWaitMaxBody ? body : 0);   // 特别大的请求体不在这里收：先交过去检查有没有配对，再决定收不收
                    }
                    else if (w.len >= 65536) { LanWaitDrop(w); return; }
                }
                if (w.need > 0 && w.len >= w.need)
                {
                    if (!LanWaitRemove(w)) return;   // 刚好被断开了
                    var pre = new byte[w.len];
                    Buffer.BlockCopy(w.buf, 0, pre, 0, w.len);
                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(w.client, true, pre); });
                    return;
                }
                if (w.len == w.buf.Length) Array.Resize(ref w.buf, Math.Max(w.buf.Length * 2, Math.Min(w.need, 200000)));
                LanReceiveNext(w);
            }
            catch { LanWaitDrop(w); }   // 对方断开 / 被我们断开
        }

        private static void LanWaitSweep()
        {
            try
            {
                var old = new List<LanConn>();
                lock (_lanWaiting)
                {
                    DateTime now = DateTime.UtcNow;
                    foreach (var w in _lanWaiting) { double s = (now - w.at).TotalSeconds; if (s > LanWaitAllSeconds || (w.len == 0 && s > LanWaitFirstSeconds)) old.Add(w); }
                    foreach (var w in old) _lanWaiting.Remove(w);
                    if (_lanWaiting.Count == 0 && _lanWaitTimer != null) { _lanWaitTimer.Dispose(); _lanWaitTimer = null; }   // 没有在等的就不用一直查
                }
                foreach (var w in old) try { w.client.Close(); } catch { }
            }
            catch { }
        }

        private static void LanWaitClear()
        {
            List<LanConn> all;
            lock (_lanWaiting) { all = _lanWaiting.ToList(); _lanWaiting.Clear(); }
            foreach (var w in all) try { w.client.Close(); } catch { }
        }

        // === 请求检查（手机访问端口上的每个请求都走这里，代替 CheckRequestAllowed） ===
        private static string CheckLanRequest(string method, string path, Dictionary<string, string> headers, out bool authed)
        {
            authed = false;
            if (method != "GET" && method != "POST") return "Forbidden: method not allowed";
            string host = GetHeader(headers, "Host").ToLowerInvariant();
            if (!LanHostRe.IsMatch(host)) return "Forbidden: please open by IP address";
            string origin = GetHeader(headers, "Origin").ToLowerInvariant();
            if (origin.Length > 0 && origin != "http://" + host) return "Forbidden: cross-origin request";
            bool page = method == "GET" && (path == "/" || path == "/m" || path == "/pair");
            if (!page && GetHeader(headers, "Sec-Fetch-Site").Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return "Forbidden: cross-site request";
            if (method == "POST")
            {
                string ct = GetHeader(headers, "Content-Type");
                int semi = ct.IndexOf(';');
                if (semi >= 0) ct = ct.Substring(0, semi);
                if (!ct.Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)) return "Forbidden: JSON body required";
            }
            authed = LanAuthOk(GetHeader(headers, "Cookie"));
            return null;
        }

        private static void RouteLanRequest(NetworkStream ns, string method, string path, string query, string bodyStr, Dictionary<string, string> headers, bool authed)
        {
            const string lanHeaders = "Cache-Control: no-store\r\nX-Frame-Options: DENY\r\nContent-Security-Policy: frame-ancestors 'none'\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n";
            if (method == "GET" && path == "/pair")
            {
                string k = LanQueryStr(query, "k");
                if (k.Length > 0 && LanKeyOk(k, GetHeader(headers, "X-Kokomi-Remote-Ip")))
                {
                    string token = LanIssueDevice(GetHeader(headers, "User-Agent"));
                    SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /\r\n" + LanSetCookie(token) + lanHeaders);
                    return;
                }
                if (authed) { SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /\r\n" + lanHeaders); return; }
                SendBytes(ns, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(LanPairPage(k.Length > 0)), lanHeaders);
                return;
            }
            // 手机 App 在同一个 Wi-Fi 里找电脑：不用配对就能问，只回答「我是扣扣米原图检索器」和电脑名
            if (method == "GET" && path == "/api/lan/hello")
            {
                var hello = new Dictionary<string, object> { { "app", "kokomi" }, { "name", Environment.MachineName }, { "version", AppVersionText }, { "pc_id", LanPcId } };
                // App 找换了地址的电脑时，先让电脑证明自己是配对过的那台再交出凭据：App 发随机数 nonce 和设备标识 dev = SHA256("id:" + 凭据指纹)，
                // 电脑用存着的凭据指纹（凭据的 SHA-256）对随机数签名。冒充的电脑没有指纹算不出来，App 也不用把凭据发出去
                string nonce = LanQueryStr(query, "nonce"), devKey = LanQueryStr(query, "dev");
                if (nonce.Length >= 16 && nonce.Length <= 128 && devKey.Length == 64)
                {
                    LanDevice hit = null;
                    lock (_lanLock)
                        if (_config.lan_devices != null)
                            foreach (var d in _config.lan_devices) if (d != null && !string.IsNullOrEmpty(d.hash) && Sha256Hex("id:" + d.hash) == devKey) { hit = d; break; }
                    if (hit != null) hello["proof"] = HmacSha256Hex(hit.hash, "kokomi-hello:" + nonce);
                }
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(hello)), lanHeaders);
                return;
            }
            // 手机 App 在「连接电脑」里点了这台电脑：在电脑上弹出配对码窗口（LanPairPopup.cs）。不用配对就能问，回答里没有配对码
            if (method == "POST" && path == "/api/lan/pair_ask")
            {
                var ask = LanPairAsk(GetHeader(headers, "User-Agent"), GetHeader(headers, "X-Kokomi-Remote-Ip"));
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(ask)), lanHeaders);
                return;
            }
            if (method == "POST" && path == "/api/lan/pair")
            {
                string err;
                var pb = ParseJsonBody(bodyStr);
                string token = LanTryCode(GetBodyStr(pb, "code", ""), GetHeader(headers, "User-Agent"), GetHeader(headers, "X-Kokomi-Remote-Ip"), out err);
                if (token == null) { SendJson(ns, new Dictionary<string, object> { { "error", err } }); return; }
                // 手机 App 自己保存凭据（它不用浏览器的 Cookie），要的时候放在回答里；网页配对只给 Cookie
                var okBody = new Dictionary<string, object> { { "ok", true }, { "name", Environment.MachineName }, { "pc_id", LanPcId } };
                if (GetBodyBool(pb, "want_token", false)) okBody["token"] = token;
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(okBody)), LanSetCookie(token) + lanHeaders);
                return;
            }
            if (!authed)
            {
                if (method == "GET" && (path == "/" || path == "/m")) { SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /pair\r\n" + lanHeaders); return; }
                if (method == "GET" && path == "/favicon.ico") { RouteRequest(ns, method, path, query, bodyStr); return; }
                SendBytes(ns, 401, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", "这台手机还没有和电脑配对，或者配对已经被删除了：请在电脑上打开「手机访问」重新配对。" }, { "need_pair", true } })), lanHeaders);
                return;
            }
            if (method == "GET" && (path == "/" || path == "/m")) { SendBytes(ns, 200, "text/html; charset=utf-8", GetMobileHtmlBytes(), lanHeaders); return; }
            if ((method == "GET" && LanGetPaths.Contains(path)) || (method == "POST" && LanPostPaths.Contains(path)))
            {
                RouteRequest(ns, method, path, query, bodyStr);
                return;
            }
            SendBytes(ns, 403, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", "手机上不能用这个功能，请在电脑上操作。" } })), lanHeaders);
        }

        private static string LanSetCookie(string token)
        {
            // Lax：扫码后从相机 / 扫码 App 跳进浏览器（跨站的顶层打开）也能带上；跨站的 POST、图片、脚本请求都不带
            return "Set-Cookie: " + LanCookieName + "=" + token + "; Path=/; Max-Age=31536000; HttpOnly; SameSite=Lax\r\n";
        }

        private static string LanQueryStr(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return "";
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == key) { try { return Uri.UnescapeDataString(part.Substring(eq + 1)); } catch { return ""; } }
            }
            return "";
        }

        // === 配对 ===
        private static bool LanAuthOk(string cookieHeader)
        {
            string tok = "";
            foreach (string part in (cookieHeader ?? "").Split(';'))
            {
                string p = part.Trim();
                if (p.StartsWith(LanCookieName + "=", StringComparison.Ordinal)) { tok = p.Substring(LanCookieName.Length + 1); break; }
            }
            if (tok.Length < 20) return false;
            string h = Sha256Hex(tok);
            LanDevice hit = null; bool save = false;
            lock (_stateLock)
            {
                if (_config.lan_devices != null)
                    foreach (var d in _config.lan_devices) if (d != null && d.hash == h) { hit = d; break; }
                long now = NowUnixMs();
                if (hit != null && now - hit.last > 600000) { hit.last = now; save = true; }
            }
            if (save) ThreadPool.QueueUserWorkItem(delegate { try { SaveConfig(); } catch { } });
            return hit != null;
        }

        // 输错次数按来源地址算：同一个地址输错 5 次锁 1 分钟（以前是全局锁，局域网里别人一直乱输，你自己也配不上）；
        // 同一个配对码一共输错 30 次就作废（防止换很多地址来猜），电脑上「换一个」就有新的
        private static readonly Dictionary<string, int> _lanIpFails = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, DateTime> _lanIpLock = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        // 调用时持有 _lanLock；返回 true = 这次输错以后被锁了
        private static bool LanNoteFailLocked(string ip)
        {
            ip = ip ?? "";
            if (++_lanFails >= 30) { _lanCodeUntil = DateTime.UtcNow; }   // 这个码作废
            int n; _lanIpFails.TryGetValue(ip, out n); n++;
            if (n >= 5) { _lanIpFails.Remove(ip); _lanIpLock[ip] = DateTime.UtcNow.AddMinutes(1); return true; }
            _lanIpFails[ip] = n;
            if (_lanIpFails.Count > 500) _lanIpFails.Clear();
            return false;
        }
        private static bool LanIpLockedLocked(string ip)
        {
            DateTime until;
            if (_lanIpLock.TryGetValue(ip ?? "", out until)) { if (DateTime.UtcNow < until) return true; _lanIpLock.Remove(ip ?? ""); }
            return false;
        }

        private static bool LanKeyOk(string k, string ip)
        {
            lock (_lanLock)
            {
                if (_lanKey.Length == 0 || DateTime.UtcNow > _lanCodeUntil || LanIpLockedLocked(ip)) return false;
                if (FixedTimeEquals(k, _lanKey)) { NewLanPairingLocked(_lanCodeUntil); return true; }   // 用过的当场作废、换一组新的，见 LanTryCode
                LanNoteFailLocked(ip);
                return false;
            }
        }

        private static string LanTryCode(string code, string ua, string ip, out string err)
        {
            err = null;
            code = new string((code ?? "").Where(char.IsDigit).ToArray());
            lock (_lanLock)
            {
                if (_lanListener == null) { err = "电脑上的「手机访问」已经关了"; return null; }
                if (LanIpLockedLocked(ip)) { err = "输错太多次了，请 1 分钟后再试"; return null; }
                if (_lanCode.Length == 0 || DateTime.UtcNow > _lanCodeUntil) { err = _lanFails >= 30 ? "这个配对码输错太多次，已经作废：请在电脑上「手机访问」里换一个配对码" : "配对码已经过期：请在电脑上打开「手机访问」，用新的配对码"; return null; }
                if (!FixedTimeEquals(code, _lanCode))
                {
                    err = LanNoteFailLocked(ip) ? "配对码不对，已经输错 5 次，请 1 分钟后再试" : "配对码不对";
                    return null;
                }
                _lanIpFails.Remove(ip ?? "");
                NewLanPairingLocked(_lanCodeUntil);   // 在同一个锁里就换新码：以前等存完配置才作废，同一瞬间用同一个码发来的几个请求都能配上
            }
            return LanIssueDevice(ua);
        }

        /// <summary>发一个新凭据给刚配对的手机。用过的配对码 / 二维码在核对时就已经作废并换了新的（LanKeyOk / LanTryCode）。</summary>
        private static string LanIssueDevice(string ua)
        {
            string token = RandomToken(32);
            long now = NowUnixMs();
            var dev = new LanDevice { id = RandomToken(6), hash = Sha256Hex(token), name = DeviceNameFromUa(ua), created = now, last = now };
            lock (_stateLock)
            {
                // 换一份新列表再赋值（保存配置时会遍历旧列表）
                var list = new List<LanDevice>(_config.lan_devices ?? new List<LanDevice>());
                list.Add(dev);
                while (list.Count > LanMaxDevices) list.Remove(list.OrderBy(d => d.last).First());
                _config.lan_devices = list;
            }
            SaveConfig();
            lock (_lanLock)
            {
                _lanPairSeq++; _lanLastPairName = dev.name;
            }
            LogInfo("手机访问：新配对了一台设备（" + dev.name + "）");
            return token;
        }

        private static void NewLanPairingLocked(DateTime until)
        {
            var b = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            _lanCode = (BitConverter.ToUInt32(b, 0) % 1000000).ToString("D6");
            _lanKey = RandomToken(18);
            _lanCodeUntil = until;
            _lanFails = 0;
        }

        private static string DeviceNameFromUa(string ua)
        {
            ua = ua ?? "";
            if (ua.StartsWith("KokomiViewer/", StringComparison.Ordinal))
            {
                var am = Regex.Match(ua, @"\(Android [\d.]+; ([^)]+)\)");
                return "扣扣米 App" + (am.Success ? " · " + am.Groups[1].Value.Trim() : "");
            }
            string os = "";
            var m = Regex.Match(ua, @"Android [\d.]+;\s*([^;)]+?)(\s+Build/|\))");
            if (m.Success) os = m.Groups[1].Value.Trim();
            if (os.Length == 0 || os == "K") os = ua.IndexOf("Android", StringComparison.Ordinal) >= 0 ? "安卓手机" : ua.IndexOf("iPhone", StringComparison.Ordinal) >= 0 ? "iPhone" : ua.IndexOf("iPad", StringComparison.Ordinal) >= 0 ? "iPad" : "手机";
            string browser = ua.Contains("MiuiBrowser") || ua.Contains("XiaoMi/MiuiBrowser") ? "小米浏览器" : ua.Contains("EdgA/") || ua.Contains("Edg/") ? "Edge" : ua.Contains("MQQBrowser") ? "QQ浏览器" : ua.Contains("UCBrowser") ? "UC浏览器" : ua.Contains("HuaweiBrowser") ? "华为浏览器" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("CriOS/") || ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Safari/") ? "Safari" : "浏览器";
            string name = os + " · " + browser;
            return name.Length > 60 ? name.Substring(0, 60) : name;
        }

        private static string RandomToken(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string HmacSha256Hex(string key, string data)
        {
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(key)))
            {
                var sb = new StringBuilder(64);
                foreach (byte x in h.ComputeHash(Encoding.UTF8.GetBytes(data))) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        private static string Sha256Hex(string s)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                var sb = new StringBuilder(64);
                foreach (byte x in h) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>本机在局域网里的 IPv4 地址：有网关的（正在用的 Wi-Fi / 网线）排前，虚拟网卡（VMware / Hyper-V / WSL 等）排后。</summary>
        private static List<string> GetLanIPv4s()
        {
            var list = new List<KeyValuePair<int, string>>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); } catch { continue; }
                    bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    bool virt = desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("hyper-v") || desc.Contains("vethernet") || desc.Contains("wsl") || desc.Contains("docker") || desc.Contains("virtual") || desc.Contains("tap-") || desc.Contains("vpn") || desc.Contains("zerotier") || desc.Contains("tailscale");
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                        bool priv = ip.StartsWith("192.168.") || ip.StartsWith("10.") || Regex.IsMatch(ip, @"^172\.(1[6-9]|2\d|3[01])\.");
                        int rank = (gw ? 0 : 4) + (virt ? 2 : 0) + (priv ? 0 : 1);
                        list.Add(new KeyValuePair<int, string>(rank, ip));
                    }
                }
            }
            catch (Exception ex) { LogWarn("读取本机 IP 地址失败：" + ex.Message); }
            return list.OrderBy(kv => kv.Key).Select(kv => kv.Value).Distinct().ToList();
        }

        // === 电脑网页用的管理接口（只在本机端口上能用） ===
        private static Dictionary<string, object> GetLanStatus()
        {
            bool listening; string code, key, err; int left, seq; string lastName;
            lock (_lanLock)
            {
                listening = _lanListener != null; err = _lanError;
                bool active = listening && _lanCode.Length > 0 && DateTime.UtcNow < _lanCodeUntil;
                code = active ? _lanCode : ""; key = active ? _lanKey : "";
                left = active ? (int)Math.Ceiling((_lanCodeUntil - DateTime.UtcNow).TotalSeconds) : 0;
                seq = _lanPairSeq; lastName = _lanLastPairName;
            }
            int port = LanPort;
            var ips = listening ? GetLanIPv4s() : new List<string>();
            var devices = new List<object>();
            lock (_stateLock)
            {
                if (_config.lan_devices != null)
                    foreach (var d in _config.lan_devices.OrderByDescending(x => x.last))
                        devices.Add(new Dictionary<string, object> { { "id", d.id }, { "name", d.name }, { "created", d.created }, { "last", d.last } });
            }
            return new Dictionary<string, object>
            {
                { "enabled", _config.lan_enabled }, { "listening", listening }, { "error", err ?? "" }, { "port", port },
                { "urls", ips.Select(ip => "http://" + ip + ":" + port + "/").ToList() },
                { "pair_urls", key.Length > 0 ? ips.Select(ip => "http://" + ip + ":" + port + "/pair?k=" + key).ToList() : new List<string>() },
                { "code", code }, { "code_left", left }, { "pair_seq", seq }, { "last_pair_name", lastName }, { "ask", LanAskInfo() },
                { "devices", devices }
            };
        }

        private static Dictionary<string, object> SetLanEnabled(bool on)
        {
            _config.lan_enabled = on;
            SaveConfig();
            if (on) { if (StartLanListener()) lock (_lanLock) NewLanPairingLocked(DateTime.UtcNow.AddMinutes(LanCodeMinutes)); }
            else StopLanListener();
            return GetLanStatus();
        }

        private static Dictionary<string, object> NewLanPairing()
        {
            lock (_lanLock) { if (_lanListener != null) NewLanPairingLocked(DateTime.UtcNow.AddMinutes(LanCodeMinutes)); }
            return GetLanStatus();
        }

        private static Dictionary<string, object> RemoveLanDevice(string id, bool all)
        {
            string removed = "";
            lock (_stateLock)
            {
                var list = new List<LanDevice>(_config.lan_devices ?? new List<LanDevice>());
                int before = list.Count;
                if (all) list.Clear(); else list.RemoveAll(d => d != null && d.id == id);
                removed = (before - list.Count).ToString();
                _config.lan_devices = list;
            }
            SaveConfig();
            LogInfo("手机访问：删除了 " + removed + " 台已配对的设备");
            return GetLanStatus();
        }

        // === 手机网页（web/mobile.html）和它用的两个接口（本机端口和手机访问端口都能用） ===
        private static byte[] GetMobileHtmlBytes()
        {
            if (_devMode)
            {
                string diskPath = Path.Combine(AppDir, "web", "mobile.html");
                try { if (File.Exists(diskPath)) return InjectAppVersion(File.ReadAllBytes(diskPath)); } catch { }
            }
            if (_embeddedMobileHtml == null)
            {
                try
                {
                    using (var s = typeof(Program).Assembly.GetManifestResourceStream(MobileResourceName))
                    using (var ms = new MemoryStream())
                    {
                        if (s != null) s.CopyTo(ms);
                        _embeddedMobileHtml = InjectAppVersion(ms.ToArray());
                    }
                }
                catch { _embeddedMobileHtml = new byte[0]; }
            }
            if (_embeddedMobileHtml.Length == 0) return Encoding.UTF8.GetBytes("<!DOCTYPE html><meta charset='utf-8'><p>手机网页资源缺失，请重新部署。</p>");
            return _embeddedMobileHtml;
        }

        private static Dictionary<string, object> GetMobileInfo()
        {
            string cur; bool qq;
            lock (_stateLock) { cur = _currentFolder ?? ""; qq = _isQqLibrary; }
            var libs = new List<object>();
            string curName = cur.Length > 0 ? Path.GetFileName(cur.TrimEnd('\\', '/')) : "";
            foreach (var f in FolderFavsSnapshot())
            {
                bool isCur = string.Equals((f.path ?? "").TrimEnd('\\', '/'), cur.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                if (isCur && !string.IsNullOrEmpty(f.name)) curName = f.name;
                libs.Add(new Dictionary<string, object> { { "path", f.path ?? "" }, { "name", f.name ?? "" }, { "kind", f.kind ?? "folder" }, { "current", isCur } });
            }
            return new Dictionary<string, object>
            {
                { "app", "pc" }, { "version", AppVersionText }, { "run_id", RunId },
                { "library", new Dictionary<string, object> { { "path", cur }, { "name", curName } } },
                { "libraries", libs }, { "qq_library", qq }, { "can_switch", true }
            };
        }

        /// <summary>手机上切换图库：只能切到「已有图库」里的，和电脑网页点「已有图库」一样（包含子目录、其它扫描选项沿用上次）。</summary>
        private static Dictionary<string, object> SwitchLibraryFromMobile(string path)
        {
            path = (path ?? "").Trim();
            bool known = FolderFavsSnapshot().Any(f => string.Equals((f.path ?? "").TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (!known) return new Dictionary<string, object> { { "error", "只能切换到「已有图库」里的图库" } };
            if (!Directory.Exists(path)) return new Dictionary<string, object> { { "error", "这个图库的文件夹不在了" } };
            if (IsLibraryBeingDeleted(path)) return new Dictionary<string, object> { { "error", "这个图库正在删除" } };
            _config.last_folder = path; _config.last_recursive = true;
            SaveConfig();
            StartScan(path, true, _config.last_stealth, _config.fast_alpha_only, _config.dedupe_ori_thumb);
            LogInfo("手机访问：从手机切换图库");
            return new Dictionary<string, object> { { "ok", true } };
        }

        private static string LanPairPage(bool badKey)
        {
            return @"<!DOCTYPE html><html lang='zh-CN'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1, viewport-fit=cover'>
<title>配对 · 扣扣米原图检索器</title><link rel='icon' href='/favicon.ico'>
<style>
body{margin:0;background:#13152c;color:#fff;font-family:'Noto Sans SC','MiSans',sans-serif;display:flex;min-height:100vh;align-items:center;justify-content:center;padding:20px;box-sizing:border-box}
.box{background:#191b31;border:1px solid #22253f;border-radius:14px;padding:24px 20px;max-width:360px;width:100%;box-sizing:border-box;display:flex;flex-direction:column;gap:14px}
h1{margin:0;font-size:19px}p{margin:0;color:rgba(255,255,255,.7);font-size:14px;line-height:1.65}
input{font:inherit;font-size:26px;letter-spacing:8px;text-align:center;background:#0e0f21;color:#fff;border:1px solid #22253f;border-radius:10px;padding:12px}
input:focus{outline:none;border-color:#f5f3c2}
button{font:inherit;font-weight:700;font-size:16px;background:#f5f3c2;color:#0e0f21;border:none;border-radius:10px;padding:13px}
.err{color:#ff9d90;font-size:14px;min-height:20px}.warn{color:#ffad72}
</style></head><body><div class='box'>
<h1>和电脑配对</h1>
" + (badKey ? "<p class='warn'>这个二维码已经用过或过期了。</p>" : "") + @"
<p>在电脑上打开扣扣米原图检索器，点顶栏的「手机」→「手机访问」，把上面显示的 <b>6 位配对码</b> 输在这里（也可以直接用手机相机扫那里的二维码）。</p>
<input id='c' inputmode='numeric' maxlength='6' autocomplete='one-time-code' placeholder='000000'>
<button id='b'>配对</button><div class='err' id='e'></div>
</div><script>
var c=document.getElementById('c'),b=document.getElementById('b'),e=document.getElementById('e');
function go(){var v=c.value.replace(/\D/g,'');if(v.length!==6){e.textContent='配对码是 6 位数字';return;}b.disabled=true;e.textContent='';
fetch('/api/lan/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:v})}).then(function(r){return r.json();}).then(function(d){
if(d.ok){location.replace('/');}else{e.textContent=d.error||'配对失败';b.disabled=false;}}).catch(function(){e.textContent='连不上电脑';b.disabled=false;});}
b.onclick=go;c.addEventListener('keydown',function(ev){if(ev.key==='Enter')go();});c.addEventListener('input',function(){if(c.value.replace(/\D/g,'').length===6)go();});
</script></body></html>";
        }
    }
}
