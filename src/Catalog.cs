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
        public int MaxBuild; // 0 = no limit
        public string Command, CommandRestore;
        public int CommandTimeout; // seconds, 0 = default 120
        // Stateful command item: probe key for CmdState detection
        // (netsh/registry/WMI current value -> 已优化/默认/自定义).
        // null = one-shot command, no detectable state （勾选执行）.
        public string StateProbe;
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

        static RegEntry D(string hive, string path, string name, int opt, int? def)
        { return new RegEntry(hive, path, name, "DWORD", opt.ToString(), def.HasValue ? def.Value.ToString() : null); }
        static TuneItem I(string id, string cat, string name, string desc, RiskLevel risk, OsScope os,
            EffectKind effect, string presets, params RegEntry[] entries)
        {
            TuneItem t = new TuneItem();
            t.Id = id; t.Module = "注册表优化"; t.Category = cat; t.Name = name; t.Description = desc;
            t.Risk = risk; t.Os = os; t.Effect = effect; t.Presets = presets;
            t.Entries.AddRange(entries);
            return t;
        }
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
        static TuneItem Probe(TuneItem t, string probe) { t.StateProbe = probe; return t; }
        static RegEntry Abs(RegEntry e) { e.AbsentOptimized = true; return e; }
        // Old policy residue: delete on optimize, never recreate on restore.
        static RegEntry DelPol(string hive, string path, string name)
        { RegEntry e = new RegEntry(hive, path, name, "DWORD", null, null);
          e.AbsentOptimized = true; e.CleanupOnly = true; return e; }

        public static List<TuneItem> All()
        {
            List<TuneItem> L = new List<TuneItem>();
            RiskLevel SF = RiskLevel.Safe, OP = RiskLevel.Optional, CA = RiskLevel.Caution;
            OsScope A = OsScope.All, W10 = OsScope.Win10, W11 = OsScope.Win11;
            EffectKind IM = EffectKind.Immediate, EX = EffectKind.Explorer, RB = EffectKind.Reboot;

            // ---------- 资源管理器 ----------
            L.Add(I("exp_ext", "资源管理器", "显示文件扩展名", "显示 .exe/.txt 等后缀，防双扩展名伪装文件。", SF, A, EX, "conservative,privacy,gaming", D("HKCU", ADV, "HideFileExt", 0, 1)));

            // ---------- 任务栏/开始/搜索 ----------
            L.Add(I("tb_hide_widgets", "任务栏/开始/搜索", "隐藏小组件按钮", "隐藏任务栏小组件/资讯入口。写普通配置键并删除旧策略残留。", SF, W11, EX, "conservative,privacy",
                D("HKCU", ADV, "TaskbarDa", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Dsh", "AllowNewsAndInterests")));
            L.Add(I("tb_hide_news", "任务栏/开始/搜索", "关闭资讯和兴趣", "关闭 Win10 任务栏资讯和兴趣。", SF, W10, EX, "conservative,privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Feeds", "ShellFeedsTaskbarViewMode", 2, 0)));
            L.Add(I("tb_search_icon", "任务栏/开始/搜索", "任务栏搜索只显示图标", "搜索框收成一个图标，省任务栏空间。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 1, 2)));

            // ---------- 响应/游戏/电源 ----------
            L.Add(Cmd(I("power_no_hibernate", "响应/游戏/电源", "关闭休眠释放磁盘空间", "powercfg 禁用休眠并释放 hiberfil.sys 占用（快速启动同时失效）；还原时重新开启。与磁盘优化「关闭休眠释放磁盘空间」为同一设置，二选一，不要重复勾选。", CA, A, IM, ""),
                "powercfg.exe /hibernate off", "powercfg.exe /hibernate on"));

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
                { "sec_firewall_off", "firewall:off" },
                // 系统优化
                { "sys_no_restore_point", "restore_point_off" },
                { "sys_no_homegroup", "homegroup_off" },
                { "sys_no_reserved_storage", "reserved_storage_off" },
                { "sys_remove_onedrive", "onedrive_removed" },
                { "power_no_hibernate", "hibernate_off" },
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
            // 注意：不在此 RegisterCatalog。组织清理保护由
            // Program 在目录就绪后注册（RegisterCatalog）。
            return L;

        }
    }
}
