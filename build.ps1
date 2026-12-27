<#
  扣扣米原图检索器 一键部署 / 更新脚本（双击「一键部署更新.bat」即可，它会调用本脚本）
  流程：编译到 obj\ → 请求本文件夹的旧实例 /api/shutdown 优雅退出 → 只结束 exe 位于本文件夹的残留进程（别处的同名副本不碰）
        → 放上「扣扣米原图检索器.exe」并删掉文件名带版本号的旧版 → 更新指向本文件夹的快捷方式（-Shortcuts 时没有就创建）→ 启动
  任何一步出错都会红字说明并暂停；若旧版已关闭但新版没换上，会自动把旧版重新启动。
  第一次运行 = 部署；以后改了源码再运行 = 更新。数据文件（缓存、配置、星标、来源档案等）从不改动。
  平时不做安装包，「发布」文件夹原样不动；发布新版时加 -Package 才生成单文件安装升级程序「发布\扣扣米原图检索器_安装升级_v版本.exe」（installer\*.cs，内嵌本次的 exe，不含任何数据），旧版本的安装包删掉。
  程序的文件名固定、不带版本号（v2.12 起，2026-12-25 用户要求）：Windows 防火墙按文件名认程序，每个版本换名字就每次都弹窗。安装包的文件名照样带版本号；v1.8 ~ v2.11 的程序叫「…_v2.11.exe」这样，部署时一并删掉。
  对外版本号 = version.txt（显示为 v1.0 等）；内部编号 = 编译时间（文件版本，安装升级程序据此判断升级 / 同版本 / 降级）。都写在 obj\BuildInfo.cs。
  参数：-NoLaunch 编译后不启动；-NoPause 结束时不等待（供自动化调用）；-Shortcuts 没有快捷方式时新建（已有的、指向本文件夹的快捷方式会自动改到现在这个文件）；-Package 同时做安装包（发布新版时用）
  注意：本文件须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1 会读错中文。
#>
param(
    [switch]$NoLaunch,
    [switch]$NoPause,
    [switch]$Shortcuts,
    [switch]$Package
)

$ErrorActionPreference = 'Stop'
$Root     = Split-Path -Parent $MyInvocation.MyCommand.Path
$AppBase  = '扣扣米原图检索器'
$OldExeNames = @('Tiefsee筛选器.exe')   # 改名前的程序名：关闭旧实例时一并结束，部署后删除旧 exe 与旧快捷方式
# 本程序各版本的文件名：「扣扣米原图检索器.exe」，v1.8 ~ v2.11 带版本号「扣扣米原图检索器_v2.11.exe」；安装包「…_安装升级…」不算
$AppExePattern = '^' + [regex]::Escape($AppBase) + '(_v\d+(\.\d+){1,2})?\.exe$'
$ProcName = $AppBase                    # 快捷方式名「扣扣米原图检索器.lnk」不带版本号
$ObjDir   = Join-Path $Root 'obj'
$Port     = 18742
$ExeName  = ''; $OutExe = ''; $TmpExe = ''   # 编译前才填

# 部署进度：出错时据此决定要不要把旧版重新启动 / 照常启动新版（见 Recover-Instance）
$script:OldStopped    = $false   # 已关闭本文件夹里正在运行的旧版
$script:StoppedPaths  = @()      # 被关闭的旧版程序路径（重启旧版用）
$script:Replaced      = $false   # 新 exe 已覆盖到位
$script:LaunchTried   = $false   # 已尝试启动新版
$script:PackageFailed = $false   # 本次没有生成新的安装升级程序

function Finish([int]$code) {
    if (-not $NoPause) {
        if ($code -ne 0 -or $script:PackageFailed) { Write-Host ''; Read-Host '按回车键关闭窗口' | Out-Null }
        else { Start-Sleep -Seconds 3 }
    }
    exit $code
}
function Fail([string]$msg) { Write-Host ''; Write-Host "[错误] $msg" -ForegroundColor Red; Recover-Instance; Finish 1 }
function Step([string]$msg) { Write-Host $msg -ForegroundColor Cyan }
function Warn([string]$msg) { Write-Host "  [警告] $msg" -ForegroundColor Yellow }

# 兜底：任何没被接住的错误都在这里统一处理（红字说明 + 恢复程序运行 + 暂停），窗口不会一闪而过、留下旧版已关新版没起的状态
trap {
    Write-Host ''
    Write-Host "[错误] 部署中途出错：$($_.Exception.Message)" -ForegroundColor Red
    if ($_.InvocationInfo -and $_.InvocationInfo.PositionMessage) { Write-Host $_.InvocationInfo.PositionMessage -ForegroundColor DarkGray }
    Recover-Instance
    Finish 1
}

