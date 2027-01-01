using System;
using System.Collections.Generic;

namespace WinTune
{
    public enum RiskLevel { Safe, Optional, Caution }
    public enum OsScope { All, Win10, Win11 }
    public enum EffectKind { Immediate, Explorer, Logoff, Reboot }

    public class RegEntry
    {
        public string Hive;      // HKCU / HKLM
        public string Path;
        public string Name;      // "" = default value
        public string Kind;      // DWORD / STRING / BINARY
        public string Optimized; // null = delete value
        public string Default;   // null = value absent by default
        // Absent value already behaves as optimized (system default is the
        // optimized state, e.g. game mode / admin shares / ClearType).
        public bool AbsentOptimized;
        // CleanupOnly: old policy residue that must stay absent in BOTH
        // directions (optimize deletes it, restore must not recreate it).
        // Absent = neutral for state (neither optimized nor default);
        // present = 自定义 so applying the item cleans it up.
        public bool CleanupOnly;
        // OnlyIfKeyExists: 键不存在时跳过写入/状态中性，不建空键
        // （MergeIDE 驱动服务键等，本机没有该驱动时不能冒充注册）。
        public bool OnlyIfKeyExists;
        public RegEntry(string hive, string path, string name, string kind, string opt, string def)
        { Hive = hive; Path = path; Name = name; Kind = kind; Optimized = opt; Default = def; }
    }

    public class TuneItem
    {
        public string Id, Module, Category, Name, Description, Presets;
        public RiskLevel Risk;
        public OsScope Os;
        public EffectKind Effect;
        public int MinBuild, MaxBuild; // 0 = no limit
        public string Command, CommandRestore;
        public int CommandTimeout; // seconds, 0 = default 120
        // Stateful command item: probe key for CmdState detection
        // (netsh/registry/WMI current value -> 已优化/默认/自定义).
        // null = one-shot command, no detectable state （勾选执行）.
        public string StateProbe;
        public bool DesktopOnly;
        public List<RegEntry> Entries = new List<RegEntry>();
        // 配置描述与执行分离：TuneItem 只描述，执行走 Core.TuneService
        // Explicitly irreversible even though a partial restore exists
        // (e.g. uninstall that cannot reinstall, overwriting an old value).
        public bool ForceIrreversible;
        public bool Irreversible
        {
            // Any command without a restore command is irreversible,
            // regardless of registry entries (entries roll back, the
            // command's side effects do not).
            get { return ForceIrreversible
                || (!string.IsNullOrEmpty(Command) && string.IsNullOrEmpty(CommandRestore)); }
        }
        public string RiskText { get { return Risk == RiskLevel.Safe ? "安全" : (Risk == RiskLevel.Optional ? "可选" : "谨慎"); } }
        public string OsText { get { return Os == OsScope.Win10 ? "Win10" : (Os == OsScope.Win11 ? "Win11" : "通用"); } }
        public string EffectText
        {
            get
            {
                if (Effect == EffectKind.Explorer) return "重启资源管理器";
                if (Effect == EffectKind.Logoff) return "注销后";
                if (Effect == EffectKind.Reboot) return "重启后";
                return "立即";
            }
        }
    }

