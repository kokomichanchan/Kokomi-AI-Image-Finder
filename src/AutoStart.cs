using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 开机自动启动（默认关）：在「当前用户」的启动项（HKCU\...\Run）里加一条，登录 Windows 后在托盘里启动、不打开网页。
    /// 网页「选项」和托盘右键菜单都能开关；v2.11 及以前的程序文件名带版本号（扣扣米原图检索器_v2.11.exe），
    /// 所以每次启动时如果启动项指向同一个文件夹里的旧版本，就改成现在这个（文件名从 v2.12 起固定，以后一般不用改）。
    /// </summary>
    internal static partial class Program
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "扣扣米原图检索器";
        private static bool _startedByAutoStart;   // 命令行 --autostart：是开机时自动启动的

        private static string AutoStartCommand { get { return "\"" + Application.ExecutablePath + "\" --no-browser --autostart"; } }

        /// <summary>启动项里记的程序路径（没有就是 null）。</summary>
        private static string AutoStartExe()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    string v = k == null ? null : k.GetValue(RunValueName) as string;
                    if (string.IsNullOrWhiteSpace(v)) return null;
                    v = v.Trim();
                    if (v.StartsWith("\"")) { int end = v.IndexOf('"', 1); return end > 1 ? v.Substring(1, end - 1) : null; }
                    int sp = v.IndexOf(" --", StringComparison.Ordinal);
                    return sp > 0 ? v.Substring(0, sp) : v;
                }
            }
            catch { return null; }
        }

        internal static bool IsAutoStartOn()
        {
            string exe = AutoStartExe();
            return exe != null && File.Exists(exe);
        }

        /// <summary>打开 / 关闭开机启动；出错时返回原因。</summary>
        internal static string SetAutoStart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (on) k.SetValue(RunValueName, AutoStartCommand, RegistryValueKind.String);
                    else k.DeleteValue(RunValueName, false);
                }
                LogInfo(on ? "开机自动启动：已打开" : "开机自动启动：已关闭");
                return null;
            }
            catch (Exception ex)
            {
                LogWarn("设置开机自动启动失败：" + ex.Message);
                return ex.Message;
            }
        }

        /// <summary>启动时调用：启动项指向这个文件夹里别的（旧版本的）程序 → 改成现在这个；指向别处的不动（隔离测试副本也不会改到它）。</summary>
        private static void FixAutoStartPath()
        {
            string exe = AutoStartExe();
            if (exe == null) return;
            string cur = Application.ExecutablePath;
            if (string.Equals(exe, cur, StringComparison.OrdinalIgnoreCase)) return;
            string dir = Path.GetDirectoryName(exe) ?? "";
            if (!string.Equals(dir.TrimEnd('\\'), AppDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            if (SetAutoStart(true) == null) LogInfo("开机自动启动：已改为指向新版本 " + Path.GetFileName(cur));
        }

        private static Dictionary<string, object> AutoStartStatus(string error)
        {
            var d = new Dictionary<string, object> { { "enabled", IsAutoStartOn() } };
            if (!string.IsNullOrEmpty(error)) d["error"] = "设置开机启动失败：" + error;
            return d;
        }
    }
}