# 让正在运行的资源管理器代为启动程序（等同于在资源管理器里双击）。从编辑器终端、自动化工具里运行本脚本时，
# 直接 Start-Process 出来的程序会被放进那个终端 / 工具的进程组（作业对象），终端或工具一关就被一起结束，日志里什么也不留。
# 资源管理器那条路走不通（例如没有在运行的桌面）或 15 秒内没看到新进程时，退回 Start-Process。
$script:ShellLaunchCode = @'
using System; using System.Reflection; using System.Runtime.InteropServices;
[ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IKokomiServiceProvider { [PreserveSig] int QueryService(ref Guid sid, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
[ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IKokomiShellBrowser {
    void GetWindow(out IntPtr h); void ContextSensitiveHelp(bool f);
    void InsertMenusSB(IntPtr a, IntPtr b); void SetMenuSB(IntPtr a, IntPtr b, IntPtr c); void RemoveMenusSB(IntPtr a);
    void SetStatusTextSB(IntPtr a); void EnableModelessSB(bool f); void TranslateAcceleratorSB(IntPtr a, ushort b);
    void BrowseObject(IntPtr a, uint b); void GetViewStateStream(uint a, out IntPtr b); void GetControlWindow(uint a, out IntPtr b);
    void SendControlMsg(uint a, uint b, IntPtr c, IntPtr d, out IntPtr e);
    void QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object v);
}
[ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IKokomiShellView {
    void GetWindow(out IntPtr h); void ContextSensitiveHelp(bool f);
    void TranslateAccelerator(IntPtr a); void EnableModeless(bool f); void UIActivate(uint a); void Refresh();
    void CreateViewWindow(IntPtr a, IntPtr b, IntPtr c, IntPtr d, out IntPtr e); void DestroyViewWindow();
    void GetCurrentInfo(IntPtr a); void AddPropertySheetPages(uint a, IntPtr b, IntPtr c); void SaveViewState();
    void SelectItem(IntPtr a, uint b);
    void GetItemObject(uint item, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
}
[ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
interface IKokomiShellWindows {
    int Count { get; }
    [return: MarshalAs(UnmanagedType.IDispatch)] object Item([MarshalAs(UnmanagedType.Struct)] object index);
    [return: MarshalAs(UnmanagedType.IUnknown)] object NewEnum();
    void Register([MarshalAs(UnmanagedType.IDispatch)] object d, int h, int c, out int k);
    void RegisterPending(int t, ref object a, ref object b, int c, out int k);
    void Revoke(int k);
    void OnNavigate(int k, ref object a);
    void OnActivated(int k, [MarshalAs(UnmanagedType.VariantBool)] bool f);
    [return: MarshalAs(UnmanagedType.IDispatch)] object FindWindowSW(ref object loc, ref object root, int swClass, out int hwnd, int options);
}
public static class KokomiShellLaunch {
    // 桌面窗口 → IShellBrowser → IShellView → 背景对象的 Application.ShellExecute：在资源管理器进程里执行
    public static void Run(string file, string args, string dir) {
        var sw = (IKokomiShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
        object loc = 0, root = null; int hwnd;
        object desk = sw.FindWindowSW(ref loc, ref root, 8 /* SWC_DESKTOP */, out hwnd, 1 /* SWFO_NEEDDISPATCH */);
        Guid sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iidBrowser = typeof(IKokomiShellBrowser).GUID, iidDisp = new Guid("00020400-0000-0000-C000-000000000046");
        object o; Marshal.ThrowExceptionForHR(((IKokomiServiceProvider)desk).QueryService(ref sid, ref iidBrowser, out o));
        object v; ((IKokomiShellBrowser)o).QueryActiveShellView(out v);
        object bg; ((IKokomiShellView)v).GetItemObject(0 /* SVGIO_BACKGROUND */, ref iidDisp, out bg);
        object app = bg.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, bg, null);
        app.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, app, new object[] { file, args, dir, "open", 1 });
    }
}
'@
function Start-AppDetached([string]$exe) {
    $before = @(Get-FilterProcesses | ForEach-Object { $_.Id })
    try {
        if (-not ('KokomiShellLaunch' -as [type])) { Add-Type -TypeDefinition $script:ShellLaunchCode -ErrorAction Stop }
        [KokomiShellLaunch]::Run($exe, '', $Root)
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 250
            if (@(Get-FilterProcesses | Where-Object { $before -notcontains $_.Id }).Count -gt 0) { return }
        }
        Warn '通过资源管理器启动后 15 秒内没看到新进程，改为直接启动。'
    } catch { Warn "没能通过资源管理器启动（$($_.Exception.Message)），改为直接启动。" }
    Start-Process -FilePath $exe -WorkingDirectory $Root -ErrorAction Stop
}

# 出错收尾：旧版已关闭但新版没换上 → 重新启动原来的旧版；新版已换上但还没启动 → 照常启动新版（-NoLaunch 时不启动）
function Recover-Instance {
    try {
        $needOld = $script:OldStopped -and -not $script:Replaced
        $needNew = $script:Replaced -and -not $script:LaunchTried -and -not $NoLaunch
        if (-not ($needOld -or $needNew)) { return }
        if (@(Get-FilterProcesses).Count -gt 0 -or (Get-LocalConfig $Port)) { return }   # 已经有实例在运行（例如旧版其实没关掉），不再多开
        if ($needOld) {
            $prev = @($script:StoppedPaths | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
            if ($prev.Count -eq 0 -and (Test-Path -LiteralPath $OutExe)) { $prev = @($OutExe) }
            if ($prev.Count -eq 0) { Warn '找不到原来的程序文件，无法自动重启旧版本。'; return }
            Start-AppDetached $prev[0]
            Write-Host "  已重新启动原来的旧版本：$($prev[0])" -ForegroundColor Yellow
        } else {
            $script:LaunchTried = $true
            Start-AppDetached $OutExe
            Write-Host "  新版程序已经覆盖到位，已照常启动：$OutExe" -ForegroundColor Yellow
        }
    } catch { Warn "自动启动失败：$($_.Exception.Message)（可以自己双击 $OutExe）" }
}

function Invoke-LocalPost([string]$url, [int]$timeoutMs) {
    try {
        $req = [Net.HttpWebRequest]::Create($url)
        $req.Method = 'POST'; $req.Proxy = $null; $req.KeepAlive = $false
        $req.Timeout = $timeoutMs; $req.ReadWriteTimeout = $timeoutMs
        $req.ContentType = 'application/json'
        $bytes = [Text.Encoding]::UTF8.GetBytes('{}')
        $req.ContentLength = $bytes.Length
        $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close()
        $resp = $req.GetResponse(); $resp.Close()
        return $true
    } catch { return $false }
}

function Invoke-LocalGet([string]$url, [int]$timeoutMs) {
    try {
        $req = [Net.HttpWebRequest]::Create($url)
        $req.Method = 'GET'; $req.Proxy = $null; $req.KeepAlive = $false
        $req.Timeout = $timeoutMs; $req.ReadWriteTimeout = $timeoutMs
        $resp = $req.GetResponse()
        try { return (New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)).ReadToEnd() }
        finally { $resp.Close() }
    } catch { return $null }
}

# 检索器 /api/config（含 pid、app_dir）；没有响应或解析失败返回 $null
function Get-LocalConfig([int]$p) {
    # 闲置久了的实例，第一次请求可能要先把换出去的内存读回来，1.5 秒等不到（曾因此被当成没响应而强制结束）：给 4 秒、再试一次
    $text = Invoke-LocalGet "http://127.0.0.1:$p/api/config" 4000
    if (-not $text) { Start-Sleep -Milliseconds 300; $text = Invoke-LocalGet "http://127.0.0.1:$p/api/config" 4000 }
    if (-not $text) { return $null }
    try { return ($text | ConvertFrom-Json) } catch { return $null }
}

function Test-SameDir([string]$a, [string]$b) {
    if (-not $a -or -not $b) { return $false }
    try { return [string]::Equals([IO.Path]::GetFullPath($a).TrimEnd('\'), [IO.Path]::GetFullPath($b).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) }
    catch { return $false }
}

# exe 路径是否在本项目文件夹里
function Test-InRoot([string]$path) {
    if (-not $path) { return $false }
    try { $full = [IO.Path]::GetFullPath($path) } catch { return $false }
    return $full.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

# 隔离测试时检索器可能带 --port=N 启动
function Get-ProcPort([string]$cmd) {
    if ($cmd -and $cmd -match '--port=(\d{1,5})') { $n = [int]$Matches[1]; if ($n -gt 0 -and $n -lt 65536) { return $n } }
    return $Port
}

function Test-AppExeName([string]$name) {
    if (-not $name) { return $false }
    if ($name -match $AppExePattern) { return $true }
    foreach ($o in $OldExeNames) { if ($name -ieq $o) { return $true } }
    return $false
}

# 所有检索器进程（任意版本的文件名，含改名前旧名）：Id / Path（读不到时为空，例如以管理员身份运行）/ CommandLine
function Get-AppProcessInfos {
    $list = @()
    try {
        $filter = "Name LIKE '" + $AppBase + "%'" + (($OldExeNames | ForEach-Object { " OR Name='" + $_.Replace("'", "\'") + "'" }) -join '')
        foreach ($p in @(Get-CimInstance -ClassName Win32_Process -Filter $filter -ErrorAction Stop)) {
            if (-not (Test-AppExeName $p.Name)) { continue }   # 安装包「…_安装升级…」等不算
            $path = $p.ExecutablePath
            if (-not $path) { try { $path = (Get-Process -Id $p.ProcessId -ErrorAction Stop).Path } catch {} }
            $list += [pscustomobject]@{ Id = [int]$p.ProcessId; Path = $path; CommandLine = $p.CommandLine }
        }
    } catch {
        $list = @()   # WMI 不可用：退回按进程名查（拿不到命令行）
        foreach ($gp in @(Get-Process -ErrorAction SilentlyContinue | Where-Object { Test-AppExeName ($_.ProcessName + '.exe') })) {
            $path = $null; try { $path = $gp.Path } catch {}
            $list += [pscustomobject]@{ Id = $gp.Id; Path = $path; CommandLine = $null }
        }
    }
    return $list
}

# 只认 exe 位于本项目文件夹里的检索器进程：隔离测试副本等其他位置的同名进程一律不碰。调用处一律用 @(...) 包起来。
function Get-FilterProcesses {
    return @(Get-AppProcessInfos | Where-Object { Test-InRoot $_.Path })
}

# 发布\ 里留着的旧安装包会被当成最新版发出去：本次没生成新包时把它删掉，删不掉就改名标成过期
function Remove-StalePackage([string]$pkg) {
    if (-not (Test-Path -LiteralPath $pkg)) { return }
    try { Remove-Item -LiteralPath $pkg -Force -ErrorAction Stop; Warn "已删除 发布\ 里过期的旧安装包 $([IO.Path]::GetFileName($pkg))（它不是本次编译的版本）"; return } catch {}
    $stale = Join-Path ([IO.Path]::GetDirectoryName($pkg)) ([IO.Path]::GetFileNameWithoutExtension($pkg) + '_过期勿用_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.exe')
    try { Move-Item -LiteralPath $pkg -Destination $stale -Force -ErrorAction Stop; Warn "旧安装包删不掉，已改名为 $([IO.Path]::GetFileName($stale))（过期版本，不要再发给别人）" }
    catch { Warn "旧安装包删不掉也改不了名：$pkg —— 它是过期版本，请手动删除，不要再发给别人！" }
}

# 发布\ 里所有版本的安装包（「扣扣米原图检索器_安装升级…exe」）；except = 这次刚生成、要保留的那个
function Get-PackageFiles([string]$except) {
    if (-not (Test-Path -LiteralPath $PublishDir)) { return @() }
    return @(Get-ChildItem -LiteralPath $PublishDir -File -Filter '*.exe' | Where-Object {
        $_.Name -like ($AppBase + '_安装升级*') -and $_.Name -notlike '*_过期勿用_*' -and -not ($except -and $_.FullName -ieq $except) })
}

function Show-PackageBanner([string]$why) {
    $line = '  ' + ('=' * 66)
    Write-Host ''
    Write-Host $line -ForegroundColor Red
    Write-Host "  [注意] 本次没有生成新的安装升级程序：$why" -ForegroundColor Red
    Write-Host '  发布\ 里现在没有最新的安装包，不要把以前的安装包当成新版发给别人。' -ForegroundColor Red
    Write-Host '  （检索器本身照常部署；请把上方报错截图反馈。）' -ForegroundColor Red
    Write-Host $line -ForegroundColor Red
    Write-Host ''
}

# 对外版本号 = version.txt（如 1.0，显示为 v1.0：网页标签、托盘、安装包）；交付新改动时手动 +0.01（两位小数：1.41、1.42 … 1.49、1.50，不要写成 1.5——按段比较时 5 比 41 小）。
$appVer = ''
$verFile = Join-Path $Root 'version.txt'
if (Test-Path $verFile) { $appVer = ((Get-Content -LiteralPath $verFile -TotalCount 1) -as [string]).Trim() }
if ($appVer -notmatch '^\d+(\.\d+){1,2}$') { Fail "version.txt 内容应为版本号（如 1.0），现在是：「$appVer」" }
$ExeName = "$AppBase.exe"   # 不要加版本号：防火墙会当成新程序，每次更新都弹窗
$OutExe  = Join-Path $Root $ExeName
$TmpExe  = Join-Path $ObjDir $ExeName
$PublishDir = Join-Path $Root '发布'

# ---------- 1. 编译到 obj\（编译失败不会影响正在运行的旧版） ----------
Step '[1/5] 编译源码 (src\*.cs + web\index.html) ...'
$csc = @(
    (Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { Fail '未找到系统自带的 .NET Framework 4.x 编译器 csc.exe。' }

$sources = @(Get-ChildItem -Path (Join-Path $Root 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
$indexHtml = Join-Path $Root 'web\index.html'
$mobileHtml = Join-Path $Root 'web\mobile.html'
$appIcon = Join-Path $Root 'assets\app.ico'
if ($sources.Count -eq 0) { Fail '未找到 src\*.cs 源码文件。' }
if (-not (Test-Path $indexHtml)) { Fail '未找到 web\index.html。' }
if (-not (Test-Path $mobileHtml)) { Fail '未找到 web\mobile.html（手机网页）。' }
if (-not (Test-Path $appIcon)) { Fail '未找到 assets\app.ico（可运行 tools\make_icon_from_image.ps1 用 assets\app_source.jpg 重新生成）。' }

New-Item -ItemType Directory -Force -Path $ObjDir | Out-Null
if (Test-Path $TmpExe) { Remove-Item -LiteralPath $TmpExe -Force }

# 网页脚本语法检查（装了 Node.js 才做）：页面脚本只要有一处语法错误，整页按钮和筛选都会失灵，宁可停止部署也不发出去
$nodeCmd = Get-Command node -ErrorAction SilentlyContinue
if ($nodeCmd) {
    foreach ($htmlFile in @($indexHtml, $mobileHtml)) {
    $htmlName = 'web\' + (Split-Path $htmlFile -Leaf)
        $htmlText = [IO.File]::ReadAllText($htmlFile, [Text.Encoding]::UTF8)
        $si = 0; $skipped = 0
        $jsTypes = @('', 'text/javascript', 'application/javascript', 'text/ecmascript', 'application/ecmascript', 'application/x-javascript', 'module')
        # 所有 <script ...>…</script>（含带属性的）；跳过外链脚本（src=）和非 JS 的 type（如 application/json、text/template）
        foreach ($sm in [regex]::Matches($htmlText, '<script\b([^>]*)>([\s\S]*?)</script\s*>', [Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
            $attrs = $sm.Groups[1].Value
            if ($attrs -match '(^|\s)src\s*=') { $skipped++; continue }
            $sType = ''
            if ($attrs -match '(^|\s)type\s*=\s*["'']?\s*([^"''\s>]*)') { $sType = $Matches[2].ToLowerInvariant() }
            if ($jsTypes -notcontains $sType) { $skipped++; continue }
            $ext = if ($sType -eq 'module') { '.mjs' } else { '.js' }   # .mjs 让 node 按 ES 模块语法检查
            $tmpJs = Join-Path $ObjDir ("$([IO.Path]::GetFileNameWithoutExtension($htmlFile))_script_$si$ext"); $si++
            [IO.File]::WriteAllText($tmpJs, $sm.Groups[2].Value, (New-Object Text.UTF8Encoding $false))
            $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
            $nodeOut = & $nodeCmd.Source --check $tmpJs 2>&1
            $nodeCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap
            if ($nodeCode -ne 0) {
                $nodeOut | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
                Fail "$htmlName 里的网页脚本有语法错误（见上方），已停止部署。正在运行的旧版程序未受影响。"
            }
        }
        # 一段都没找到 = 页面结构被改坏了（或匹配规则失效），不能当成「检查通过」
        if ($si -eq 0) { Fail "$htmlName 里没有找到任何内联网页脚本（<script>…</script>），页面多半被改坏了，已停止部署。正在运行的旧版程序未受影响。" }
        $skipNote = if ($skipped -gt 0) { "，跳过外链 / 非 JS 脚本 $skipped 段" } else { '' }
        Write-Host "  $htmlName 网页脚本语法检查通过（node --check，$si 段$skipNote）"
    }
} else {
    Write-Host '  未安装 Node.js，跳过网页脚本语法检查'
}

# 内部编号 = 编译时间（年.月.日.时分）：写进文件版本，安装升级程序靠它判断升级 / 同版本 / 降级（对外版本号已在上面读出）。
$now = Get-Date
$verNum  = '{0}.{1}.{2}.{3}' -f $now.Year, $now.Month, $now.Day, ($now.Hour * 100 + $now.Minute)
$verText = $now.ToString('yyyy-MM-dd HH:mm')
$buildInfo = Join-Path $ObjDir 'BuildInfo.cs'
$appInfo   = Join-Path $ObjDir 'AppAssemblyInfo.cs'
$setupInfo = Join-Path $ObjDir 'SetupAssemblyInfo.cs'
"namespace KokomiBuild { internal static class BuildInfo { public const string AppVersion = `"$appVer`"; public const string Version = `"$verNum`"; public const string BuiltAt = `"$verText`"; } }" |
    Set-Content -LiteralPath $buildInfo -Encoding UTF8
function AsmInfo([string]$title) {
    return @(
        "[assembly: System.Reflection.AssemblyTitle(`"$title`")]",
        "[assembly: System.Reflection.AssemblyProduct(`"扣扣米原图检索器`")]",
        "[assembly: System.Reflection.AssemblyVersion(`"$verNum`")]",
        "[assembly: System.Reflection.AssemblyFileVersion(`"$verNum`")]",
        "[assembly: System.Reflection.AssemblyInformationalVersion(`"v$appVer ($verText)`")]"
    ) -join "`r`n"
}
AsmInfo '扣扣米原图检索器' | Set-Content -LiteralPath $appInfo -Encoding UTF8
AsmInfo '扣扣米原图检索器 安装 / 升级' | Set-Content -LiteralPath $setupInfo -Encoding UTF8

# 缩略图用 WIC 解码（System.Windows.Media.Imaging）：引用与 csc.exe 同一框架目录下 WPF 子文件夹里的程序集，
# 外加 System.Xaml（BitmapImage 实现的 IUriContext 定义在里面）。只有主程序需要，安装包不需要。
# UIAutomationClient / UIAutomationTypes：「导入到 Takoma」用 Windows 界面自动化找浏览器标签（TakomaImport.cs），同在 WPF 子文件夹。
$wpfDir = Join-Path (Split-Path $csc) 'WPF'
$wpfRefs = @((Join-Path $wpfDir 'PresentationCore.dll'), (Join-Path $wpfDir 'WindowsBase.dll'), (Join-Path $wpfDir 'UIAutomationClient.dll'), (Join-Path $wpfDir 'UIAutomationTypes.dll'))
foreach ($wr in $wpfRefs) { if (-not (Test-Path -LiteralPath $wr)) { Fail "未找到 $wr （系统自带 .NET Framework 4.x 的 WPF 组件），无法编译。" } }
$cscArgs = @(
    '/nologo', '/codepage:65001', '/optimize+', '/target:winexe', "/out:$TmpExe",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll',
    '/r:System.Xaml.dll', "/r:$($wpfRefs[0])", "/r:$($wpfRefs[1])", "/r:$($wpfRefs[2])", "/r:$($wpfRefs[3])",
    "/resource:$indexHtml,TiefseeFilterApp.web.index.html",
    "/resource:$mobileHtml,TiefseeFilterApp.web.mobile.html",
    "/resource:$(Join-Path $Root 'assets/tokenizer/clip_merges.txt.gz'),TiefseeFilterApp.tok.clip_merges.gz",
    "/resource:$(Join-Path $Root 'assets/tokenizer/t5_vocab.txt.gz'),TiefseeFilterApp.tok.t5_vocab.gz",
    "/win32icon:$appIcon", "/resource:$appIcon,TiefseeFilterApp.app.ico"
) + $sources + @($buildInfo, $appInfo)
& $csc @cscArgs
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $TmpExe)) { Fail '编译失败，请将上方报错截图反馈。（正在运行的旧版程序未受影响）' }
Write-Host "  编译成功 -> obj\$ExeName （v$appVer，$verText 编译）"

# 单文件安装 / 升级程序（发布新版时才做，-Package）：内嵌刚编译好的 exe（不含任何数据），放到「发布」文件夹。失败不影响部署，
# 但会删掉（删不掉就改名标成过期）发布\ 里的旧包并醒目提示，免得把过期安装包当成新版发出去。
$SetupName  = "${AppBase}_安装升级_v$appVer.exe"
$PublishPkg = Join-Path $PublishDir $SetupName
$setupSources = @(Get-ChildItem -Path (Join-Path $Root 'installer') -Filter '*.cs' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
if (-not $Package) {
    Write-Host '  没有做安装包（发布新版时加 -Package）'
} elseif ($setupSources.Count -eq 0) {
    $script:PackageFailed = $true
    foreach ($old in @(Get-PackageFiles '')) { Remove-StalePackage $old.FullName }
    Show-PackageBanner '找不到安装升级程序的源码 installer\*.cs'
} else {
    $tmpSetup  = Join-Path $ObjDir $SetupName
    Get-ChildItem -LiteralPath $ObjDir -File -Filter ($AppBase + '_安装升级*.exe') -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    $setupArgs = @(
        '/nologo', '/codepage:65001', '/optimize+', '/target:winexe', "/out:$tmpSetup",
        '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Management.dll',
        "/resource:$TmpExe,KokomiSetup.payload.exe",
        "/win32icon:$appIcon", "/resource:$appIcon,KokomiSetup.app.ico"
    ) + $setupSources + @($buildInfo, $setupInfo)
    & $csc @setupArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $tmpSetup)) {
        $script:PackageFailed = $true
        foreach ($old in @(Get-PackageFiles '')) { Remove-StalePackage $old.FullName }
        Show-PackageBanner '安装升级程序编译失败（见上方报错）'
    } else {
        try {
            New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null
            Copy-Item -LiteralPath $tmpSetup -Destination $PublishPkg -Force -ErrorAction Stop
            Write-Host "  安装升级程序 -> 发布\$SetupName"
            foreach ($old in @(Get-PackageFiles $PublishPkg)) {   # 旧版本的安装包：删掉，免得发错
                try { Remove-Item -LiteralPath $old.FullName -Force -ErrorAction Stop; Write-Host "  已删除旧版本安装包 $($old.Name)" }
                catch { Remove-StalePackage $old.FullName }
            }
        } catch {
            $copyErr = $_.Exception.Message
            $script:PackageFailed = $true
            foreach ($old in @(Get-PackageFiles '')) { Remove-StalePackage $old.FullName }
            Show-PackageBanner "无法写入 发布\$SetupName（是不是正开着它？）：$copyErr"
        }
    }
}

# ---------- 2. 关闭本文件夹的旧实例：先 HTTP 优雅退出，再只结束 exe 位于本文件夹的残留进程 ----------
Step '[2/5] 关闭本文件夹里正在运行的旧版本 ...'
$procs = @(Get-FilterProcesses)
foreach ($o in @(Get-AppProcessInfos | Where-Object { -not (Test-InRoot $_.Path) })) {
    $where = if ($o.Path) { $o.Path } else { '路径读不到，可能是以管理员身份运行的' }
    Write-Host "  别处的同名进程 PID $($o.Id)（$where），不会关闭它"
}
$waitIds = @($procs | ForEach-Object { $_.Id })
foreach ($p in $procs) {
    $pp = Get-ProcPort $p.CommandLine
    $cfg = Get-LocalConfig $pp
    $isIt = $false   # 确认这个端口上回应的就是这个进程，才请求它退出
    if ($cfg) {
        if ($cfg.pid) { $isIt = ([int]$cfg.pid -eq $p.Id) }
        elseif ($cfg.app_dir) { $isIt = Test-SameDir $cfg.app_dir $Root }
        else { $isIt = ($procs.Count -eq 1) }   # 很早的版本 /api/config 里没有 pid / app_dir：只有它一个时才认定是它
    }
    if ($isIt -and (Invoke-LocalPost "http://127.0.0.1:$pp/api/shutdown" 4000)) { Write-Host "  已请求 PID $($p.Id) 优雅退出 (/api/shutdown，端口 $pp)" }
    elseif ($isIt) { Warn "PID $($p.Id) 没有接受退出请求（端口 $pp），稍后会强制结束" }
    elseif ($cfg) { Warn "端口 $pp 上回应的不是 PID $($p.Id)（是 PID $($cfg.pid)），稍后会强制结束它" }
    else { Warn "PID $($p.Id) 在端口 $pp 上没有回应，稍后会强制结束" }
}
# 默认端口上的实例读不到路径（例如以管理员身份运行）时，按 /api/config 里的 app_dir 认是不是本文件夹的
$cfg = Get-LocalConfig $Port
if ($cfg -and $cfg.pid -and ($waitIds -notcontains [int]$cfg.pid)) {
    if ($cfg.app_dir -and (Test-SameDir $cfg.app_dir $Root)) {
        if (Invoke-LocalPost "http://127.0.0.1:$Port/api/shutdown" 2000) {
            Write-Host "  已请求端口 $Port 上本文件夹的实例优雅退出（PID $($cfg.pid)）"
            $waitIds += [int]$cfg.pid
            $script:OldStopped = $true
            # 旧版的程序文件名可能和新版不同（v2.11 及以前带版本号）：记下文件夹里最新的那个，出错时用它重启旧版
            $prevExe = @(Get-ChildItem -LiteralPath $Root -File -Filter '*.exe' | Where-Object { Test-AppExeName $_.Name } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
            if ($prevExe.Count -gt 0) { $script:StoppedPaths += $prevExe[0].FullName }
        }
    } elseif ($cfg.app_dir) {
        Warn "端口 $Port 正被另一个位置的检索器使用（$($cfg.app_dir)，PID $($cfg.pid)），不会关闭它；新版启动时会发现端口被占用，只会打开那一份的网页。"
    }
}
if ($procs.Count -eq 0 -and $waitIds.Count -eq 0) {
    Write-Host '  本文件夹没有正在运行的旧实例'
} else {
    if ($procs.Count -gt 0) {
        $script:OldStopped = $true
        $script:StoppedPaths += @($procs | ForEach-Object { $_.Path })
    }
    $deadline = (Get-Date).AddSeconds(6)
    while ((Get-Date) -lt $deadline) {
        if (@($waitIds | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }).Count -eq 0) { break }
        Start-Sleep -Milliseconds 200
    }
    # 结束前重新按路径核对（PID 可能已被系统复用给别的程序）
    foreach ($p in @(Get-FilterProcesses)) {
        Write-Host "  强制结束残留进程 PID $($p.Id)  $($p.Path)"
        try {
            $gp = Get-Process -Id $p.Id -ErrorAction Stop
            Stop-Process -Id $p.Id -Force -ErrorAction Stop; [void]$gp.WaitForExit(3000)
        } catch { Warn "无法结束 PID $($p.Id)：$($_.Exception.Message)" }
    }
    if (@(Get-FilterProcesses).Count -eq 0) { Write-Host '  本文件夹的旧实例已全部退出' }
}

# 端口仍被监听 = 被别的进程或僵尸句柄占用（旧版曾把监听套接字继承给 Tiefsee.exe）
foreach ($c in @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) {
    $owner = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
    if ($owner) {
        Warn "端口 $Port 仍被 $($owner.ProcessName) (PID $($owner.Id)) 占用；新版启动时会弹窗提示处理。"
    } else {
        $kids = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($c.OwningProcess)" -ErrorAction SilentlyContinue)
        $desc = if ($kids.Count -gt 0) { ($kids | ForEach-Object { "$($_.Name) (PID $($_.ProcessId))" }) -join ', ' } else { '未找到存活子进程' }
        Warn "端口 $Port 被已退出的 PID $($c.OwningProcess) 僵尸占用（句柄被子进程继承：$desc）。"
        Warn '请从托盘退出 Tiefsee 后重试；新版启动时也会弹窗并可一键清理。'
    }
}

# ---------- 3. 覆盖 exe（带重试，失败明确报错） ----------
Step "[3/5] 覆盖 $ExeName ..."
$replaced = $false; $lastErr = ''
for ($i = 0; $i -lt 15 -and -not $replaced; $i++) {
    try { Copy-Item -LiteralPath $TmpExe -Destination $OutExe -Force -ErrorAction Stop; $replaced = $true }
    catch { $lastErr = $_.Exception.Message; Start-Sleep -Milliseconds 300 }
}
if (-not $replaced) {
    $holders = (@(Get-FilterProcesses) | ForEach-Object { "PID $($_.Id)" }) -join ', '
    if (-not $holders) { $holders = "未知（可在任务管理器中查找 $ExeName）" }
    Fail "无法覆写 $OutExe`n  原因：$lastErr`n  占用进程：$holders`n  新编译的程序已保留在 $TmpExe ，结束占用进程后重新运行「一键部署更新.bat」即可。"
}
$script:Replaced = $true
Write-Host "  已更新 $OutExe"
# 文件名不同的旧版（v2.11 及以前带版本号的、改名前的旧名）：删掉，文件夹里只留这一份
foreach ($f in @(Get-ChildItem -LiteralPath $Root -File -Filter '*.exe')) {
    if ($f.FullName -ieq $OutExe -or -not (Test-AppExeName $f.Name)) { continue }
    try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; Write-Host "  已删除旧版本程序 $($f.Name)" }
    catch { Warn "无法删除旧版本程序 $($f.Name)：$($_.Exception.Message)" }
}
foreach ($f in @(Get-ChildItem -LiteralPath $ObjDir -File -Filter '*.exe')) {
    if ($f.FullName -ine $TmpExe -and (Test-AppExeName $f.Name)) { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue }
}

# ---------- 4. 快捷方式：旧版的文件名带版本号，把指向本文件夹里旧版的快捷方式改到现在这个文件；-Shortcuts 时没有就创建 ----------
Step '[4/5] 更新快捷方式 ...'
$shell = $null
try { $shell = New-Object -ComObject WScript.Shell -ErrorAction Stop }
catch { Warn "系统里用不了 WScript.Shell，跳过快捷方式：$($_.Exception.Message)" }
if ($shell) {
    $desk = [Environment]::GetFolderPath('Desktop'); $progs = [Environment]::GetFolderPath('Programs')
    $pinned = Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'   # 固定到任务栏的
    $touched = 0
    foreach ($dir in @($desk, $progs, $pinned)) {
        if (-not $dir -or -not (Test-Path -LiteralPath $dir)) { continue }
        foreach ($lf in @(Get-ChildItem -LiteralPath $dir -File -Filter '*.lnk' -ErrorAction SilentlyContinue)) {
            try {
                $lnk = $shell.CreateShortcut($lf.FullName)
                $t = $lnk.TargetPath
                if (-not $t -or -not (Test-InRoot $t) -or -not (Test-AppExeName ([IO.Path]::GetFileName($t)))) { continue }
                if ($Shortcuts -and ($OldExeNames | Where-Object { [IO.Path]::GetFileNameWithoutExtension($_) + '.lnk' -ieq $lf.Name })) {
                    Remove-Item -LiteralPath $lf.FullName -Force; Write-Host "  已删除旧名字的快捷方式 $($lf.FullName)"; continue
                }
                if ($t -ieq $OutExe) { continue }
                $lnk.TargetPath = $OutExe; $lnk.WorkingDirectory = $Root; $lnk.IconLocation = "$OutExe,0"; $lnk.Save()
                $touched++; Write-Host "  已改为指向新版本：$($lf.FullName)"
            } catch { Warn "更新快捷方式失败 $($lf.FullName)：$($_.Exception.Message)" }
        }
    }
    if ($Shortcuts) {
        foreach ($dir in @($desk, $progs)) {
            if (-not $dir -or -not (Test-Path -LiteralPath $dir)) { continue }
            $lnkPath = Join-Path $dir ($ProcName + '.lnk')
            try {
                $lnk = $shell.CreateShortcut($lnkPath)
                $lnk.TargetPath = $OutExe
                $lnk.WorkingDirectory = $Root
                $lnk.IconLocation = "$OutExe,0"
                $lnk.Description = '扣扣米原图检索器（QQ 群 AI 图片筛选、来源检索）'
                $lnk.Save()
                $touched++; Write-Host "  $lnkPath"
            } catch { Warn "无法创建快捷方式 $lnkPath ：$($_.Exception.Message)" }
        }
    }
    if ($touched -eq 0) { Write-Host ('  没有需要更新的快捷方式' + $(if (-not $Shortcuts) { '（加 -Shortcuts 才会新建）' } else { '' })) }
    else {
        # 刷新系统图标缓存，让桌面 / 任务栏尽快显示新图标（失败也不影响使用）
        $ie4 = Join-Path $env:SystemRoot 'System32\ie4uinit.exe'
        if (Test-Path $ie4) { try { Start-Process -FilePath $ie4 -ArgumentList '-show' -WindowStyle Hidden -Wait -ErrorAction Stop } catch {} }
    }
}

# ---------- 5. 启动 ----------
if ($NoLaunch) {
    Step '[5/5] 已跳过启动 (-NoLaunch)'
} else {
    Step '[5/5] 启动新版程序 ...'
    $script:LaunchTried = $true
    try { Start-AppDetached $OutExe }
    catch { Fail "新版程序已覆盖到位，但启动失败：$($_.Exception.Message)`n  如果是杀毒软件拦截，请把 $OutExe 加入信任后自己双击启动。" }
}
Write-Host ''
if ($script:PackageFailed) { Write-Host '[注意] 检索器已部署，但本次没有生成新的安装升级程序（见上方红框）。' -ForegroundColor Red }
Write-Host '完成。配置与缓存数据文件未被编译脚本改动。' -ForegroundColor Green
Finish 0
