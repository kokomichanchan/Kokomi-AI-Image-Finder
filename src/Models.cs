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
    public class QqFavorite
    {
        public string qq = "";
        public string note = "";
    }

    /// <summary>图库收藏（v2.1，2026-12-03）：顶栏路径框右边的收藏下拉。kind = qq（QQ 聊天图片，qq = QQ 号）/ folder（普通图片文件夹）。</summary>
    public class FolderFav
    {
        public string path = "";
        public string name = "";
        public string kind = "folder";
        public string qq = "";
    }

    public class AppConfig
    {
        public string tiefsee_exe = "";
        public bool use_tiefsee = true;
        public int page_size = 100;
        public int grid_cols = 0;
        public string last_folder = "";
        public string qq_map_path = "";
        public string qce_export_dir = "";
        public string qce_launcher_path = "";
        public bool auto_sync_qce = true;
        public bool auto_watch_images = true;
        public bool fast_alpha_only = true;
        public bool dedupe_ori_thumb = true;
        public List<QqFavorite> fav_qqs = new List<QqFavorite>();
        // 新增字段（2026-12）：旧版 exe 读取时会忽略未知字段，向后兼容
        // （目录书签 folder_bookmarks 已于 2026-12-01 按用户要求移除，旧配置里的该字段读取时会被忽略）
        public int thumb_cache_limit_mb = 2048; // 缩略图缓存上限（MB），0 = 不限
        // QCE 集成（2026-12）
        public string qce_dir = "";                                   // QCE 所在目录（自动识别 Framework / Shell 版）
        public List<string> qce_export_groups = new List<string>();   // 「一键更新」要导出的群号
        public bool qce_groups_set = false;                           // 用户在设置里保存过群列表；false 时默认用来源档案里已知的群
        public int qce_new_group_days = 30;                           // 从未导出过的群首次导出最近多少天（0 = 全部历史）
        public bool qce_auto_close = false;                           // 一键更新完成后自动关闭 QCE（Framework 版会恢复普通 QQ）
        // 实验功能（v3.1，审查 A1）：让检索器自动开关 QCE / 一键更新（会结束并重启 QQ）。null = 旧配置：载入时按「之前设置过 QCE 目录」决定，之后固定
        public bool? qce_auto_control = null;
        // 检查更新（v3.2）：启动后读 GitHub 上的最新版本号；skip_update_version = 用户选了「这个版本不再提示」的版本
        public bool auto_check_update = true;
        public bool sim_index = true;
        // 过滤图（占位元数据，PlaceholderFilter.cs）：ph_filter = 命中规则的图归到「过滤图」、其它地方不再出现（默认开，2026-12-26 用户定；以前默认关，已有配置里存着的照旧）；ph_rules = null 时用内置默认规则；ph_exceptions = 用户标了「不是占位图」的图
        public bool ph_filter = true;
        public List<PhRule> ph_rules = null;
        public int ph_rules_ver = 0;                                       // ph_rules 里已经补过哪一版的默认规则（PhDefaultsVer，PlaceholderFilter.cs）
        public List<string> ph_exceptions = new List<string>();           // 后台给图片算相似图指纹（SimIndex.cs）；false = 不在后台算，只在找相似图时当场算目标那一张
        public string skip_update_version = "";
        // 导入到 Takoma（v1.45）：上次在哪个浏览器里找到 Takoma 生图页（程序完整路径）；没开着 Takoma 时用它新开（Takoma 要登录，换浏览器打开没法用）
        public string takoma_browser = "";
        // 2026-12-02：启动时就在后台载入上次的图库（打开网页即可用），需要记住上次扫描的两个选项
        public bool last_recursive = true;
        public bool last_stealth = true;
        // 提示词中文翻译（2026-12-02，审查功能建议 15）：「英文标签 → 中文」词典文件的位置；运行时读取，不复制进程序目录
        // 图库收藏（v2.1）：QQ 号 / 图片文件夹，方便切换；首次打开的引导只在 last_folder 和收藏都为空时出现
        public List<FolderFav> folder_favs = new List<FolderFav>();
        // 手机访问（LanAccess.cs）：打开后另开一个端口给同一网络里的手机用浏览器看图库；手机要先扫电脑上的二维码或输配对码。
        // lan_devices 只存配对凭据的 SHA-256，不存凭据本身。默认关。
        public bool lan_enabled = false;
        public int lan_port = 18800;
        public List<LanDevice> lan_devices = new List<LanDevice>();
        // 这台电脑的固定编号（第一次用手机访问时生成）：电脑换了 IP 地址时，App 靠它在局域网里认出同一台电脑、自动连上新地址
        public string lan_pc_id = "";
        // 升级后弹过的「新功能」介绍（网页 FEATURE_TIPS 的 key）；每个只弹一次
        public List<string> seen_tips = new List<string>();
    }

    /// <summary>配对过的手机（LanAccess.cs）。hash = 手机浏览器里保存的凭据的 SHA-256（十六进制小写）。</summary>
    public class LanDevice
    {
        public string id = "";
        public string hash = "";
        public string name = "";
        public long created;   // Unix 毫秒
        public long last;      // 上次用的时间（Unix 毫秒，最多 10 分钟记一次）
    }

    /// <summary>前端筛选条件（/api/query、连续翻页、批量导出共用）。</summary>
    public class FilterSpec
    {
        public string source = "all";
        public string prompt = "";
        public string prompt_scope = "pos"; // 搜索范围：pos 只搜正向（默认）/ neg 只搜负向 / all 全部（2026-12-02，审查 S5）
        public List<int> only_ids = new List<int>(); // 非空时只看这些记录（「只看已勾选」）
        public List<int> keep_ids = new List<int>(); // 只看星标时：这次刚取消星标、但还要留在列表里的图（退出只看星标后才消失，v2.8）
        public string qq = "";
        public string model = "";     // 精确匹配（忽略大小写）；"__none__" = 有 AI 来源但未识别出模型名（旧参数，界面已改用 family）
        public string family = "";    // 模型系列（ModelFamily.cs，如「NAI V5 Full」「Anima」）；"__none__" = 未识别出模型名
        public string origin = "all"; // all / ori / thumb / other
        public string sort = "new";   // new / old / size_desc / size_asc / star_new / star_old（按加星标时间，v2.7）
        public bool fav_only = false; // 仅看已收藏 QQ
        public bool starred_only = false; // 仅看星标图片
        public string star_scope = "all";  // 只看星标的范围（v1.46）：all = 「已有图库」里的全部图库（默认）/ current = 当前图库 / 某个图库的路径
        public string date_from = ""; // 本地日期 yyyy-MM-dd（含当天），空 = 不限
        public string date_to = "";   // 本地日期 yyyy-MM-dd（含当天），空 = 不限
        public string group = "";     // 群号：图片在该群出现过；"unknown" = 来源档案里没有记录；空 = 不限
        public string subdir = "";    // 子文件夹（相对当前图库目录，含它下面的子文件夹）；"." = 只看最外层；空 = 不限（v2.2，非 QQ 图库用）
        public int similar_to = -1;   // 找相似图：目标图 id（图库里的或拖入查看的）；设了就忽略其它筛选条件，按相似度排序
        public string similar_level = "normal"; // strict / normal / loose
        public string similar_scope = "all";    // all = 「已有图库」里的全部图片（默认）/ current = 只在当前图库
        public int similar_threshold = 90;      // 相似度下限（百分比，50~100）
        public bool similar_rot = true;         // 也找旋转过 90° / 180° / 270° 的
        public bool similar_flip = true;        // 也找左右 / 上下翻转过的
        public bool stack = false;              // 相同的图叠成一张，最新的在最上面（SameImage.cs）；不传 = 不叠（旧版手机 App）
        public List<string> open_stacks = new List<string>(); // 展开着的叠（组的键）
        public int same_prompt_to = -1;         // 只看和这张图同一份提示词的图（忽略其它筛选）
        public int same_image_to = -1;          // 只看和这张图内容相同的图（忽略其它筛选）
        public PhRule ph_rule;                  // 按过滤规则查图：只看当前图库里命中这条规则的图（忽略其它筛选）
        public string ph_rule_error;            // 规则写得不对：列表是空的，网页显示原因
    }

    /// <summary>一张图对各条过滤规则的判断结果：每条规则占一位。后面几项记的是按什么内容判的，图的参数变了就重新判。</summary>
    internal sealed class PhHitMemo
    {
        public int Gen;
        public ulong Done, Hit;
        public string Source, Model, Prompt; // Prompt = 搜索用的小写文本（同一个字符串对象才算没变过）
        public PhParams Prm;
    }

    public class ImageRecord
    {
        public int id;
        public string path = "";
#if KOKOMI_ANDROID
        public string name = "";
        public string prompt = "";
#else
        // 省内存：文件名现用现从路径里取；提示词原文留在数据库里，要用时才读（FileStore.cs）
        private string _name;
        public string name
        {
            get { return _name ?? (path ?? "").Substring((path ?? "").LastIndexOf('\\') + 1); }
            set { string p = path ?? ""; int at = p.LastIndexOf('\\') + 1; _name = value != null && p.Length - at == value.Length && string.CompareOrdinal(p, at, value, 0, value.Length) == 0 ? null : value ?? ""; }
        }
        private string _prompt = "";       // null = 原文在数据库里
        internal long promptDb;            // 它在数据库里的键（0 = 不在）
        internal int promptLen;            // 原文多长
        public string prompt
        {
            get { return _prompt ?? Program.PromptTextOf(this); }
            set { _prompt = value ?? ""; promptLen = _prompt.Length; promptDb = 0; }
        }
        /// <summary>原文已经在数据库里了：内存里不再留（和搜索文本是同一个字符串时留着，不多占地方）。</summary>
        internal void KeepPromptInDb(long k)
        {
            string p = _prompt;
            if (k == 0 || p == null || p.Length == 0 || ReferenceEquals(p, prompt_lower)) return;
            promptDb = k; promptLen = p.Length; _prompt = null;
        }
#endif
        public string source = "none";
        public string model = "";
        public string model_lower = "";
        public string prompt_lower = "";   // 搜索用小写文本：正向在前，若有负向则以 \u0001 分隔接在后面（见 BuildSearchLower）
        public int neg_start = -1;         // prompt_lower 中负向部分的起点；-1 = 没有可识别的负向
        public string sender_qq = "";
        public string origin_tag = "";
        public long mtime;
        public long size;
        // 来源档案补充（不进缓存，每次载入时按档案计算）
        public string md5 = "";          // NTQQ 文件名里的 32 位 MD5
        public string sender_name = "";  // 群名片优先，其次 QQ 昵称
        public long group_id = -1;       // 首发所在群；-1 = 档案里没有记录（来源未知）；0 = 私聊
        public string source_kind = "";  // d 直接发送 / f 合并转发原作者 / q 被引用的原发送者 / legacy 旧映射 / 空 = 无
        // 相似图指纹（不进缓存，存在数据库的 sim 表；internal = 不会被序列化）
        internal ulong simP, simD;
        internal bool simHashed, simFailed;
        // 动图识别（不进缓存，存在数据库的 anim 表）：'\0' 还没识别，'g' GIF 动图，'w' WebP 动图，'-' 不是动图
        internal char anim;
        // 过滤图（不进缓存）：phRule = 命中的规则名；phExcRule = 本来会命中、但用户标了例外；phVer = 按哪一版规则判断的；prm = 从元数据读出的参数（image_params.tsv）
        internal int phVer;
        internal string phRule, phExcRule;
        internal PhParams prm;
        internal PhHitMemo phMemo;      // 每条规则命中没有（规则窗口的张数、按规则查图用，PlaceholderFilter.cs）
        // 同一张图（SameImage.cs）：same = 所在的组（没有相同的 = null），sameVer = 按哪一版快照查的
        internal object same;
        internal int sameVer;
        internal ulong promptKey;       // 正向提示词的指纹（同提示词用），promptKeyFor = 按哪段文字算的
        internal string promptKeyFor;
        internal bool tomatoMeta;       // 来源 / 模型 / 提示词是从还原后的混淆图里读出来的（TomatoLibrary.cs），原文件里没有
    }

    public class CacheEntry
    {
        public string p = "";
        public long t;
        public long s;
        public int v;
        public int mv;
        public string src = "none";
        public string mdl = "";
        public string pr = "";
        public string qq = "";
        internal bool tomato;         // 替身：混淆图还原后读出来的参数（TomatoLibrary.cs TomatoCe），不写进缓存文件
        internal ulong promptKey;     // 正向提示词的指纹（SameImage.cs，找同一份提示词的图用）；0 = 还没算
    }

    public class MetaResult
    {
        public string Source = "none";
        public string Model = "";
        public string Prompt = "";
        public Dictionary<string, string> Chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>文件打不开 / 读到一半出错（被占用、正在写入、权限）。为 true 时调用方不得把结果写进缓存，也不得覆盖已有记录（审查 D9）。</summary>
        public bool ReadFailed = false;
    }
}