    public static class Catalog
    {
        const string ADV = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string EXP = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string POL_EXP = @"Software\Policies\Microsoft\Windows\Explorer";
        const string CDM = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
        const string DESK = @"Control Panel\Desktop";
        const string MOUSE = @"Control Panel\Mouse";
        const string KB = @"Control Panel\Keyboard";
        const string PERSON = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        static RegEntry D(string hive, string path, string name, int opt, int? def)
        { return new RegEntry(hive, path, name, "DWORD", opt.ToString(), def.HasValue ? def.Value.ToString() : null); }
        static RegEntry S(string hive, string path, string name, string opt, string def)
        { return new RegEntry(hive, path, name, "STRING", opt, def); }
        static RegEntry B(string hive, string path, string name, string optHex, string defHex)
        { return new RegEntry(hive, path, name, "BINARY", optHex, defHex); }
        static TuneItem I(string id, string cat, string name, string desc, RiskLevel risk, OsScope os,
            EffectKind effect, string presets, params RegEntry[] entries)
        {
            TuneItem t = new TuneItem();
            t.Id = id; t.Module = "注册表优化"; t.Category = cat; t.Name = name; t.Description = desc;
            t.Risk = risk; t.Os = os; t.Effect = effect; t.Presets = presets;
            t.Entries.AddRange(entries);
            return t;
        }
        static TuneItem Min(TuneItem t, int build) { t.MinBuild = build; return t; }
        static TuneItem Lan(TuneItem t) { t.Module = "局域网共享修复"; return t; }
        static TuneItem Cmd(TuneItem t, string cmd, string restore) { t.Command = cmd; t.CommandRestore = restore; return t; }
        static TuneItem CmdT(TuneItem t, string cmd, string restore, int timeoutSec)
        { t.Command = cmd; t.CommandRestore = restore; t.CommandTimeout = timeoutSec; return t; }
        // 服务启/停等终态回读（sc start/stop 返回时可能还在 pending）：
        // mode=start-auto（改自动+启动）/start/stop/config-auto（只改自动）。
        static string SvcWaitCmd(string svc, string mode)
        {
            string ps = "$fail=@(); ";
            if (mode == "start-auto" || mode == "config-auto")
                ps += "& sc.exe config " + svc + " start= auto | Out-Null; "
                    + "if($LASTEXITCODE -ne 0){ $fail+=('" + svc + " 改自动退出码 '+$LASTEXITCODE) }; "
                    + "$v=(Get-ItemProperty -LiteralPath 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\" + svc
                    + "' -Name Start -ErrorAction SilentlyContinue).Start; "
                    + "if($v -ne 2){ $fail+=('" + svc + " Start 回读='+$v+' 应为 2') }; ";
            if (mode == "start-auto" || mode == "start")
                ps += "try{ $s=Get-Service -Name '" + svc + "' -ErrorAction Stop; "
                    + "if($s.Status -ne 'Running'){ Start-Service -Name '" + svc + "' -ErrorAction Stop }; "
                    + "$s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Running'){ $fail+=('" + svc + " 回读未运行') } } "
                    + "catch{ $fail+=('启 " + svc + ": '+$_.Exception.Message) }; ";
            if (mode == "stop")
                ps += "try{ $s=Get-Service -Name '" + svc + "' -ErrorAction Stop; "
                    + "if($s.Status -ne 'Stopped'){ Stop-Service -Name '" + svc + "' -Force -ErrorAction Stop }; "
                    + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Stopped'){ $fail+=('" + svc + " 回读未停止') } } "
                    + "catch{ $fail+=('停 " + svc + ": '+$_.Exception.Message) }; ";
            ps += "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }
        static TuneItem Svc(string id, string name, string desc, string svc, int defStart)
        { return Svc(id, name, desc, svc, defStart, "lanfix"); }
        static TuneItem Svc(string id, string name, string desc, string svc, int defStart, string presets)
        {
            TuneItem t;
            if (defStart == 2)
            {
                // Default already auto: an entry with Optimized==Default would
                // always read 已优化 and the start command would never run.
                // Command-only item; restore re-asserts auto, never stops it.
                t = I(id, "共享服务", name, desc + "（默认已是自动启动，本项确保自动并立即启动；还原时不停止服务。）",
                    RiskLevel.Safe, OsScope.All, EffectKind.Immediate, presets);
                // 等终态回读 Auto|Running，已运行时不假失败（旧 sc
                // start 返回 1056 靠吞退出码，pending 时又假成功）。
                t.Command = SvcWaitCmd(svc, "start-auto");
                t.CommandRestore = SvcWaitCmd(svc, "config-auto");
            }
            else
            {
                t = I(id, "共享服务", name, desc + "（还原时恢复手动启动并停止服务。）",
                    RiskLevel.Safe, OsScope.All, EffectKind.Immediate, presets,
                    D("HKLM", @"SYSTEM\CurrentControlSet\Services\" + svc, "Start", 2, defStart));
                // 同上：启动/停止都等终态回读，探针再验 Auto|Running。
                t.Command = SvcWaitCmd(svc, "start");
                t.CommandRestore = SvcWaitCmd(svc, "stop");
            }
            // 共享服务统一挂 svc_auto 探针（含带 Start 条目的手动默认
            // 服务）：已优化 = 自动启动且正在运行，只看 Start 值会把
            // 「自动但已停止」误报已优化、启动失败也假通过。
            t.StateProbe = "svc_auto:" + svc;
            t.Module = "局域网共享修复";
            return t;
        }
        static TuneItem Irr(TuneItem t) { t.ForceIrreversible = true; return t; }
        static TuneItem Probe(TuneItem t, string probe) { t.StateProbe = probe; return t; }
        static RegEntry Abs(RegEntry e) { e.AbsentOptimized = true; return e; }
        // Old policy residue: delete on optimize, never recreate on restore.
        static RegEntry DelPol(string hive, string path, string name)
        { RegEntry e = new RegEntry(hive, path, name, "DWORD", null, null);
          e.AbsentOptimized = true; e.CleanupOnly = true; return e; }
        static TuneItem Dsk(TuneItem t) { t.DesktopOnly = true; return t; }
        // 桌面用户 SID（SysDetect 按本会话 explorer 判定）：PS 命令
        // 不能取「第一个 explorer」——多用户/RDP 下那可能是别人桌面，
        // 会改到其他用户的 ShellState/Edge 配置。SID 只含 S-数字-，
        // 校验后才拼进脚本；拿不到时退回当前账户，不猜别人。
        static string SidAssign()
        {
            string sid = Reg.Sys != null ? Reg.Sys.UserSid : null;
            if (sid != null && System.Text.RegularExpressions.Regex.IsMatch(
                    sid, @"^S-[0-9-]+$"))
                return "$sid='" + sid + "'; ";
            return "$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value; ";
        }

        public static List<TuneItem> All()
        {
            List<TuneItem> L = new List<TuneItem>();
            RiskLevel SF = RiskLevel.Safe, OP = RiskLevel.Optional, CA = RiskLevel.Caution;
            OsScope A = OsScope.All, W10 = OsScope.Win10, W11 = OsScope.Win11;
            EffectKind IM = EffectKind.Immediate, EX = EffectKind.Explorer, LO = EffectKind.Logoff, RB = EffectKind.Reboot;

            // ---------- 资源管理器 ----------
            L.Add(I("exp_ext", "资源管理器", "显示文件扩展名", "显示 .exe/.txt 等后缀，防双扩展名伪装文件。", SF, A, EX, "conservative,privacy,gaming", D("HKCU", ADV, "HideFileExt", 0, 1)));
            L.Add(I("exp_hidden", "资源管理器", "显示隐藏文件", "显示被标记为隐藏的文件和文件夹。", SF, A, EX, "conservative", D("HKCU", ADV, "Hidden", 1, 2)));
            L.Add(I("exp_superhidden", "资源管理器", "显示受保护的操作系统文件", "显示系统关键文件，误删有风险，只建议排查时开。", CA, A, EX, "", D("HKCU", ADV, "ShowSuperHidden", 1, 0)));
            L.Add(I("exp_launchto", "资源管理器", "打开资源管理器定位到「此电脑」", "Win+E 直接打开此电脑，而不是快速访问/主页。", SF, A, IM, "conservative,gaming", D("HKCU", EXP, "LaunchTo", 1, 2)));
            L.Add(I("exp_nav_expand", "资源管理器", "导航窗格展开到当前文件夹", "左侧导航自动展开并定位当前目录。", OP, A, EX, "", D("HKCU", ADV, "NavPaneExpandToCurrentFolder", 1, 0)));
            L.Add(I("exp_nav_all", "资源管理器", "导航窗格显示全部文件夹", "导航窗格显示桌面、回收站等全部入口。", OP, A, EX, "", D("HKCU", ADV, "NavPaneShowAllFolders", 1, 0)));
            L.Add(I("exp_fullpath", "资源管理器", "标题栏显示完整路径", "文件夹窗口标题显示完整路径。", SF, A, EX, "conservative", D("HKCU", EXP + @"\CabinetState", "FullPath", 1, 0)));
            L.Add(I("exp_no_frequent", "资源管理器", "关闭快速访问常用文件夹记录", "快速访问不再显示常用文件夹。", SF, A, EX, "conservative,privacy", D("HKCU", EXP, "ShowFrequent", 0, 1)));
            L.Add(I("exp_no_recent", "资源管理器", "关闭快速访问最近文件记录", "快速访问不再显示最近使用的文件。", SF, A, EX, "conservative,privacy", D("HKCU", EXP, "ShowRecent", 0, 1)));
            L.Add(I("exp_no_sync_notice", "资源管理器", "关闭同步提供程序通知", "关掉资源管理器里的 OneDrive 等推广提示。", SF, A, EX, "conservative,privacy", D("HKCU", ADV, "ShowSyncProviderNotifications", 0, 1)));
            L.Add(I("exp_empty_drives", "资源管理器", "显示空驱动器", "显示没有介质的读卡器/光驱盘符。", OP, A, EX, "", D("HKCU", ADV, "HideDrivesWithNoMedia", 0, 1)));
            L.Add(I("exp_checkbox", "资源管理器", "复选框选择文件", "文件图标旁显示复选框，方便多选。", OP, A, EX, "", D("HKCU", ADV, "AutoCheckSelect", 1, 0)));
            L.Add(I("exp_compact", "资源管理器", "紧凑视图（减小行距）", "Win11 资源管理器行距变紧凑，一屏显示更多。", OP, W11, EX, "", D("HKCU", ADV, "UseCompactMode", 1, 0)));
            L.Add(I("exp_always_menu", "资源管理器", "始终显示菜单栏", "始终显示文件/编辑等经典菜单栏。", OP, A, EX, "", D("HKCU", ADV, "AlwaysShowMenus", 1, 0)));
            L.Add(I("exp_separate_proc", "资源管理器", "独立进程打开文件夹窗口", "每个文件夹窗口独立进程，一个崩溃不拖垮全部，内存占用略增。", OP, A, LO, "", D("HKCU", ADV, "SeparateProcess", 1, 0)));
            L.Add(I("exp_persist", "资源管理器", "登录时恢复上次文件夹窗口", "重启/注销后自动恢复之前打开的文件夹。", OP, A, LO, "", D("HKCU", ADV, "PersistBrowsers", 1, 0)));
            L.Add(I("exp_no_infotip", "资源管理器", "关闭文件悬停提示", "鼠标悬停文件不再弹出信息提示。", OP, A, EX, "", D("HKCU", ADV, "ShowInfoTip", 0, 1)));
            L.Add(I("exp_icons_only", "资源管理器", "只显示图标不显示缩略图", "图片/视频只显示通用图标，打开大文件夹更快。", OP, A, EX, "gaming", D("HKCU", ADV, "IconsOnly", 1, 0), DelPol("HKCU", POL_EXP, "DisableThumbsDBOnNetworkFolders")));
            L.Add(I("exp_thumb_quality", "资源管理器", "缩略图质量设为最高", "缩略图按 100% 质量生成，缓存体积略增。", OP, A, EX, "", D("HKCU", EXP, "ThumbnailQuality", 100, null)));
            L.Add(I("exp_icon_cache", "资源管理器", "增大图标缓存", "图标缓存上限提高到 4096，减少图标白板/重载。", OP, A, LO, "", S("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "Max Cached Icons", "4096", null)));
            L.Add(I("exp_folder_sniff", "资源管理器", "关闭文件夹类型自动嗅探", "所有文件夹按通用类型打开，解决下载目录等打开慢。", OP, A, EX, "conservative,gaming",
                S("HKCU", @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell", "FolderType", "NotSpecified", null)));
            L.Add(I("exp_no_share_wizard", "资源管理器", "关闭共享向导", "共享时使用高级共享界面。", OP, A, EX, "", D("HKCU", ADV, "SharingWizardOn", 0, 1)));
            L.Add(I("exp_encrypt_color", "资源管理器", "加密/压缩文件彩色显示", "NTFS 加密显示绿色、压缩显示蓝色。", OP, A, EX, "", D("HKCU", ADV, "ShowEncryptCompressedColor", 1, 0)));
            L.Add(I("exp_preview_handlers", "资源管理器", "预览窗格显示预览处理程序", "预览窗格可预览文档内容。", OP, A, EX, "", D("HKCU", ADV, "ShowPreviewHandlers", 1, 0)));
            L.Add(Probe(Cmd(I("exp_confirm_delete", "资源管理器", "删除文件时显示确认对话框", "按 Delete 删除前先确认，防误删。改回收站属性普通设置（ShellState）并删除旧策略残留。还原时关闭确认。", OP, A, EX, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; " + SidAssign() + "$root=\"Registry::HKEY_USERS\\$sid\"; Remove-ItemProperty -LiteralPath ($root+'\\Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer') -Name ConfirmFileDelete -ErrorAction SilentlyContinue; $k=$root+'\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer'; $b=(Get-ItemProperty -LiteralPath $k -Name ShellState -ErrorAction Stop).ShellState; if($b.Length -lt 5){ Write-Output 'ShellState 长度异常'; exit 1 }; $b[4]=$b[4] -band (-bnot 4); Set-ItemProperty -LiteralPath $k -Name ShellState -Value $b -Type Binary; $v=(Get-ItemProperty -LiteralPath $k -Name ShellState).ShellState; Write-Output ('ShellState[4]='+[int]$v[4]); exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; " + SidAssign() + "$root=\"Registry::HKEY_USERS\\$sid\"; Remove-ItemProperty -LiteralPath ($root+'\\Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer') -Name ConfirmFileDelete -ErrorAction SilentlyContinue; $k=$root+'\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer'; $b=(Get-ItemProperty -LiteralPath $k -Name ShellState -ErrorAction Stop).ShellState; if($b.Length -lt 5){ Write-Output 'ShellState 长度异常'; exit 1 }; $b[4]=$b[4] -bor 4; Set-ItemProperty -LiteralPath $k -Name ShellState -Value $b -Type Binary; $v=(Get-ItemProperty -LiteralPath $k -Name ShellState).ShellState; Write-Output ('ShellState[4]='+[int]$v[4]); exit 0\""), "shellstate_confirm"));
            L.Add(I("exp_hide_gallery", "资源管理器", "隐藏导航窗格「图库」", "Win11 导航窗格不再显示图库。", OP, W11, EX, "",
                D("HKCU", @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", "IsPinnedToNameSpaceTree", 0, 1)));
            L.Add(I("exp_hide_home", "资源管理器", "隐藏导航窗格「主页」", "Win11 导航窗格不再显示主页。", OP, W11, EX, "",
                D("HKCU", @"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", "IsPinnedToNameSpaceTree", 0, 1)));
            L.Add(I("exp_hide_onedrive_nav", "资源管理器", "隐藏导航窗格 OneDrive", "导航窗格不再显示 OneDrive 入口（不卸载 OneDrive）。", OP, A, EX, "privacy",
                D("HKCU", @"Software\Classes\CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}", "System.IsPinnedToNameSpaceTree", 0, 1)));

            // ---------- 右键菜单 ----------
            L.Add(I("ctx_classic", "右键菜单", "恢复经典完整右键菜单", "Win11 右键直接显示完整菜单，不再要点「显示更多选项」。", OP, W11, EX, "conservative",
                S("HKCU", @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", "", null)));
            L.Add(I("ctx_menu_delay", "右键菜单", "菜单弹出延迟调低", "菜单延迟 400ms 降到 100ms，响应更快又不易误触。", SF, A, LO, "conservative,gaming",
                S("HKCU", DESK, "MenuShowDelay", "100", "400")));
            L.Add(I("ctx_notepad", "右键菜单", "右键添加「用记事本打开」", "任意文件右键可用记事本打开。", OP, A, IM, "",
                S("HKCU", @"Software\Classes\*\shell\WinTuneNotepad", "", "用记事本打开", null),
                S("HKCU", @"Software\Classes\*\shell\WinTuneNotepad\command", "", "notepad.exe \"%1\"", null)));
            L.Add(I("ctx_powershell_here", "右键菜单", "右键添加「在此处打开 PowerShell」", "文件夹及空白处右键打开 PowerShell 并定位到当前目录。", OP, A, IM, "",
                S("HKCU", @"Software\Classes\Directory\shell\WinTunePS", "", "在此处打开 PowerShell", null),
                S("HKCU", @"Software\Classes\Directory\shell\WinTunePS\command", "", "cmd.exe /c pushd \"%V\" && powershell.exe -NoExit", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\WinTunePS", "", "在此处打开 PowerShell", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\WinTunePS\command", "", "cmd.exe /c pushd \"%V\" && powershell.exe -NoExit", null)));
            L.Add(I("ctx_cmd_here", "右键菜单", "右键添加「在此处打开命令提示符」", "文件夹及空白处右键打开 cmd 并定位到当前目录。", OP, A, IM, "",
                S("HKCU", @"Software\Classes\Directory\shell\WinTuneCmd", "", "在此处打开命令提示符", null),
                S("HKCU", @"Software\Classes\Directory\shell\WinTuneCmd\command", "", "cmd.exe /s /k pushd \"%V\"", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\WinTuneCmd", "", "在此处打开命令提示符", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\WinTuneCmd\command", "", "cmd.exe /s /k pushd \"%V\"", null)));

            // ---------- 任务栏/开始/搜索 ----------
            L.Add(I("tb_align_left", "任务栏/开始/搜索", "任务栏图标靠左对齐", "Win11 任务栏恢复靠左。", OP, W11, EX, "", D("HKCU", ADV, "TaskbarAl", 0, 1)));
            L.Add(I("tb_hide_widgets", "任务栏/开始/搜索", "隐藏小组件按钮", "隐藏任务栏小组件/资讯入口。写普通配置键并删除旧策略残留。", SF, W11, EX, "conservative,privacy",
                D("HKCU", ADV, "TaskbarDa", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Dsh", "AllowNewsAndInterests")));
            L.Add(I("tb_hide_chat", "任务栏/开始/搜索", "隐藏聊天按钮", "隐藏任务栏 Teams 聊天图标。", SF, W11, EX, "conservative,privacy", D("HKCU", ADV, "TaskbarMn", 0, 1)));
            L.Add(I("tb_hide_news", "任务栏/开始/搜索", "关闭资讯和兴趣", "关闭 Win10 任务栏资讯和兴趣。", SF, W10, EX, "conservative,privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Feeds", "ShellFeedsTaskbarViewMode", 2, 0)));
            L.Add(I("tb_search_hide", "任务栏/开始/搜索", "隐藏任务栏搜索框", "任务栏不显示搜索框/图标，Win+S 仍可搜索。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 0, 2)));
            L.Add(I("tb_search_icon", "任务栏/开始/搜索", "任务栏搜索只显示图标", "搜索框收成一个图标，省任务栏空间。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 1, 2)));
            L.Add(I("tb_hide_taskview", "任务栏/开始/搜索", "隐藏任务视图按钮", "隐藏任务栏任务视图图标，Win+Tab 仍可用。", OP, A, EX, "", D("HKCU", ADV, "ShowTaskViewButton", 0, 1)));
            L.Add(I("tb_hide_people", "任务栏/开始/搜索", "隐藏 People 图标", "隐藏 Win10 任务栏联系人图标。", SF, W10, EX, "conservative", D("HKCU", ADV, "PeopleBand", 0, 1)));
            L.Add(I("tb_no_combine", "任务栏/开始/搜索", "任务栏按钮从不合并", "每个窗口单独占一个任务栏按钮并显示标题。与「任务栏始终合并」互斥，二选一。", OP, A, EX, "", D("HKCU", ADV, "TaskbarGlomLevel", 2, 0)));
            L.Add(I("tb_seconds", "任务栏/开始/搜索", "任务栏时钟显示秒数", "系统托盘时钟显示到秒。", OP, A, EX, "", D("HKCU", ADV, "ShowSecondsInSystemClock", 1, 0)));
            L.Add(I("tb_tray_all", "任务栏/开始/搜索", "托盘图标全部显示", "系统托盘图标不再折叠到溢出区。", OP, A, EX, "", D("HKCU", EXP, "EnableAutoTray", 0, 1)));
            L.Add(I("tb_end_task", "任务栏/开始/搜索", "任务栏右键「结束任务」", "右键任务栏图标可直接结束任务（Win11 23H2+）。", OP, W11, EX, "",
                D("HKCU", ADV + @"\TaskbarDeveloperSettings", "TaskbarEndTask", 1, 0)));
            L.Add(I("tb_oled_transparency", "任务栏/开始/搜索", "任务栏更高透明度", "开启任务栏 OLED 透明效果。", OP, A, EX, "", D("HKCU", ADV, "UseOLEDTaskbarTransparency", 1, 0)));
            L.Add(I("start_no_recommend", "任务栏/开始/搜索", "开始菜单关闭推荐内容", "Win11 开始菜单不显示推荐的文件和应用。", SF, W11, EX, "conservative,privacy",
                D("HKCU", ADV, "Start_IrisRecommendations", 0, 1)));
            L.Add(I("start_more_pins", "任务栏/开始/搜索", "开始菜单更多固定项布局", "Win11 开始菜单固定区占更多行。", OP, W11, EX, "", D("HKCU", ADV, "Start_Layout", 1, 0)));
            L.Add(I("start_no_track_docs", "任务栏/开始/搜索", "关闭最近打开文档跟踪", "开始菜单和跳转列表不再记录最近文档。", SF, A, EX, "privacy", D("HKCU", ADV, "Start_TrackDocs", 0, 1), DelPol("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRecentDocsHistory")));
            L.Add(I("start_no_track_progs", "任务栏/开始/搜索", "关闭最常用应用跟踪", "开始菜单不再按使用频率排应用。", OP, A, EX, "privacy", D("HKCU", ADV, "Start_TrackProgs", 0, 1)));
            L.Add(I("start_no_account_notice", "任务栏/开始/搜索", "关闭开始菜单账户通知", "开始菜单不再弹账户相关推广通知。", SF, W11, EX, "conservative,privacy",
                D("HKCU", ADV, "Start_AccountNotifications", 0, 1)));
            // 搜索权限页（隐私和安全性>搜索）组织管理提示来源：旧版写的
            // EnableDynamicContentInWSB（搜索要点策略）/DisableSearchHistory
            // （搜索历史策略）等策略值只要存在就显示提示，之前 DelPol
            // 只删了 DisableSearchBoxSuggestions 一项，残留清不掉。
            // 现普通键保持关闭（Bing/搜索要点/搜索历史），策略残留全删；
            // 残留存在时状态显示自定义，勾选优化即可清掉。
            L.Add(I("search_no_web", "任务栏/开始/搜索", "搜索关闭联网结果", "开始菜单搜索不再联网搜 Bing，只搜本机（同时关闭搜索框建议、搜索要点、搜索历史与云内容搜索）。写普通配置键并删除旧策略残留（含 AllowSearchToUseLocation/ConnectedSearch/AllowCloudSearch 等）；本地策略清完搜索页仍提示组织管理，多为微软账户云端/家庭管理，见组织清理页检测残留的搜索页专项。", SF, A, EX, "conservative,privacy",
                DelPol("HKCU", POL_EXP, "DisableSearchBoxSuggestions"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions"),
                DelPol("HKCU", POL_EXP, "DisableSearchHistory"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchHistory"),
                DelPol("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "DisableSearchHistory"),
                DelPol("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "DisableSearchHistory"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCloudSearch"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "AllowCloudSearch"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowSearchToUseLocation"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "AllowSearchToUseLocation"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "AllowCortana"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortanaAboveLock"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "AllowCortanaAboveLock"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchPrivacy"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchPrivacy"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWebOverMeteredConnections"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWebOverMeteredConnections"),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsMSACloudSearchEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsAADCloudSearchEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsWebSuggestionsEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDeviceSearchHistoryEnabled", 0, 1)));
            L.Add(I("alttab_no_edge", "任务栏/开始/搜索", "Alt+Tab 不显示 Edge 标签页", "Alt+Tab 只切换窗口，不混入浏览器标签。", OP, A, IM, "", D("HKCU", ADV, "MultiTaskingAltTabFilter", 3, 0)));
            L.Add(I("snap_no_assist", "任务栏/开始/搜索", "关闭贴靠辅助", "窗口贴边后不再弹出贴靠候选。", OP, A, IM, "", D("HKCU", ADV, "SnapAssist", 0, 1)));
            L.Add(I("no_aero_shake", "任务栏/开始/搜索", "关闭窗口摇晃最小化", "拖动窗口摇晃不再最小化其它窗口。", OP, A, IM, "gaming", D("HKCU", ADV, "DisallowShaking", 1, 0)));

            // ---------- 桌面/窗口/外观 ----------
            L.Add(I("desk_hide_icons", "桌面/窗口/外观", "隐藏桌面图标", "桌面不显示任何图标（文件还在桌面文件夹）。", OP, A, EX, "", D("HKCU", ADV, "HideIcons", 1, 0)));
            L.Add(I("desk_icon_spacing", "桌面/窗口/外观", "桌面图标间距加大", "桌面图标横向间距加大，排布更疏。", OP, A, LO, "",
                S("HKCU", DESK + @"\WindowMetrics", "IconSpacing", "-1500", "-1125"),
                S("HKCU", DESK + @"\WindowMetrics", "IconVerticalSpacing", "-1500", "-1125")));
            L.Add(I("desk_no_shortcut_suffix", "桌面/窗口/外观", "新建快捷方式不加「- 快捷方式」后缀", "新建快捷方式直接用原名。", OP, A, EX, "",
                S("HKCU", EXP + @"\NamingTemplates", "ShortcutNameTemplate", "%s.lnk", null)));
            L.Add(I("ui_dark", "桌面/窗口/外观", "深色模式（系统+应用）", "系统界面和应用都切换深色。", OP, A, IM, "",
                D("HKCU", PERSON, "AppsUseLightTheme", 0, 1), D("HKCU", PERSON, "SystemUsesLightTheme", 0, 1)));
            L.Add(I("ui_no_transparency", "桌面/窗口/外观", "关闭透明效果", "关闭亚克力透明，低配机器更流畅。", OP, A, IM, "gaming", D("HKCU", PERSON, "EnableTransparency", 0, 1)));
            L.Add(I("ui_color_prevalence", "桌面/窗口/外观", "强调色用于任务栏和标题栏", "任务栏、开始菜单、窗口标题栏使用强调色。", OP, A, IM, "",
                D("HKCU", PERSON, "ColorPrevalence", 1, 0),
                D("HKCU", @"Software\Microsoft\Windows\DWM", "ColorPrevalence", 1, 0)));
            L.Add(I("ui_visual_perf", "桌面/窗口/外观", "视觉效果调整为最佳性能", "关闭大部分窗口动画与特效，换取响应速度。", OP, A, LO, "gaming",
                D("HKCU", EXP + @"\VisualEffects", "VisualFXSetting", 2, 0)));
            L.Add(I("ui_no_taskbar_anim", "桌面/窗口/外观", "关闭任务栏动画", "任务栏按钮不再播放动画。", OP, A, EX, "gaming", D("HKCU", ADV, "TaskbarAnimations", 0, 1)));
            L.Add(I("ui_no_drag_full", "桌面/窗口/外观", "拖动窗口只显示轮廓", "拖动时不实时渲染窗口内容，低配更跟手。", OP, A, IM, "", S("HKCU", DESK, "DragFullWindows", "0", "1")));
            L.Add(I("ui_scrollbar_wide", "桌面/窗口/外观", "滚动条加宽", "滚动条宽度加大，更容易拖。", OP, A, LO, "",
                S("HKCU", DESK + @"\WindowMetrics", "ScrollWidth", "-375", "-255"),
                S("HKCU", DESK + @"\WindowMetrics", "ScrollHeight", "-375", "-255")));
            L.Add(I("ui_hover_time", "桌面/窗口/外观", "鼠标悬停延迟调低", "悬停触发时间 400ms 降到 100ms。", OP, A, LO, "gaming", S("HKCU", MOUSE, "MouseHoverTime", "100", "400")));
            L.Add(I("ui_wallpaper_quality", "桌面/窗口/外观", "壁纸 JPEG 质量设为最高", "设置壁纸时不再压缩到 85% 质量。", OP, A, LO, "", D("HKCU", DESK, "JPEGImportQuality", 100, null)));
            L.Add(I("ui_cleartype", "桌面/窗口/外观", "启用 ClearType 字体平滑", "开启字体平滑与 ClearType 渲染。系统默认即开启，本项用于修复被改掉的值；还原时删除显式值、恢复系统默认。", SF, A, LO, "conservative",
                Abs(S("HKCU", DESK, "FontSmoothing", "2", null)), Abs(D("HKCU", DESK, "FontSmoothingType", 2, null))));
            // ---------- 鼠标/键盘/输入 ----------
            L.Add(I("mouse_no_accel", "鼠标/键盘/输入", "关闭鼠标加速", "关闭「提高指针精确度」，指针移动与手部 1:1，游戏必备。", OP, A, IM, "gaming",
                S("HKCU", MOUSE, "MouseSpeed", "0", "1"),
                S("HKCU", MOUSE, "MouseThreshold1", "0", "6"),
                S("HKCU", MOUSE, "MouseThreshold2", "0", "10")));
            L.Add(I("mouse_snap_default", "鼠标/键盘/输入", "指针自动吸附默认按钮", "对话框弹出时指针自动移到默认按钮。", OP, A, IM, "", S("HKCU", MOUSE, "SnapToDefaultButton", "1", "0")));
            L.Add(I("mouse_dblclick_fast", "鼠标/键盘/输入", "双击速度加快", "双击间隔判定从 500ms 改为 400ms。", OP, A, IM, "", S("HKCU", MOUSE, "DoubleClickSpeed", "400", "500")));
            L.Add(I("mouse_drag_threshold", "鼠标/键盘/输入", "拖动阈值加大（防误拖）", "按住移动 10px 才判定拖动，减少误拖文件。", OP, A, IM, "",
                S("HKCU", DESK, "DragWidth", "10", "4"), S("HKCU", DESK, "DragHeight", "10", "4")));
            L.Add(I("kb_repeat_fast", "鼠标/键盘/输入", "键盘重复延迟最小、速度最快", "长按按键响应更快，删字/移动光标更跟手。", OP, A, IM, "gaming",
                S("HKCU", KB, "KeyboardDelay", "0", "1"), S("HKCU", KB, "KeyboardSpeed", "31", null)));
            L.Add(I("kb_numlock_on", "鼠标/键盘/输入", "开机自动开启 NumLock", "登录后小键盘默认开启。", OP, A, RB, "", S("HKCU", KB, "InitialKeyboardIndicators", "2", "0")));
            L.Add(I("kb_no_sticky_hotkey", "鼠标/键盘/输入", "关闭粘滞键快捷键", "连按 Shift 不再弹出粘滞键提示。", OP, A, IM, "gaming",
                S("HKCU", @"Control Panel\Accessibility\StickyKeys", "Flags", "506", "510")));
            L.Add(I("kb_no_filter_hotkey", "鼠标/键盘/输入", "关闭筛选键快捷键", "长按 Shift 不再弹出筛选键提示。", OP, A, IM, "gaming",
                S("HKCU", @"Control Panel\Accessibility\Keyboard Response", "Flags", "122", "126")));
            L.Add(I("kb_no_toggle_hotkey", "鼠标/键盘/输入", "关闭切换键快捷键", "长按 NumLock 不再弹出切换键提示。", OP, A, IM, "gaming",
                S("HKCU", @"Control Panel\Accessibility\ToggleKeys", "Flags", "58", "62")));
            L.Add(Irr(I("kb_caps_to_ctrl", "鼠标/键盘/输入", "CapsLock 改为 Ctrl", "键位重映射，重启生效。不可逆/覆盖原值：会覆盖已有的 Scancode Map 自定义映射，还原时直接删除映射（原映射只能从应用前备份恢复）。", CA, A, RB, "",
                B("HKLM", @"SYSTEM\CurrentControlSet\Control\Keyboard Layout", "Scancode Map",
                  "0000000000000000020000001D003A0000000000", null))));
            L.Add(I("input_printscreen_snip", "鼠标/键盘/输入", "PrintScreen 打开截图工具", "按 PrintScreen 直接区域截图。", OP, A, IM, "", D("HKCU", KB, "PrintScreenKeyForSnippingEnabled", 1, 0)));
            L.Add(I("input_clipboard_history", "鼠标/键盘/输入", "启用剪贴板历史", "Win+V 查看剪贴板历史。", OP, A, IM, "", D("HKCU", @"Software\Microsoft\Clipboard", "EnableClipboardHistory", 1, 0)));

            // ---------- 锁屏/登录/通知/声音/区域 ----------
            L.Add(I("notify_duration", "锁屏/登录/通知", "通知横幅显示更久", "通知停留时间延长到 10 秒。", OP, A, IM, "",
                D("HKCU", @"Control Panel\Accessibility", "MessageDuration", 10, 5)));
            L.Add(I("sound_no_startup", "锁屏/登录/通知", "关闭开机声音", "开机不再播放启动声音。", OP, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\BootAnimation", "DisableStartupSound", 1, 0)));
            L.Add(I("region_24h", "锁屏/登录/通知", "24 小时制时间", "系统时间使用 24 小时制 HH:mm:ss。", OP, A, LO, "",
                S("HKCU", @"Control Panel\International", "iTime", "1", "0"),
                S("HKCU", @"Control Panel\International", "sTimeFormat", "HH:mm:ss", "H:mm:ss")));
            L.Add(I("region_date_iso", "锁屏/登录/通知", "日期格式 yyyy-MM-dd", "短日期使用年-月-日格式。", OP, A, LO, "",
                S("HKCU", @"Control Panel\International", "sShortDate", "yyyy-MM-dd", "yyyy/M/d")));

            // ---------- 推广内容 ----------
            L.Add(I("promo_cdm_off", "推广内容", "关闭建议内容与推广（整组）", "关闭开始/锁屏/设置里的建议、推广、静默安装建议应用、技巧提示。", SF, A, EX, "conservative,privacy",
                D("HKCU", CDM, "SubscribedContent-338387Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-338388Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-338389Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-338393Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-353694Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-353696Enabled", 0, 1),
                D("HKCU", CDM, "SubscribedContent-353698Enabled", 0, 1),
                D("HKCU", CDM, "SilentInstalledAppsEnabled", 0, 1),
                D("HKCU", CDM, "SystemPaneSuggestionsEnabled", 0, 1),
                D("HKCU", CDM, "SoftLandingEnabled", 0, 1),
                D("HKCU", CDM, "RotatingLockScreenEnabled", 0, 1),
                D("HKCU", CDM, "RotatingLockScreenOverlayEnabled", 0, 1)));
            L.Add(I("promo_no_scoobe", "推广内容", "关闭「完成设置」提示", "不再弹出完成设备设置/欢迎体验通知。", SF, A, IM, "conservative,privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0, 1)));
            L.Add(I("promo_no_consumer", "推广内容", "关闭消费者功能推广", "关闭静默安装推广应用与建议内容（普通配置键，并删除旧策略残留）。已装推广应用不卸载。还原时恢复默认。", OP, A, RB, "privacy",
                D("HKCU", CDM, "ContentDeliveryAllowed", 0, 1),
                D("HKCU", CDM, "SilentInstalledAppsEnabled", 0, 1),
                D("HKCU", CDM, "OemPreInstalledAppsEnabled", 0, 1),
                D("HKCU", CDM, "PreInstalledAppsEnabled", 0, 1),
                D("HKCU", CDM, "PreInstalledAppsEverEnabled", 0, 1),
                D("HKCU", CDM, "SubscribedContentEnabled", 0, 1),
                D("HKCU", CDM, "SystemPaneSuggestionsEnabled", 0, 1),
                D("HKCU", CDM, "SoftLandingEnabled", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures")));
            L.Add(Probe(Cmd(I("promo_edge_sidebar", "推广内容", "关闭 Edge 侧边栏", "关闭 Edge 侧边栏（改 Edge 配置文件普通设置，并删除旧策略残留）。执行前需关闭 Edge，配置文件自动备份 .wintune.bak。还原时重新开启。", OP, A, RB, "privacy"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name HubsSidebarEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Get-ChildItem -LiteralPath $ud -Directory | Where-Object {$_.Name -eq 'Default' -or $_.Name -like 'Profile*'} | ForEach-Object { Join-Path $_.FullName 'Preferences' } | Where-Object { Test-Path -LiteralPath $_ }); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.browser){$j|Add-Member -NotePropertyName browser -NotePropertyValue ([pscustomobject]@{})}; $j.browser.show_hub_apps_tower=$false; if($j.browser.PSObject.Properties['show_hub_apps_tower_pinned']){$j.browser.show_hub_apps_tower_pinned=$false}; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name HubsSidebarEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Get-ChildItem -LiteralPath $ud -Directory | Where-Object {$_.Name -eq 'Default' -or $_.Name -like 'Profile*'} | ForEach-Object { Join-Path $_.FullName 'Preferences' } | Where-Object { Test-Path -LiteralPath $_ }); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.browser){$j|Add-Member -NotePropertyName browser -NotePropertyValue ([pscustomobject]@{})}; $j.browser.show_hub_apps_tower=$true; if($j.browser.PSObject.Properties['show_hub_apps_tower_pinned']){$j.browser.show_hub_apps_tower_pinned=$true}; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\""), "edge_pref:sidebar"));
            L.Add(Probe(Cmd(I("promo_edge_boost", "推广内容", "关闭 Edge 启动加速", "关闭 Edge 启动加速（改 Edge 配置文件普通设置，并删除旧策略残留）。执行前需关闭 Edge，配置文件自动备份 .wintune.bak。还原时重新开启。", OP, A, RB, "gaming"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name StartupBoostEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Get-ChildItem -LiteralPath $ud -Directory | Where-Object {$_.Name -eq 'Default' -or $_.Name -like 'Profile*'} | ForEach-Object { Join-Path $_.FullName 'Preferences' } | Where-Object { Test-Path -LiteralPath $_ }); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.startup_boost){$j|Add-Member -NotePropertyName startup_boost -NotePropertyValue ([pscustomobject]@{})}; $j.startup_boost.enabled=$false; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name StartupBoostEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Get-ChildItem -LiteralPath $ud -Directory | Where-Object {$_.Name -eq 'Default' -or $_.Name -like 'Profile*'} | ForEach-Object { Join-Path $_.FullName 'Preferences' } | Where-Object { Test-Path -LiteralPath $_ }); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.startup_boost){$j|Add-Member -NotePropertyName startup_boost -NotePropertyValue ([pscustomobject]@{})}; $j.startup_boost.enabled=$true; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\""), "edge_pref:boost"));
            L.Add(Probe(Cmd(I("promo_edge_background", "推广内容", "关闭 Edge 后台运行", "Edge 关闭后不在后台常驻（改 Edge Local State 普通设置，并删除旧策略残留）。执行前需关闭 Edge，配置文件自动备份 .wintune.bak。还原时重新开启。", OP, A, RB, "gaming"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name BackgroundModeEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Join-Path $ud 'Local State'); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.background_mode){$j|Add-Member -NotePropertyName background_mode -NotePropertyValue ([pscustomobject]@{})}; $j.background_mode.enabled=$false; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; if(Get-Process msedge -ErrorAction SilentlyContinue){ Write-Output 'Edge 正在运行，请先关闭 Edge 再执行'; exit 1 }; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name BackgroundModeEnabled -ErrorAction SilentlyContinue; " + SidAssign() + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid)).ProfileImagePath; $ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; $files=@(Join-Path $ud 'Local State'); if($files.Count -eq 0){ Write-Output '未找到 Edge 配置文件'; exit 1 }; foreach($f in $files){ if(-not (Test-Path -LiteralPath ($f+'.wintune.bak'))){ Copy-Item -LiteralPath $f -Destination ($f+'.wintune.bak') }; $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; if(-not $j.background_mode){$j|Add-Member -NotePropertyName background_mode -NotePropertyValue ([pscustomobject]@{})}; $j.background_mode.enabled=$true; [IO.File]::WriteAllText($f, ($j | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false))); Write-Output ('已更新 '+$f) }; exit 0\""), "edge_pref:background"));
            L.Add(I("promo_no_copilot", "推广内容", "隐藏 Copilot 任务栏按钮", "隐藏任务栏 Copilot 按钮并删除旧策略残留（普通配置键）。不卸载 Copilot 应用、Edge 内 Copilot 不受影响。", OP, W11, EX, "privacy",
                D("HKCU", ADV, "ShowCopilotButton", 0, 1),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot")));
            L.Add(Probe(CmdT(I("promo_no_recall", "推广内容", "关闭 Recall 快照分析", "禁用 Recall 可选功能（DISM 普通命令，并删除旧策略残留），重启生效。仅 Copilot+ PC 有此功能，无此功能时显示已优化。还原时重新启用功能。", OP, W11, RB, "privacy",
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis")),
                "dism.exe /Online /Disable-Feature /FeatureName:Recall /NoRestart",
                "dism.exe /Online /Enable-Feature /FeatureName:Recall /NoRestart", 1800), "recall_off"));
            L.Add(I("promo_no_widgets_policy", "推广内容", "隐藏小组件任务栏按钮", "隐藏任务栏小组件/资讯按钮并删除旧策略残留（普通配置键）。Win+W 仍可打开小组件。", OP, W11, RB, "privacy",
                D("HKCU", ADV, "TaskbarDa", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Dsh", "AllowNewsAndInterests")));

            // ---------- 响应/游戏/电源 ----------
            L.Add(I("perf_no_startup_delay", "响应/游戏/电源", "关闭开机启动延迟", "登录后启动项不再被人为延迟 10 秒。", SF, A, LO, "conservative,gaming",
                D("HKCU", EXP + @"\Serialize", "StartupDelayInMSec", 0, null)));
            L.Add(I("game_no_dvr", "响应/游戏/电源", "关闭游戏录制后台（Game DVR）", "关闭后台录制，减少游戏帧率损耗。", OP, A, IM, "gaming",
                D("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, 1)));
            L.Add(I("game_mode_on", "响应/游戏/电源", "开启游戏模式", "游戏时系统优先保障游戏资源。系统默认开启，本项用于修复被关闭的值；还原时删除显式值、恢复系统默认。", OP, A, IM, "gaming",
                Abs(D("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, null)),
                Abs(D("HKCU", @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1, null))));
            L.Add(I("game_no_bar_panel", "响应/游戏/电源", "关闭 Game Bar 启动提示", "游戏启动不再弹 Game Bar 提示面板。", OP, A, IM, "gaming",
                D("HKCU", @"Software\Microsoft\GameBar", "ShowStartupPanel", 0, 1)));
            L.Add(I("game_no_fso", "响应/游戏/电源", "全局关闭全屏优化", "所有游戏默认禁用全屏优化（个别游戏异常时可还原）。", CA, A, IM, "",
                D("HKCU", @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", 2, 0),
                D("HKCU", @"System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode", 1, 0)));
            L.Add(Min(I("game_hags", "响应/游戏/电源", "开启硬件加速 GPU 计划", "降低延迟，需显卡与驱动支持，重启生效。", OP, A, RB, "gaming",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, 1)), 19041));
            L.Add(Dsk(I("perf_no_power_throttle", "响应/游戏/电源", "关闭电源节流（台式机）", "台式机关闭后台电源节流，性能更稳定。", OP, A, RB, "gaming",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1, 0))));
            L.Add(I("power_no_fast_startup", "响应/游戏/电源", "关闭快速启动", "关机为真关机，避免驱动/双系统/唤醒异常，开机略慢。", OP, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0, 1)));
            L.Add(Cmd(I("power_no_hibernate", "响应/游戏/电源", "关闭休眠释放磁盘空间", "powercfg 禁用休眠并释放 hiberfil.sys 占用（快速启动同时失效）；还原时重新开启。与磁盘优化「关闭休眠释放磁盘空间」为同一设置，二选一，不要重复勾选。", CA, A, IM, ""),
                "powercfg.exe /hibernate off", "powercfg.exe /hibernate on"));
            L.Add(I("perf_shutdown_fast", "响应/游戏/电源", "关机等待时间缩短", "无响应程序等待从 20 秒降到 5 秒并自动结束。", CA, A, LO, "",
                S("HKCU", DESK, "WaitToKillAppTimeout", "5000", "20000"),
                S("HKCU", DESK, "HungAppTimeout", "5000", null),
                S("HKCU", DESK, "AutoEndTasks", "1", "0")));
            L.Add(I("perf_foreground_lock", "响应/游戏/电源", "前台窗口锁定时间清零", "新窗口可立即抢到前台焦点。", OP, A, LO, "",
                D("HKCU", DESK, "ForegroundLockTimeout", 0, 200000)));
            L.Add(I("perf_priority_separation", "响应/游戏/电源", "前台程序优先级提升", "Win32PrioritySeparation 设为前台优先（效果因机器而异）。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation", 38, 2)));

            // ---------- 文件系统/应用默认 ----------
            L.Add(I("fs_long_paths", "文件系统/应用默认", "启用长路径支持", "解除 260 字符路径限制（应用需自行声明支持）。", SF, A, RB, "conservative",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1, 0)));
            L.Add(I("fs_no_last_access", "文件系统/应用默认", "关闭 NTFS 最后访问时间更新", "减少磁盘元数据写入，SSD 友好。", CA, A, RB, "",
                new RegEntry("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", "DWORD", "2147483651", "2147483650")));
            L.Add(I("fs_no_8dot3", "文件系统/应用默认", "关闭 8.3 短文件名生成", "减少目录项开销，老软件可能依赖短文件名。与磁盘优化同名项为同一设置，二选一。还原时恢复默认 2（按卷决定）。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisable8dot3NameCreation", 1, 2)));
            L.Add(I("app_photo_viewer", "文件系统/应用默认", "恢复 Windows 照片查看器关联", "jpg/png/bmp/gif 等图片可用经典照片查看器打开。", OP, A, IM, "",
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".jpg", "PhotoViewer.FileAssoc.Jpeg", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".jpeg", "PhotoViewer.FileAssoc.Jpeg", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".png", "PhotoViewer.FileAssoc.Png", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".bmp", "PhotoViewer.FileAssoc.Bmp", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".gif", "PhotoViewer.FileAssoc.Gif", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".tif", "PhotoViewer.FileAssoc.Tiff", null),
                S("HKCU", @"Software\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", ".tiff", "PhotoViewer.FileAssoc.Tiff", null)));
            L.Add(I("app_default_terminal", "文件系统/应用默认", "默认终端设为 Windows Terminal", "命令行程序默认在 Windows Terminal 中打开。", OP, W11, IM, "",
                S("HKCU", @"Console\%%Startup", "DelegationConsole", "{2EACA947-7F5F-4CFA-BA87-8F7FBEEFBE69}", "{00000000-0000-0000-0000-000000000000}"),
                S("HKCU", @"Console\%%Startup", "DelegationTerminal", "{E12CFF52-A866-4C77-9A90-F570A7AA2C6B}", "{00000000-0000-0000-0000-000000000000}")));
            L.Add(I("app_storage_sense", "文件系统/应用默认", "开启存储感知", "系统自动清理临时文件与回收站过期内容。", OP, A, IM, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 1, 0)));


            // ---------- 局域网共享修复 ----------
            L.Add(Cmd(Lan(I("lan_profile_private", "网络发现", "当前网络设为专用网络", "公用网络会关闭发现与共享，局域网共享必须用专用网络。", SF, A, IM, "lanfix")),
                // 只改 Public 的（域配置文件类别不可手动改，管道全改会在域网卡上报错中断）；逐个改收集失败，改后回读仍有 Public 即失败。
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); $list=@(Get-NetConnectionProfile | Where-Object {$_.NetworkCategory -eq 'Public'}); if($list.Count -eq 0){ Write-Output '无公用网络配置文件（已是专用/域）' }; foreach($x in $list){ try{ Set-NetConnectionProfile -InterfaceIndex $x.InterfaceIndex -NetworkCategory Private -ErrorAction Stop; Write-Output ($x.InterfaceAlias+' 已设为专用') }catch{ $fail+=($x.InterfaceAlias+': '+$_.Exception.Message) } }; $left=@(Get-NetConnectionProfile | Where-Object {$_.NetworkCategory -eq 'Public'}); if($left.Count -gt 0){ $fail+=('回读仍有公用网络 '+$left.Count+' 个') }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); $list=@(Get-NetConnectionProfile | Where-Object {$_.NetworkCategory -eq 'Private'}); if($list.Count -eq 0){ Write-Output '无专用网络配置文件' }; foreach($x in $list){ try{ Set-NetConnectionProfile -InterfaceIndex $x.InterfaceIndex -NetworkCategory Public -ErrorAction Stop; Write-Output ($x.InterfaceAlias+' 已设为公用') }catch{ $fail+=($x.InterfaceAlias+': '+$_.Exception.Message) } }; $left=@(Get-NetConnectionProfile | Where-Object {$_.NetworkCategory -eq 'Private'}); if($left.Count -gt 0){ $fail+=('回读仍有专用网络 '+$left.Count+' 个') }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\""));
            L.Add(Cmd(Lan(I("lan_fw_discovery", "网络发现", "防火墙放行网络发现", "启用防火墙「网络发现」规则组全部配置文件（含公用网络），资源管理器才能看到局域网电脑。在不可信网络上会暴露发现服务，谨慎。", CA, A, IM, "lanfix")),
                "netsh.exe advfirewall firewall set rule group=\"@FirewallAPI.dll,-32752\" new enable=Yes",
                "netsh.exe advfirewall firewall set rule group=\"@FirewallAPI.dll,-32752\" new enable=No"));
            L.Add(Cmd(Lan(I("lan_fw_sharing", "网络发现", "防火墙放行文件和打印机共享（0x80070035/0x00000002）", "找不到网络路径报 0x80070035/0x00000002 时先查这里。启用防火墙「文件和打印机共享」规则组全部配置文件（含公用网络，SMB 445 等端口）。在不可信网络上会暴露共享端口，谨慎。", CA, A, IM, "lanfix")),
                "netsh.exe advfirewall firewall set rule group=\"@FirewallAPI.dll,-28502\" new enable=Yes",
                "netsh.exe advfirewall firewall set rule group=\"@FirewallAPI.dll,-28502\" new enable=No"));
            L.Add(Svc("lan_svc_fdrespub", "Function Discovery 资源发布服务", "发布本机到局域网，其它电脑才能发现这台机器。", "FDResPub", 3));
            L.Add(Svc("lan_svc_fdphost", "Function Discovery 提供程序主机", "网络发现功能的主机服务。", "fdPHost", 3));
            L.Add(Svc("lan_svc_ssdp", "SSDP 发现服务", "发现局域网 UPnP 设备与共享主机。降安全项，不在一键修复预设内，需手动勾选。", "SSDPSRV", 3, ""));
            L.Add(Svc("lan_svc_upnp", "UPnP 设备主机服务", "配合 SSDP 提供设备发现。降安全项，不在一键修复预设内，需手动勾选。", "upnphost", 3, ""));
            L.Add(Svc("lan_svc_server", "Server 服务（文件共享服务端）", "提供 SMB 文件/打印机共享，关了别人访问不了本机共享。", "LanmanServer", 2));
            L.Add(Svc("lan_svc_workstation", "Workstation 服务（共享客户端）", "访问其它电脑共享所需的客户端服务。", "LanmanWorkstation", 2));
            L.Add(Svc("lan_svc_nla", "Network Location Awareness 服务", "识别网络类型（专用/公用），异常会导致网络变公用。", "NlaSvc", 2));
            L.Add(Svc("lan_svc_netprofm", "Network List Service", "维护网络列表与配置文件。", "netprofm", 3));
            L.Add(Svc("lan_svc_dnscache", "DNS Client 服务", "主机名解析缓存，访问共享主机名需要。", "Dnscache", 2));
            L.Add(Svc("lan_svc_spooler", "Print Spooler 打印服务", "共享打印机必需服务。不在一键修复预设内，需共享打印机时手动勾选。", "Spooler", 2, ""));
            // No registry entry: SMB2 default is already enabled, an
            // Optimized==Default entry would never let the command run.
            L.Add(Cmd(Lan(I("lan_smb2", "SMB 协议", "启用 SMB2 协议", "确保 SMB2/3 开启（现代共享协议）。系统默认开启，本项用于修复被关闭的值；还原时不关闭 SMB2。", SF, A, RB, "lanfix")),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Set-SmbServerConfiguration -EnableSMB2Protocol $true -Force\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Set-SmbServerConfiguration -EnableSMB2Protocol $true -Force\""));
            L.Add(CmdT(Lan(I("lan_smb1", "SMB 协议", "启用 SMB1 协议（老 NAS/老打印机）", "SMB1 已过时且有安全风险，仅老设备连不上时开启，需重启。", CA, A, RB, "")),
                "dism.exe /online /enable-feature /featurename:SMB1Protocol /all /norestart",
                "dism.exe /online /disable-feature /featurename:SMB1Protocol /norestart", 1800));
            // Guest auth may be enabled via Group Policy (Policies key,
            // overrides Parameters) or be the edition default. Since
            // Win11 24H2 (build 26100) Pro also blocks guest logons by
            // default, and SMB client signing is required by default on
            // every edition -- guest sessions cannot sign, so writing
            // AllowInsecureGuestAuth alone still cannot connect. Apply
            // therefore also clears RequireSecuritySignature (explicit
            // 0); restore deletes it back to the system default.
            L.Add(Probe(Lan(I("lan_guest_auth", "访问权限", "允许不安全来宾登录（无密码 NAS）", "访问无密码的 NAS/共享时报「不允许来宾访问」用这个。Win11 24H2 起专业版默认阻止来宾登录、且默认要求 SMB 客户端签名（来宾不支持签名），本项同时允许来宾登录并关闭 SMB 签名要求，还原时恢复默认。降低安全性。写普通 Parameters 键并删除旧策略残留，不再触发组织管理提示。", CA, A, IM, "",
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth"),
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth", 1, 0),
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 0, null))), "lan_guest_auth"));
            // Absent defaults: RestrictAnonymous=0 (shares enumerable),
            // RestrictAnonymousSAM=1, EveryoneIncludesAnonymous=0.
            // Secpol/other tools often set only SAM=0 / Everyone=1 and
            // leave RestrictAnonymous absent; probe uses effective values.
            L.Add(Probe(Lan(I("lan_anonymous", "访问权限", "允许匿名访问共享（0x00000005/0x00000006）", "拒绝访问报 0x00000005/0x00000006 时用。放宽匿名枚举与访问，解决无账户共享访问被拒。降低安全性。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "restrictanonymous", 0, 1),
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "restrictanonymoussam", 0, 1),
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "everyoneincludesanonymous", 1, 0))), "lan_anonymous"));
            // LimitBlankPasswordUse absent = 1 (blank-password network
            // logon blocked). With guest sharing model (ForceGuest=1,
            // Home default) blank-password accounts are not used for
            // network logon at all, so shares already work: probe counts
            // that as optimized when LimitBlankPasswordUse is absent.
            L.Add(Probe(Lan(I("lan_blank_password", "访问权限", "允许空密码账户网络登录", "本机账户没设密码时，局域网也能登录访问。降低安全性。", CA, A, IM, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "LimitBlankPasswordUse", 0, 1))), "lan_blank_password"));
            L.Add(Lan(I("lan_admin_shares", "访问权限", "启用管理共享 C$ / ADMIN$", "恢复默认管理共享，管理员可远程访问各盘。系统默认（值不存在）即启用，本项用于修复被设为 0 的值；还原时删除显式值、恢复系统默认。", OP, A, RB, "",
                Abs(D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "AutoShareWks", 1, null)),
                Abs(D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "AutoShareServer", 1, null)))));
            L.Add(Lan(I("lan_irp_stack", "常见错误修复", "修复 IRPStackSize（共享内存不足错误）", "访问共享报「服务器存储空间不足」时把 IRPStackSize 设为 30。", OP, A, RB, "lanfix",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "IRPStackSize", 30, null))));
            L.Add(Lan(I("lan_printer_11b", "打印机共享", "修复打印机 0x0000011b 错误", "安全更新/RPC 策略后跨电脑连接失败。关闭打印 RPC 隐私认证（降安全），解决共享打印机连接报错 0x0000011b。不在一键修复预设内，需手动勾选。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Print", "RpcAuthnLevelPrivacyEnabled", 0, 1))));
            L.Add(Lan(I("lan_printer_709", "打印机共享", "修复打印机 0x00000709 错误", "连接共享打印机报 0x00000709（打印机名无效/无法设默认）时，改回命名管道 RPC 协议。降安全，不在一键修复预设内，需手动勾选。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Print", "RpcUseNamedPipeProtocol", 1, null))));
            L.Add(Cmd(Lan(I("lan_printer_spool_clear", "打印机共享", "重启打印服务并清空打印队列（0x0000007a/0x000003e3）", "队列/端口通信异常报 0x0000007a/0x000003e3、打印卡住/队列删不掉时：停 Print Spooler、清空 spool 队列文件、再启动服务。未打印的任务会被删除。", OP, A, IM, "")),
                // 删队列文件逐个收集失败并残留回读（旧版 SilentlyContinue 吞错恒报已清空）；停/启等终态，原为停止保持停止。
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); $wasRunning=$false; try{ $s=Get-Service -Name Spooler -ErrorAction Stop; $wasRunning=($s.Status -eq 'Running'); if($s.Status -ne 'Stopped'){ Stop-Service -Name Spooler -Force -ErrorAction Stop; $s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) } }catch{ $fail+=('停 Spooler: '+$_.Exception.Message) }; $dir=Join-Path $env:SystemRoot 'System32\\spool\\PRINTERS'; $files=@(Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue); foreach($f in $files){ try{ Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop }catch{ $fail+=($f.Name+': '+$_.Exception.Message) } }; $left=@(Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue); Write-Output ('打印队列清理前 '+$files.Count+' 个文件，残留 '+$left.Count+' 个'); if($left.Count -gt 0){ $fail+=('队列残留 '+$left.Count+' 个文件（可能被占用）') }; if($wasRunning){ try{ Start-Service -Name Spooler -ErrorAction Stop; (Get-Service -Name Spooler).WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); Write-Output 'Print Spooler 已重启' }catch{ $fail+=('启 Spooler: '+$_.Exception.Message) } } else { Write-Output 'Spooler 原为停止，清完保持停止' }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));
            L.Add(Cmd(Lan(I("lan_guest_account", "访问权限", "启用 Guest 来宾账户（0x00000005/0x00000006）", "共享主机拒绝访问、Guest 被禁用时启用本机 Guest 账户。降低安全性，不在一键修复预设内，需手动勾选；还原时禁用 Guest。", CA, A, IM, "")),
                "net.exe user guest /active:yes", "net.exe user guest /active:no"));
            L.Add(Cmd(Lan(I("lan_restart_services", "常见错误修复", "重启共享相关服务", "重启 Server/Workstation/发现类服务，刷新共享状态。", OP, A, IM, "")),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); foreach($n in @('LanmanServer','LanmanWorkstation','FDResPub','fdPHost')){ try{ $s=Get-Service -Name $n -ErrorAction Stop; if($s.Status -eq 'Running'){ Restart-Service -Name $n -Force -ErrorAction Stop } else { Start-Service -Name $n -ErrorAction Stop }; $s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $s.Refresh(); Write-Output ($n+' 状态='+$s.Status); if($s.Status -ne 'Running'){ $fail+=($n+' 回读未运行') } }catch{ $fail+=($n+': '+$_.Exception.Message) } }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));
            L.Add(Cmd(Lan(I("lan_clear_credentials", "常见错误修复", "清除已保存的网络凭据", "删除全部已保存的网络凭据（共享、远程桌面、映射盘等所有目标，不可逆），解决密码改了还用旧密码连不上。执行后所有已保存登录都要重新输入密码。", CA, A, IM, "")),
                // cmdkey /list 本身失败不能报清 0 条成功；删后重新 /list 回读残留。
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); $done=0; $lines=@(cmdkey.exe /list); if($LASTEXITCODE -ne 0){ Write-Output ('cmdkey /list 退出码 '+$LASTEXITCODE); exit 1 }; foreach ($line in $lines) { if ($line -match '^\\s*(Target|目标)\\s*[:：]\\s*(.+)$') { $name = $Matches[2].Trim(); if ($name) { & cmdkey.exe ('/delete:' + $name) | Out-Null; if($LASTEXITCODE -ne 0){ $fail+=($name+' 退出码 '+$LASTEXITCODE) } else { $done++ } } } }; $left=0; foreach ($line in @(cmdkey.exe /list)) { if ($line -match '^\\s*(Target|目标)\\s*[:：]\\s*(.+)$') { $left++ } }; Write-Output ('已删除凭据 '+$done+' 条，回读残留 '+$left+' 条'); if($left -gt 0){ $fail+=('回读仍有凭据 '+$left+' 条') }; if($fail.Count -gt 0){ Write-Output ('删除失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));

            L.AddRange(Modules.All());
            // 状态型纯命令项：挂 CmdState 探测键，列表显示已优化/未优化/
            // 自定义，应用后回读验证。未挂的纯命令项为一次性动作
            // （清理、重启服务、清除凭据、SFC/DISM 等），显示勾选执行（一次性）。
            Dictionary<string, string> probes = new Dictionary<string, string>
            {
                // 网络优化
                { "net_nagle", "net_nagle" },
                { "net_autotuning", "net_autotuning" },
                { "net_ecn", "net_ecn" },
                { "net_rss", "net_rss" },
                { "net_rsc_off", "net_rsc_off" },
                { "net_netbios_off", "net_netbios_off" },
                { "net_rdc_off", "feature:MSRDC-Infrastructure:off" },
                { "net_dns_ali", "dns:ali" },
                { "net_dns_114", "dns:114" },
                { "net_congestion_cubic", "net_congestion:cubic" },
                { "net_congestion_bbr", "net_congestion:bbr" },
                // 安全管理 / 安全更新
                { "sec_firewall_on", "firewall:on" },
                { "sec_firewall_off", "firewall:off" },
                { "sec_smb1_off", "feature:SMB1Protocol:off" },
                { "sec_guest_off", "guest_off" },
                { "sec_lockout", "lockout" },
                { "sec_bitlocker_decrypt", "bitlocker_decrypt" },
                // 系统优化
                { "sys_no_restore_point", "restore_point_off" },
                { "sys_no_homegroup", "homegroup_off" },
                { "sys_no_reserved_storage", "reserved_storage_off" },
                { "sys_remove_onedrive", "onedrive_removed" },
                { "power_no_hibernate", "hibernate_off" },
                // 服务优化中「默认启动类型即优化值、只停服务」的命令项
                // 共享修复
                { "lan_guest_account", "guest_on" },
                { "lan_profile_private", "lan_profile_private" },
                { "lan_fw_discovery", "fwgroup:discovery" },
                { "lan_fw_sharing", "fwgroup:sharing" },
                { "lan_smb2", "smb2_on" },
                { "lan_smb1", "feature:SMB1Protocol:on" },
                // 磁盘优化
                { "disk_no_defrag_schedule", "defrag_schedule_off" },
                { "disk_trim_on", "trim_on" },
                // 清理组织管理（残留计数）
                { "org_clean_policy", "org_policy" },
                { "org_clean_edge_policy", "org_edge" },
                { "org_clean_mdm", "org_mdm" },
            };
            foreach (TuneItem t in L)
            {
                string probe;
                if (string.IsNullOrEmpty(t.StateProbe)
                    && probes.TryGetValue(t.Id, out probe))
                    t.StateProbe = probe;
            }
            // 家庭组服务 Win10 1803(17134) 起已移除：更高版本标不适用，
            // 不再恒失败。MaxBuild 机制在此实际使用。
            foreach (TuneItem t in L)
                if (t.Id == "sys_no_homegroup") t.MaxBuild = 17133;
            // 注意：不在此 RegisterCatalog。目录含用户清单裁剪掉的
            // 不可达条目（保留作清单库），组织清理保护只能注册
            // Program 过滤后的可达项，否则死条目会误保护策略值。
            return L;

        }
    }
}
