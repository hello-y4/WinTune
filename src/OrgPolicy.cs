using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace WinTune
{
    // 清理组织管理：清理清单与「检测残留策略」共用同一份定义，
    // 保证检测列出的正是清理项会删的（检测另加本地组策略文件与域/MDM 状态）。
    // 背景：设置里「其中一些设置由你的组织管理」只要相关策略值存在就显示，
    // 来源不止 Policies 键，还包括 MDM 的 PolicyManager\current、本地组策略
    // Registry.pol（删注册表后 gpupdate 会按它重新应用）、WOW6432Node 等。
    public static class OrgPolicy
    {
        // 整键删除的策略根（HKLM/HKCU 各一份，相对路径）
        static readonly string[] PolicyRelRoots = new string[]
        {
            @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
            @"SOFTWARE\Policies\Microsoft\Windows\Personalization",
            @"SOFTWARE\Policies\Microsoft\Windows\CloudContent",
            @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate",
            @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",
            @"SOFTWARE\Policies\Microsoft\Windows\System",
            @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo",
            @"SOFTWARE\Policies\Microsoft\Windows\AppCompat",
            @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy",
            @"SOFTWARE\Policies\Microsoft\Windows\Windows Search",
            @"SOFTWARE\Policies\Microsoft\Windows\Search",
            @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization",
            @"SOFTWARE\Policies\Microsoft\Windows\GameDVR",
            @"SOFTWARE\Policies\Microsoft\Windows\OneDrive",
            @"SOFTWARE\Policies\Microsoft\Windows\WindowsStore",
            @"SOFTWARE\Policies\Microsoft\Windows\Windows Defender",
            @"SOFTWARE\Policies\Microsoft\Windows\WindowsFirewall",
            @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot",
            @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI",
            @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors",
            @"SOFTWARE\Policies\Microsoft\Windows\Camera",
            @"SOFTWARE\Policies\Microsoft\Windows\Speech",
            @"SOFTWARE\Policies\Microsoft\Windows\TextInput",
            @"SOFTWARE\Policies\Microsoft\Windows\WorkplaceJoin",
            @"SOFTWARE\Policies\Microsoft\FindMyDevice",
            @"SOFTWARE\Policies\Microsoft\Dsh",
            @"SOFTWARE\Policies\Microsoft\SQMClient",
            @"SOFTWARE\Policies\Microsoft\Internet Explorer",
            @"SOFTWARE\Policies\Microsoft\Windows\Psched",
            @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient",
            @"SOFTWARE\Policies\Microsoft\Windows NT\Printers",
            @"SOFTWARE\Policies\Microsoft\Office",
            @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching",
            @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata",
            @"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation",
            @"SOFTWARE\Policies\Microsoft\Windows Defender Security Center",
            // 设备安装设置/生物识别/设备卫士/墨迹/主题/小组件/通知等
            // 设置页组织提示来源（旧清单漏了 DeviceInstall 等）
            @"SOFTWARE\Policies\Microsoft\Windows\DeviceInstall",
            @"SOFTWARE\Policies\Microsoft\Windows\Biometrics",
            @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard",
            @"SOFTWARE\Policies\Microsoft\Windows\InkWorkspace",
            @"SOFTWARE\Policies\Microsoft\Windows\TabletPC",
            @"SOFTWARE\Policies\Microsoft\Windows\Themes",
            @"SOFTWARE\Policies\Microsoft\Windows\Widgets",
            @"SOFTWARE\Policies\Microsoft\Windows\Privacy",
            @"SOFTWARE\Policies\Microsoft\Windows\Servicing",
            @"SOFTWARE\Policies\Microsoft\Windows\SoftwareProtectionPlatform",
            @"SOFTWARE\Policies\Microsoft\Windows\RemovableStorageDevices",
            @"SOFTWARE\Policies\Microsoft\Windows\Network Connections",
            @"SOFTWARE\Policies\Microsoft\Windows\WcmSvc",
            @"SOFTWARE\Policies\Microsoft\Windows\Wireless",
            @"SOFTWARE\Policies\Microsoft\Windows\WWAN",
            @"SOFTWARE\Policies\Microsoft\Windows\LanmanServer",
            @"SOFTWARE\Policies\Microsoft\Windows\CredUI",
            @"SOFTWARE\Policies\Microsoft\Windows\CredentialsDelegation",
            @"SOFTWARE\Policies\Microsoft\Windows\Control Panel",
            @"SOFTWARE\Policies\Microsoft\Windows\PushNotifications",
            @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\PushNotifications",
            @"SOFTWARE\Policies\Microsoft\Windows\Group Policy",
            @"SOFTWARE\Policies\Microsoft\Windows\Power",
            @"SOFTWARE\Policies\Microsoft\Windows\SrpV2",
            @"SOFTWARE\Policies\Microsoft\Windows\Safer",
            @"SOFTWARE\Policies\Microsoft\Windows\IPSec",
            @"SOFTWARE\Policies\Microsoft\Windows\Netlogon",
            @"SOFTWARE\Policies\Microsoft\FVE",
            @"SOFTWARE\Policies\Microsoft\PassportForWork",
            @"SOFTWARE\Policies\Microsoft\TPM",
            @"SOFTWARE\Policies\Microsoft\Power",
            @"SOFTWARE\Policies\Microsoft\Cryptography",
            @"SOFTWARE\Policies\Microsoft\SystemCertificates",
            @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services",
            @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore",
        };
        // 仅 HKLM 的额外策略根（32 位视图）。WindowsSelfHost 是预览体验/Insider
        // 通道设置而非组织策略, 不清理; 检测时单列明示。
        static readonly string[] PolicyHklmRoots = new string[]
        {
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Explorer",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\WindowsUpdate",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Personalization",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\System",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\DataCollection",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Windows Search",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Windows Defender",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\DeviceInstall",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\CloudContent",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\OneDrive",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\WindowsStore",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\DeliveryOptimization",
            @"SOFTWARE\WOW6432Node\Policies\Microsoft\FindMyDevice",
        };
        // CurrentVersion\Policies 下只删限制类值、不整键删：
        // System 里有 EnableLUA/ConsentPromptBehaviorAdmin 等 UAC 默认值，
        // Explorer 里有 ConfirmFileDelete 等正常设置，整键删会误伤。
        static readonly string[] ExplorerPolicyValues = new string[]
        {
            "HideRecentlyAddedApps", "NoStartMenuMFUprogramsList", "NoStartMenuMorePrograms",
            "NoStartMenuPinnedList", "NoStartMenuMyGames", "NoStartMenuMyMusic",
            "NoStartMenuMyPics", "NoStartMenuNetworkConnections", "NoStartMenuDocuments",
            "NoStartMenuHelp", "NoStartMenuRun", "NoStartMenuSearch", "NoStartMenuEjectPC",
            "NoChangeStartMenu", "NoRecentDocsHistory", "NoRecentDocsMenu", "NoFavoritesMenu",
            "NoLogOff", "NoClose", "NoFind", "NoRun", "NoSetFolders", "NoSetTaskbar",
            "NoTrayItemsDisplay", "NoTrayContextMenu", "NoViewContextMenu", "NoDesktop",
            "NoWinKeys", "LockedStartLayout", "StartLayoutFile", "ConfigureStartPins",
            "HidePeopleBar", "DisableNotificationCenter", "NoToolbarsOnTaskbar",
            "NoMovingBands", "NoCloseDragDropBands", "TaskbarNoDragToolbar",
            "NoBandCustomize", "NoSMBalloonTip", "NoSMHelp", "NoSMMyDocs", "NoSMMyPictures",
            "NoStartMenuMyVideos", "NoStartMenuAllPrograms", "NoStartMenuSubFolders",
            "NoStartMenuClock", "NoStartMenuNotify", "NoStartMenuLogOff", "NoStartMenuShutdown",
            "NoStartMenuLock", "NoStartMenuUndockPC", "NoStartMenuSwitchUser",
            "NoStartMenuSleep", "NoStartMenuHibernate", "NoStartMenuRestart",
            "NoStartMenuChangePassword", "NoStartMenuSignOut", "NoStartMenuRestartApps",
            "NoDriveTypeAutoRun", "NoAutorun", "NoAutoplayfornonVolume",
            "NoFolderOptions", "NoFileMenu", "NoNewMenu", "NoViewOnDrive", "NoDrives",
            "NoControlPanel", "NoPrinterTabs", "NoAddPrinter", "NoDeletePrinter",
            "NoPropertiesMyComputer", "NoPropertiesRecycleBin", "NoPropertiesMyDocuments",
            "NoRecycleFiles", "NoRecentDocsNetHood", "NoNetHood", "NoEntireNetwork",
            "NoWorkgroupContents", "NoComputersNearMe", "NoManageMyComputerVerb",
            "NoUserNameInStartMenu", "NoCommonGroups", "NoActiveDesktop",
            "NoActiveDesktopChanges", "NoHTMLWallPaper", "NoChangingWallPaper",
            "NoDispBackgroundPage", "NoDispAppearancePage", "NoDispScrSavPage",
            "NoDispSettingsPage", "NoThemesTab", "NoVisualStyleChoice", "NoColorChoice",
            "NoSizeChoice", "NoFontChoice", "NoSaveSettings", "NoTaskGrouping",
            "NoThumbnailCache", "DisableThumbnails", "DisableThumbnailCache",
            "AllowOnlineTips", "DisableSearchBoxSuggestions", "DisableSearchHistory",
            "HideSCAMeetNow", "HideSCANetwork", "HideSCAPower", "HideSCAHealth",
            "HideSCAVolume", "HideClock", "HideWindowsStore", "NoWindowsStore",
            "DisableWindowsConsumerFeatures", "DisableSoftLanding", "ConfirmFileDelete",
            "LockTaskbar", "NoPreviewPane", "NoDetailsPane", "NoReadingPane",
            "ForceClassicControlPanel", "NoSMConfigurePrograms", "NoNetworkConnections",
        };
        static readonly string[] SystemPolicyValues = new string[]
        {
            "DisableTaskMgr", "DisableRegistryTools", "DisableLockWorkstation",
            "DisableChangePassword", "NoDispCPL", "NoProfilePage", "NoFileSharingControl",
            "NoNetSetup", "NoNetSetupIDPage", "NoNetSetupSecurityPage", "NoConfigPage",
            "NoDevMgrPage", "NoFileSysPage", "NoVirtMemPage", "NoAdminPage",
            "NoHardwareTab", "NoUserNameInStartMenu", "NoLogoff", "NoClose",
            "LegalNoticeCaption", "LegalNoticeText", "DontDisplayLastUserName",
            "ShutdownWithoutLogon", "NoAutoUpdate", "DisableCAD", "PasswordExpiryWarning",
            "HideFastUserSwitching", "NoConnectedUser", "NoInternetOpenWith",
        };
        // 开始菜单相关（个性化>开始 页提示的直接来源），检测时单列一节
        static readonly string[] StartValues = new string[]
        {
            "HideRecentlyAddedApps", "NoStartMenuMFUprogramsList", "NoStartMenuMorePrograms",
            "NoStartMenuPinnedList", "ConfigureStartPins", "LockedStartLayout",
            "StartLayoutFile", "NoChangeStartMenu", "NoRecentDocsHistory",
            "NoRecentDocsMenu", "NoStartMenuAllPrograms", "DisableWindowsConsumerFeatures",
        };
        // MDM / 组织登记根（系统骨架，绝不整键删，只删登记/策略子键，
        // 见 MdmCleanCommand；整键删 PolicyManager 等会让设置闪退）
        // Windows Update UX Settings 里的暂停/目标版本残留（更新页组织管理来源）
        static readonly string[] UxSettingsValues = new string[]
        {
            "PauseUpdatesExpiryTime", "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime",
            "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime", "PauseFeatureUpdateStatus",
            "PauseQualityUpdateStatus", "BranchReadinessLevel", "TargetReleaseVersion",
            "TargetReleaseVersionInfo",
        };
        // CurrentVersion\Policies 下整子键清理的策略子键（Explorer/System
        // 只删限制值保普通键，见上；DataCollection 里 AllowTelemetry
        // 是已优化普通键，靠受保护清单保留，其余值才是残留）
        static readonly string[] CvPolicySubKeys = new string[]
        {
            "ActiveDesktop", "DataCollection", "Network", "Printers",
            "Programs", "Servicing", "Uninstall", "WindowsUpdate",
        };
        static readonly string[] EdgeRelRoots = new string[]
        {
            @"SOFTWARE\Policies\Microsoft\Edge",
            @"SOFTWARE\Policies\Microsoft\EdgeUpdate",
        };

        // 提权进程的 HKCU 可能是管理员账户而非桌面用户；与 Reg 一致，
        // 桌面用户 SID 不同时额外带上 HKEY_USERS\<SID> 一份。
        static string DesktopSid()
        {
            if (Reg.Sys == null) return "";
            string sid = Reg.Sys.UserSid;
            if (string.IsNullOrEmpty(sid) || sid == Reg.Sys.CurrentSid) return "";
            return sid;
        }

        static void AddPsPaths(List<string> dst, string[] relRoots, bool bothHives)
        {
            foreach (string rel in relRoots)
            {
                dst.Add("HKLM:\\" + rel);
                if (bothHives)
                {
                    dst.Add("HKCU:\\" + rel);
                    string sid = DesktopSid();
                    if (sid.Length > 0) dst.Add("Registry::HKEY_USERS\\" + sid + "\\" + rel);
                }
            }
        }


        // ===== 已优化项自己写的策略值：检测不计残留、清理保留 =====
        // 候选 = Catalog/Modules 中路径含 Policies 段且 Optimized 非空的
        // RegEntry（含 WOW6432Node 镜像、HKCU 桌面/管理员两份）。
        // 当前值等于 Optimized 才受保护；值被改过/是别的值照常算残留清理。
        // Optimized=null（优化=删值，如传递优化策略键）不在候选内，照常清。
        static Dictionary<string, List<RegEntry>> candByKey;
        static HashSet<string> candPaths;
        public static void RegisterCatalog(List<TuneItem> items)
        {
            Dictionary<string, List<RegEntry>> map =
                new Dictionary<string, List<RegEntry>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TuneItem item in items)
                foreach (RegEntry e in item.Entries)
                {
                    if (e.Optimized == null || e.Path == null) continue;
                    bool isPolicy = false;
                    foreach (string seg in e.Path.Split('\\'))
                        if (string.Equals(seg, "Policies", StringComparison.OrdinalIgnoreCase))
                            isPolicy = true;
                    if (!isPolicy) continue;
                    List<string> kinds = new List<string>();
                    if (e.Hive == "HKLM") kinds.Add("HKLM");
                    else if (e.Hive == "HKCU") { kinds.Add("HKCU"); kinds.Add("HKCU_CURRENT"); }
                    else continue;
                    List<string> candPathsForEntry = new List<string>();
                    candPathsForEntry.Add(e.Path.Trim('\\'));
                    string mirror = WowMirror(e.Path.Trim('\\'));
                    if (mirror != null) candPathsForEntry.Add(mirror);
                    foreach (string kind in kinds)
                        foreach (string path in candPathsForEntry)
                        {
                            string key = kind + "|" + path + "|" + (e.Name ?? "");
                            List<RegEntry> list;
                            if (!map.TryGetValue(key, out list))
                            {
                                list = new List<RegEntry>();
                                map[key] = list;
                            }
                            list.Add(e);
                            paths.Add(kind + "|" + path);
                        }
                }
            candPaths = paths;
            candByKey = map;
        }
        static string WowMirror(string path)
        {
            const string wow = @"SOFTWARE\WOW6432Node\";
            if (path.StartsWith(wow, StringComparison.OrdinalIgnoreCase))
                return @"SOFTWARE\" + path.Substring(wow.Length);
            if (path.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase))
                return wow + path.Substring(@"SOFTWARE\".Length);
            return null;
        }
        static void EnsureCatalog()
        {
            // 候选表由 Program 过滤后 RegisterCatalog(可达项) 注册；
            // 未注册时按无保护处理，不回退注册全目录（含死条目误保护）。
            if (candByKey == null)
            {
                candByKey = new Dictionary<string, List<RegEntry>>(
                    StringComparer.OrdinalIgnoreCase);
                candPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }
        static string RawToString(object v)
        {
            if (v == null) return "";
            if (v is int) return ((uint)(int)v).ToString();
            if (v is long) return ((ulong)(long)v).ToString();
            if (v is byte[]) return BitConverter.ToString((byte[])v).Replace("-", "");
            if (v is string[]) return string.Join(";", (string[])v);
            return Convert.ToString(v);
        }
        // 该键下可能有受保护值（先查表，避免逐值读注册表拖慢计数）
        static bool MayHaveProtected(string kind, string path)
        {
            return candPaths != null && candPaths.Contains(kind + "|" + path.Trim('\\'));
        }
        static bool IsProtected(string kind, string path, string name, object raw)
        {
            if (candByKey == null || raw == null) return false;
            List<RegEntry> list;
            if (!candByKey.TryGetValue(kind + "|" + path.Trim('\\') + "|" + (name ?? ""), out list))
                return false;
            string cur = RawToString(raw);
            foreach (RegEntry e in list)
                if (Reg.EqPublic(cur, e.Optimized, e.Kind)) return true;
            return false;
        }
        // 当前实际受保护的 PS 路径清单（小写 "路径|值名"），清理脚本据此保留。
        // 目录构建期调用（命令占位）候选表未就绪返回空，执行前由
        // TuneService.Apply 重新生成命令时才算准（见 Core.cs）。
        static List<string> ProtectedPsKeys()
        {
            List<string> keys = new List<string>();
            if (candByKey == null) return keys;
            string sid = DesktopSid();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<RegEntry>> kv in candByKey)
            {
                string[] parts = kv.Key.Split('|');
                if (parts.Length != 3) continue;
                string kind = parts[0], path = parts[1], name = parts[2];
                object raw = null;
                try
                {
                    using (RegistryKey k = OpenOrgKey(kind, path))
                    {
                        if (k == null) continue;
                        bool exists = false;
                        foreach (string n in k.GetValueNames())
                            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                                exists = true;
                        if (!exists) continue;
                        raw = k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);
                    }
                }
                catch { continue; }
                if (!IsProtected(kind, path, name, raw)) continue;
                string ps;
                if (kind == "HKLM") ps = @"HKLM:\" + path;
                else if (kind == "HKCU" && sid.Length > 0)
                    ps = @"Registry::HKEY_USERS\" + sid + "\\" + path;
                else ps = @"HKCU:\" + path;
                string full = (ps + "|" + name).ToLowerInvariant();
                if (seen.Add(full)) keys.Add(full);
            }
            return keys;
        }
        // keep 清单走临时文件：内嵌进命令会超 cmd 8191 字符上限。
        // PS 加载后自删文件；无受保护值返回 null（脚本 $keep 为空表）。
        static string WriteKeepFile()
        {
            try
            {
                List<string> keys = ProtectedPsKeys();
                if (keys.Count == 0) return null;
                string file = Path.Combine(Path.GetTempPath(),
                    "WinTune-keep-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".txt");
                File.WriteAllLines(file, keys.ToArray(), Encoding.UTF8);
                return file;
            }
            catch (Exception ex)
            {
                // 保护清单写失败还继续清理会误删已优化项的值：中止。
                throw new InvalidOperationException(
                    "已优化项保护清单写入失败，已中止组织清理（未删除任何项）: " + ex.Message);
            }
        }

        static string PsQuoteList(List<string> items)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("'").Append(items[i]).Append("'");
            }
            return sb.ToString();
        }

        // powershell -Command "..." 形式经 cmd 执行：内层只用单引号，不出现双引号。
        // 公共前置：$fails 收集失败（不再全吞）；DelKey/DelVal 键或值不存在算成功；
        // 删除前 reg export 备份到系统盘时间戳目录，备份失败则不删并记失败；
        // 结尾有失败输出清单并 exit 1，全部成功 exit 0。
        static string PsCommand(string script) { return PsCommand(script, null); }
        static string PsCommand(string script, string keepFile)
        {
            // 前置须紧凑：整条命令经 cmd /c 有 8191 字符上限，
            // Policy/MDM 清理脚本本身已占大半（见 PolicyCleanCommand）。
            // 前置须紧凑（别名/短消息）：整条命令经 cmd /c 有 8191
            // 字符上限，Policy/MDM 清理脚本本身已占大半。
            string keepLoad = "$keep=@{};"
                + (keepFile == null ? ""
                    : "if(Test-Path '" + keepFile + "'){gc '" + keepFile
                        + "'|%{if($_){$keep[$_.ToLower()]=$true}};"
                        + "ri '" + keepFile + "' -Force -ea 0};");
            string pre =
                "$ErrorActionPreference='Continue';$fails=@();" + keepLoad
                + "$b=$env:SystemDrive+'\\WinTune-Policy-Backup-'+(Get-Date -Format yyyyMMdd-HHmmss-fff)+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8);"
                + @"function Fail($m){$global:fails+=$m};"
                // 备份校验完整性：reg export 退出码 0 不够，文件须存在、
                // 非空、首行是 .reg 头且含键段、SHA256 写进清单，任一
                // 不过视为备份失败、不删除原键。读失败也不算键不存在。
                + @"function Bak($k){try{if(-not(Test-Path $k -ea Stop)){return $true};"
                + @"if(-not(Test-Path $global:b)){ni $global:b -Type Directory -Force -ea Stop >$null};"
                + @"$rp=$k.Replace('Registry::HKEY_USERS\','HKU\').Replace('HKLM:\','HKLM\').Replace('HKCU:\','HKCU\');"
                + @"$f=$global:b+'\'+($rp -replace '[^A-Za-z0-9]+','_')+'-'+$rp.GetHashCode().ToString().Replace('-','x')+'.reg';"
                + @"$rout=& reg.exe export $rp $f /y 2>&1;if($LASTEXITCODE){throw ('reg export 失败 '+$LASTEXITCODE+' '+($rout -join ' ')+' 目标='+$f)};"
                + @"$fi=gi $f -ea Stop;if($fi.Length -le 0){throw '备份为空'};"
                + @"$head=@(gc $f -TotalCount 4 -ea Stop);"
                + @"if($head.Count -eq 0 -or $head[0] -notmatch 'Windows Registry Editor Version|REGEDIT4'){throw '备份头不正确'};"
                + @"if(-not($head -match '^\[')){throw '备份无键段'};"
                + @"$sha=(Get-FileHash $f -Algorithm SHA256 -ea Stop).Hash;"
                + @"ac ($global:b+'\backup-manifest.txt') ($sha+' '+$fi.Name+' '+$rp) -Encoding UTF8 -ea Stop;return $true}"
                + @"catch{Fail('备份失败未删 '+$k+':'+$_);return $false}};"
                // 取所有权+授予管理员完全控制（PolicyManager/Enrollments 等键归
                // SYSTEM 所有，管理员直接删会被 ACL 拒绝）。递归有预算上限，
                // 大树（如 PolicyManager 2 万值）靠 MDM 的 SYSTEM 任务兜底。
                + @"$sid=[System.Security.Principal.SecurityIdentifier]'S-1-5-32-544';"
                + @"$RR=[System.Security.AccessControl.RegistryRights];"
                + @"$rights=$RR::TakeOwnership -bor $RR::ChangePermissions -bor $RR::ReadKey;"
                + @"$rule=New-Object System.Security.AccessControl.RegistryAccessRule($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow');"
                + @"function OwnRec($h,$r,$d){if($global:ob-- -le 0){return};"
                + @"try{$k=$h.OpenSubKey($r,2,$global:rights);if($null -eq $k){return};$subs=@();"
                + @"try{$a=$k.GetAccessControl();$a.SetOwner($global:sid);$k.SetAccessControl($a);"
                + @"$a=$k.GetAccessControl();$a.AddAccessRule($global:rule);$k.SetAccessControl($a);"
                + @"$subs=@($k.GetSubKeyNames())}finally{$k.Close()};"
                + @"if($d -lt 6){foreach($x in $subs){OwnRec $h ($r+'\'+$x) ($d+1)}}}catch{}};"
                + @"function OwnKey($k){$global:ob=3000;$RG=[Microsoft.Win32.Registry];try{"
                + @"if($k.StartsWith('HKLM:\')){OwnRec $RG::LocalMachine $k.Substring(6) 0}"
                + @"elseif($k.StartsWith('HKCU:\')){OwnRec $RG::CurrentUser $k.Substring(6) 0}"
                + @"elseif($k.StartsWith('Registry::HKEY_USERS\')){OwnRec $RG::Users $k.Substring(21) 0}}catch{}};"
                // 逐项回读：Test-Path/读值失败不算「不存在」；删除后
                // 再读一次，仍存在即记失败，不恒报成功。
                // 已优化项的策略值保留：含受保护值的键逐值清理，
                // 只删非受保护值，空子键顺带删除，受保护值与祖先键保留。
                + @"function HasKeep($k){$p=$k.ToLower();foreach($x in $keep.Keys){"
                + @"if($x.StartsWith($p+'|') -or $x.StartsWith($p+'\')){return $true}};return $false};"
                + @"function CleanKey($k){try{$i=gi $k -ea Stop}"
                + @"catch{Fail('读失败未删 '+$k+':'+$_);return};"
                + @"foreach($s in @($i.GetSubKeyNames())){CleanKey ($k+'\'+$s)};"
                + @"foreach($v in @($i.GetValueNames())){DelVal $k $v};"
                + @"try{$i=gi $k -ea Stop;"
                + @"if($i.GetValueNames().Count -eq 0 -and $i.GetSubKeyNames().Count -eq 0){"
                + @"try{ri $k -Force -ea Stop}catch{OwnKey $k;ri $k -Force -ea Stop}}}"
                + @"catch{if(Test-Path $k -ea 0){Fail($k+':空键删除失败 '+$_)}}};"
                // DelKey: ri 删不掉（如 Printers 键报 subkey does not exist）
                // 时 OwnKey 后再 ri、最后 reg.exe delete 兜底；删后键被系统
                // 重建成空骨架（无值无子键，如 spooler 重建 Printers）算成功；
                // 失败只记一条，不重复报删后仍存在。
                + @"function RegPath($k){$k.Replace('Registry::HKEY_USERS\','HKU\').Replace('HKLM:\','HKLM\').Replace('HKCU:\','HKCU\')};"
                + @"function KeyEmpty($k){try{$i=gi $k -ea Stop;"
                + @"return ($i.GetValueNames().Count -eq 0 -and $i.GetSubKeyNames().Count -eq 0)}catch{return $false}};"
                + @"function DelKey($k){try{$e=Test-Path $k -ea Stop}"
                + @"catch{Fail('读失败未删 '+$k+':'+$_);return};"
                + @"if(-not $e){return};if(-not(Bak $k)){return};"
                + @"if(HasKeep $k){CleanKey $k;return};"
                + @"$err='';try{ri $k -Recurse -Force -ea Stop}catch{$err=''+$_;"
                + @"OwnKey $k;try{ri $k -Recurse -Force -ea Stop;$err=''}catch{$err=''+$_;"
                + @"$rout=& reg.exe delete (RegPath $k) /f 2>&1;"
                + @"if($LASTEXITCODE -eq 0){$err=''}else{$err='reg delete '+$LASTEXITCODE+' '+($rout -join ' ')}}}"
                + @"try{if(Test-Path $k -ea Stop){if(KeyEmpty $k){return};"
                + @"Fail($k+':删后仍存在 '+$err)}}"
                + @"catch{Fail($k+':删后回读失败 '+$_)}};"
                // DelVal 的备份由调用方整键 Bak 先行（见 PolicyCleanCommand）。
                + @"function Names($k){@((gi $k -ea Stop).GetValueNames())};"
                + @"function DelVal($k,$n){if($keep.ContainsKey(($k+'|'+$n).ToLower())){return};"
                + @"try{if(-not(Test-Path $k -ea Stop)){return};"
                + @"if((Names $k) -notcontains $n){return};"
                + @"rp $k -Name $n -Force -ea Stop;"
                + @"if((Names $k) -contains $n){Fail($k+'\'+$n+':删后仍存在')}}"
                + @"catch{Fail($k+'\'+$n+':'+$_)}};";
            string post =
                "if($fails.Count){Write-Output ('清理失败 '+$fails.Count+' 项:');"
                + "$fails|%{Write-Output $_};"
                + "if(Test-Path $b){Write-Output ('备份目录: '+$b)};exit 1};"
                + "if(Test-Path $b){Write-Output ('清理完成,备份目录: '+$b)}"
                + "else{Write-Output '清理完成(无可删项)'};exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + pre + script + post + "\"";
        }

        public static string PolicyCleanCommand() { return PolicyCleanCommand(false); }
        public static string PolicyCleanCommand(bool forExecution)
        {
            // 命令经 cmd /c 执行有 8191 字符上限：策略根用「前缀 x 后缀」循环
            // 生成，不逐条展开完整路径（展开含桌面用户 SID 时会超限被截断）。
            List<string> winSuffix = new List<string>();
            List<string> msSuffix = new List<string>();
            const string winPre = @"SOFTWARE\Policies\Microsoft\Windows\";
            const string msPre = @"SOFTWARE\Policies\Microsoft\";
            foreach (string rel in PolicyRelRoots)
            {
                if (rel.StartsWith(winPre)) winSuffix.Add(rel.Substring(winPre.Length));
                else if (rel.StartsWith(msPre)) msSuffix.Add(rel.Substring(msPre.Length));
            }
            List<string> winPrefixes = new List<string>();
            List<string> msPrefixes = new List<string>();
            List<string> cvPrefixes = new List<string>();
            string[] hives = new string[] { "HKLM:", "HKCU:" };
            foreach (string h in hives)
            {
                winPrefixes.Add(h + "\\" + winPre);
                msPrefixes.Add(h + "\\" + msPre);
                cvPrefixes.Add(h + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\");
            }
            string sid = DesktopSid();
            if (sid.Length > 0)
            {
                string u = "Registry::HKEY_USERS\\" + sid + "\\";
                winPrefixes.Add(u + winPre);
                msPrefixes.Add(u + msPre);
                cvPrefixes.Add(u + @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\");
            }
            List<string> wow = new List<string>();
            foreach (string rel in PolicyHklmRoots) wow.Add("HKLM:\\" + rel);
            string script =
                "$p=@(" + PsQuoteList(winPrefixes) + "); $n='" + string.Join(",", winSuffix.ToArray())
                + "'.Split(','); foreach($a in $p){foreach($x in $n){DelKey ($a+$x)}}; "
                + "$p=@(" + PsQuoteList(msPrefixes) + "); $n='" + string.Join(",", msSuffix.ToArray())
                + "'.Split(','); foreach($a in $p){foreach($x in $n){DelKey ($a+$x)}}; "
                + "$r=@(" + PsQuoteList(wow) + "); foreach($k in $r){DelKey $k}; "
                + "$p=@(" + PsQuoteList(cvPrefixes) + "); "
                + "$n='" + string.Join(",", ExplorerPolicyValues) + "'.Split(','); "
                // 删值前先整键备份 Explorer（含 DisallowRun/RestrictRun 子键），备份失败跳过该键
                + "foreach($a in $p){ if(Bak ($a+'Explorer')){foreach($v in $n){DelVal ($a+'Explorer') $v}}; "
                + "DelKey ($a+'Explorer\\DisallowRun'); DelKey ($a+'Explorer\\RestrictRun') }; "
                + "$n='" + string.Join(",", SystemPolicyValues) + "'.Split(','); "
                + "foreach($a in $p){ if(Bak ($a+'System')){foreach($v in $n){DelVal ($a+'System') $v}} }; "
                + "$n='" + string.Join(",", CvPolicySubKeys) + "'.Split(','); "
                + "foreach($a in $p){foreach($x in $n){DelKey ($a+$x)}}; "
                // Windows Update 暂停/策略残留在 UX Settings 里也会让更新页显示组织管理
                + "$n='" + string.Join(",", UxSettingsValues) + "'.Split(','); "
                + "if(Bak 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UX\\Settings')"
                + "{foreach($v in $n){DelVal 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UX\\Settings' $v}}; "
                + "if(Bak 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UpdatePolicy\\Settings')"
                + "{foreach($v in $n){DelVal 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UpdatePolicy\\Settings' $v}}; ";
            return PsCommand(script, forExecution ? WriteKeepFile() : null);
        }

        public static string EdgeCleanCommand() { return EdgeCleanCommand(false); }
        public static string EdgeCleanCommand(bool forExecution)
        {
            List<string> roots = new List<string>();
            AddPsPaths(roots, EdgeRelRoots, true);
            roots.Add(@"HKLM:\SOFTWARE\WOW6432Node\Policies\Microsoft\Edge");
            roots.Add(@"HKLM:\SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate");
            return PsCommand("$r=@(" + PsQuoteList(roots)
                + "); foreach($k in $r){DelKey $k}; ",
                forExecution ? WriteKeepFile() : null);
        }

        public static string MdmCleanCommand()
        {
            // 只删登记/策略子键，绝不整键删系统骨架根：
            // PolicyManager 含 providers/default（CSP 注册表）、Enrollments
            // 含 EnrollmentState/Type、Provisioning\SyncML 是默认 URI 表、
            // DMClient/EnterpriseResourceManager/WorkplaceJoin 也是系统
            // 常驻根，整键删除后 Windows 设置会闪退（2026-12-31 实测）。
            // 清理范围与残留计数口径对齐：有效登记（ProviderID/UPN）、
            // PolicyManager\current 策略（保留 knobs 电源默认值）、
            // WorkplaceJoin 租户，外加 OMADM 账户/DMClient 登记 GUID/
            // EnterpriseResourceManager 子键。删前整键备份，删不掉取
            // 所有权重试，仍残留如实记失败，不再用 SYSTEM 任务整根删。
            List<string> enrollRoots = new List<string>();
            enrollRoots.Add(@"HKLM:\SOFTWARE\Microsoft\Enrollments");
            enrollRoots.Add(@"HKCU:\Software\Microsoft\Enrollments");
            string sid = DesktopSid();
            if (sid.Length > 0) enrollRoots.Add("Registry::HKEY_USERS\\" + sid + @"\Software\Microsoft\Enrollments");
            string script =
                // 停 dmwappushservice 防清理中途重写登记键，按原状态恢复
                "$svc=Get-Service dmwappushservice -ea 0; $abort=$false; "
                + "$wasRunning=$false; "
                + "if($null -ne $svc){ try{ if($svc.Status -eq 'StartPending'){ $svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $svc.Refresh() } "
                + "elseif($svc.Status -eq 'StopPending'){ $svc.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)); $svc.Refresh() }; "
                + "$wasRunning=($svc.Status -eq 'Running'); "
                + "if($wasRunning){ Stop-Service dmwappushservice -Force -ea Stop; "
                + "$svc.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) } } "
                + "catch{ $fails+=('停 dmwappushservice 失败，已中止 MDM 清理未删除: '+$_); $abort=$true } }; "
                + "if($abort){ if($wasRunning){ try{ Start-Service dmwappushservice -ea 0 }catch{} }; "
                + "Write-Output ('清理失败 '+$fails.Count+' 项:'); $fails|%{Write-Output $_}; exit 1 }; "
                // DelSub：备份父键后按谓词删子键；DelVals：删键下全部值
                + "function DelSub($k,$pred){ try{$e=Test-Path $k -ea Stop}catch{Fail('读失败未删 '+$k+':'+$_);return}; "
                + "if(-not $e){return}; if(-not(Bak $k)){return}; "
                + "foreach($s in @((gi $k -ea Stop).GetSubKeyNames())){ $full=$k+'\\'+$s; $do=$false; "
                + "try{$do=[bool](& $pred $s $full)}catch{$do=$false}; if($do){ "
                + "try{ri $full -Recurse -Force -ea Stop}catch{OwnKey $full; "
                + "try{ri $full -Recurse -Force -ea Stop}catch{Fail($full+':'+$_)}}; "
                + "try{if(Test-Path $full -ea Stop){Fail($full+':删后仍存在')}}"
                + "catch{Fail($full+':删后回读失败 '+$_)} } } }; "
                + "function DelVals($k){ try{$e=Test-Path $k -ea Stop}catch{Fail('读失败未删 '+$k+':'+$_);return}; "
                + "if(-not $e){return}; if(-not(Bak $k)){return}; "
                + "foreach($v in @((gi $k -ea Stop).GetValueNames())){DelVal $k $v} }; "
                // 有效 MDM 登记子键（保留 EnrollmentState/Type 骨架）
                + "$r=@(" + PsQuoteList(enrollRoots) + "); "
                + "foreach($k in $r){ DelSub $k {param($s,$f) $v=gp $f -ea 0; "
                + "($null -ne $v) -and (($v.ProviderID) -or ($v.UPN))} }; "
                // PolicyManager 当前策略（保留 providers/default/current
                // 骨架与 knobs 电源默认值）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\PolicyManager\\current\\device' "
                + "{param($s,$f) $s -ne 'knobs'}; "
                + "DelVals 'HKLM:\\SOFTWARE\\Microsoft\\PolicyManager\\current\\device'; "
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\PolicyManager\\current\\user' "
                + "{param($s,$f) $true}; "
                + "DelVals 'HKLM:\\SOFTWARE\\Microsoft\\PolicyManager\\current\\user'; "
                // OMADM 登记账户（保留 Provisioning/SyncML 默认 URI 表）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\Provisioning\\OMADM\\Accounts' "
                + "{param($s,$f) @((gi $f -ea 0).GetValueNames()).Count -gt 0 -or @((gi $f -ea 0).GetSubKeyNames()).Count -gt 0}; "
                // DMClient 登记 GUID 子键（保留根与 Poll 等系统子键）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\DMClient' "
                + "{param($s,$f) $s -match '[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}'}; "
                // EnterpriseResourceManager 子键（保留根）
                // ERM 只删登记 GUID 子键，Tracked 等系统子键是骨架不碰
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\EnterpriseResourceManager' "
                + "{param($s,$f) $s -match '[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}'}; "
                // WorkplaceJoin 租户登记（保留根）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\WorkplaceJoin\\JoinInfo' "
                + "{param($s,$f) $v=gp $f -ea 0; "
                + "($null -ne $v) -and (($v.TenantId) -or ($v.UserEmail))}; "
                + "if($wasRunning){ try{ Start-Service dmwappushservice -ea Stop; "
                + "$svc=Get-Service dmwappushservice -ea Stop; "
                + "$svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $svc.Refresh(); "
                + "if($svc.Status -ne 'Running'){ $fails+=('dmwappushservice 回读未运行: '+$svc.Status) } } "
                + "catch{ $fails+=('启 dmwappushservice: '+$_) } }; "
                // EnterpriseMgmt 任务：导出 XML 并校验非空含 <Task，
                // 注销后回读确认任务已消失；枚举失败不算无任务。
                + "$t=@(); try{ $t=@(Get-ScheduledTask -TaskPath '\\Microsoft\\Windows\\EnterpriseMgmt\\*' -ea Stop) } "
                + "catch{ if($_ -notmatch 'No MSFT_ScheduledTask|找不到|not found'){ "
                + "$fails+=('枚举 EnterpriseMgmt 任务失败: '+$_) } }; "
                + "foreach($x in $t){ try{ if(-not (Test-Path $b)){New-Item -ItemType Directory -Force $b -ea Stop >$null}; "
                + "$xf=Join-Path $b (('task-'+$x.TaskName) -replace '[^A-Za-z0-9]+','_' + '.xml'); "
                + "Export-ScheduledTask -InputObject $x -ea Stop | Set-Content $xf -Encoding Unicode -ea Stop; "
                + "$xml=Get-Content $xf -Raw -ea Stop; "
                + "if([string]::IsNullOrWhiteSpace($xml) -or $xml -notmatch '<Task'){ throw '任务 XML 校验失败未注销' }; "
                + "Unregister-ScheduledTask -InputObject $x -Confirm:$false -ea Stop; "
                + "$still=Get-ScheduledTask -TaskPath $x.TaskPath -TaskName $x.TaskName -ea 0; "
                + "if($null -ne $still){ $fails+=('任务 '+$x.TaskPath+$x.TaskName+' 注销后仍存在') } } "
                + "catch{ $fails+=('任务 '+$x.TaskPath+$x.TaskName+':'+$_) } }; ";
            return PsCommand(script);
        }

        // 本地组策略文件：只删 Registry.pol（先整目录备份），gpupdate 后不再重新应用。
        // 同时清组策略历史/状态缓存。域下发的策略不在此文件里，删了也会被重新下发。
        public static string LocalGpoCleanCommand()
        {
            // 不删 Group Policy\History/State：那是 gpclient 常驻状态键，
            // 整键删会让组策略/设置状态异常；删 Registry.pol 已足够，
            // gpupdate 后状态由系统自行重建。
            string script =
                "$g=Join-Path $env:SystemDrive ('WinTune-GPO-Backup-'+(Get-Date -Format yyyyMMdd-HHmmss-fff)+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8)); "
                + "$src=@(($env:SystemRoot+'\\System32\\GroupPolicy'),($env:SystemRoot+'\\System32\\GroupPolicyUsers')); "
                + "foreach($s in $src){ try{ $srcExists=Test-Path $s -ErrorAction Stop } "
                + "catch{ $fails+=('读取失败,未删除 Registry.pol: '+$s+' : '+$_.Exception.Message); continue }; "
                + "if($srcExists){ $ok=$true; $dst=Join-Path $g (Split-Path $s -Leaf); "
                + "try{ if(-not (Test-Path $g)){New-Item -ItemType Directory -Force $g -ErrorAction Stop | Out-Null}; "
                + "Copy-Item $s $dst -Recurse -Force -ErrorAction Stop; "
                // 备份校验完整性：逐文件比对相对路径/大小/SHA256，
                // 源文件在备份中缺失或不一致就不删 Registry.pol。
                + "$srcFiles=@(Get-ChildItem $s -Recurse -File -Force -ErrorAction Stop); "
                + "foreach($sf in $srcFiles){ $rel=$sf.FullName.Substring($s.Length); "
                + "$df=$dst+$rel; if(-not (Test-Path -LiteralPath $df)){ throw ('备份缺文件 '+$rel) }; "
                + "if((Get-Item -LiteralPath $df -ErrorAction Stop).Length -ne $sf.Length){ throw ('备份大小不一致 '+$rel) }; "
                + "if((Get-FileHash -LiteralPath $df -Algorithm SHA256 -ErrorAction Stop).Hash -ne "
                + "(Get-FileHash -LiteralPath $sf.FullName -Algorithm SHA256 -ErrorAction Stop).Hash){ throw ('备份哈希不一致 '+$rel) } } } "
                + "catch{ $ok=$false; $fails+=('备份失败或校验不完整,未删除 Registry.pol: '+$s+' : '+$_.Exception.Message) }; "
                + "if($ok){ try{ $pols=@(Get-ChildItem $s -Recurse -File -Force -ErrorAction Stop | "
                + "Where-Object{ ($_.Name -eq 'Registry.pol' -and $_.Length -gt 8) -or "
                + "($_.FullName -match '\\\\Preferences\\\\' -and $_.Extension -eq '.xml') -or "
                + "($_.FullName -match '\\\\Scripts\\\\') }) } "
                + "catch{ $pols=@(); $fails+=('枚举组策略残留文件失败: '+$s+' : '+$_.Exception.Message) }; "
                + "foreach($pol in $pols){ try{ Remove-Item -LiteralPath $pol.FullName -Force -ErrorAction Stop; "
                + "if(Test-Path -LiteralPath $pol.FullName -ErrorAction Stop){ $fails+=($pol.FullName+' : 删除后回读仍存在') } } "
                + "catch{ $fails+=($pol.FullName+' : '+$_.Exception.Message) } }; "
                + "try{ $leftPol=@(Get-ChildItem $s -Recurse -File -Force -ErrorAction Stop | "
                + "Where-Object{ ($_.Name -eq 'Registry.pol' -and $_.Length -gt 8) -or "
                + "($_.FullName -match '\\\\Preferences\\\\' -and $_.Extension -eq '.xml') -or "
                + "($_.FullName -match '\\\\Scripts\\\\') }); "
                + "if($leftPol.Count -gt 0){ $fails+=($s+' : 残留组策略文件 '+$leftPol.Count+' 个') } } "
                + "catch{ $fails+=($s+' : 组策略文件残留回读失败 '+$_.Exception.Message) } } } }; "
                + "if(Test-Path $g){ Write-Output ('组策略文件备份目录: '+$g) }; ";
            return PsCommand(script);
        }

        // ===== 残留判定统一口径 =====
        // 状态检测（ResidualCount）、「检测残留策略」扫描（Scan）与实际
        // 清理命令共用同一份清单与同一计数规则：
        //  - 只数「值」，空骨架键（系统常驻/清理后自动重建的空键）不计，
        //    免得清理干净后状态又翻回未优化、扫描却报干净；
        //  - 清理会删的每一处都计数（含桌面用户与当前管理员两个 HKCU、
        //    DisallowRun/RestrictRun、Windows Update UX 暂停值），
        //    免得有残留却因计数为 0 在界面里触发不了清理；
        //  - MDM 只数有意义的登记/策略（有效登记 ProviderID/UPN、
        //    PolicyManager\current 除 knobs 电源默认值外的值、
        //    WorkplaceJoin 租户信息），Enrollments 的
        //    EnrollmentState/Type、Provisioning\SyncML 的默认 URI 表、
        //    OMADM 日志、knobs 电源默认值都是系统骨架/默认值，不计。
        //    清理命令仍整键删除这些根（触发时一并清掉）。
        class HiveRef
        {
            public string Kind, Label;
            public HiveRef(string kind, string label) { Kind = kind; Label = label; }
        }
        class CountLine
        {
            public string Label;
            public int Count;
            public CountLine(string label, int count) { Label = label; Count = count; }
        }

        // HKLM + 桌面用户 HKCU（Reg.OpenKey 的 HKCU 已映射到桌面 SID）；
        // 提权账户与桌面用户不同时再加当前管理员 HKCU 一份，
        // 与清理命令删的 HKCU + HKEY_USERS\<桌面SID> 两份对齐。
        static List<HiveRef> PolicyHives()
        {
            List<HiveRef> list = new List<HiveRef>();
            list.Add(new HiveRef("HKLM", "HKLM"));
            bool split = DesktopSid().Length > 0;
            list.Add(new HiveRef("HKCU", split ? "HKCU（桌面用户）" : "HKCU"));
            if (split) list.Add(new HiveRef("HKCU_CURRENT", "HKCU（当前管理员）"));
            return list;
        }
        static List<HiveRef> UserHives()
        {
            List<HiveRef> list = new List<HiveRef>();
            bool split = DesktopSid().Length > 0;
            list.Add(new HiveRef("HKCU", split ? "HKCU（桌面用户）" : "HKCU"));
            if (split) list.Add(new HiveRef("HKCU_CURRENT", "HKCU（当前管理员）"));
            return list;
        }

        static RegistryKey OpenOrgKey(string kind, string path)
        {
            if (kind == "HKCU_CURRENT")
            {
                RegistryView view = Environment.Is64BitOperatingSystem
                    ? RegistryView.Registry64 : RegistryView.Registry32;
                RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                return baseKey.OpenSubKey(path, false);
            }
            return Reg.OpenKey(kind, path, false);
        }

        // 递归数一个键下的值个数；键不存在/空骨架键 = 0。
        // excludeSub：跳过该名字的直接子键（如 knobs、Logger）。
        // 读取失败（权限/键在枚举后打不开等）返回 -1 = 未知：
        // 绝不能当 0，否则状态假报已清理干净、清理项触发不了。
        static int CountKeyValues(string kind, string path, string excludeSub)
        {
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null) return 0;
                    return CountKeyValuesRec(k, kind, path, excludeSub, true);
                }
            }
            catch { return -1; }
        }
        static int CountKeyValuesRec(RegistryKey k, string kind, string path,
            string excludeSub, bool top)
        {
            int n = 0;
            bool mayProtect = MayHaveProtected(kind, path);
            foreach (string name in k.GetValueNames())
            {
                // 已优化项自己写的策略值不计残留
                if (mayProtect && IsProtected(kind, path, name,
                        k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames)))
                    continue;
                n++;
            }
            foreach (string sub in k.GetSubKeyNames())
            {
                if (top && excludeSub != null
                    && string.Equals(sub, excludeSub, StringComparison.OrdinalIgnoreCase))
                    continue;
                using (RegistryKey sk = k.OpenSubKey(sub, false))
                {
                    // 枚举得到却打不开：读失败，未知（异常上抛同样 -1）
                    if (sk == null) return -1;
                    int subCount = CountKeyValuesRec(sk, kind, path + "\\" + sub, null, false);
                    if (subCount < 0) return -1;
                    n += subCount;
                }
            }
            return n;
        }
        static int CountListedValues(string kind, string path, string[] names)
        {
            int n = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null) return 0;
                    HashSet<string> present = new HashSet<string>(
                        k.GetValueNames(), StringComparer.OrdinalIgnoreCase);
                    foreach (string name in names)
                    {
                        if (!present.Contains(name)) continue;
                        if (IsProtected(kind, path, name,
                                k.GetValue(name, null,
                                    RegistryValueOptions.DoNotExpandEnvironmentNames)))
                            continue; // 已优化项自己写的策略值不计残留
                        n++;
                    }
                }
            }
            catch { return -1; }
            return n;
        }
        // 有效 MDM 登记：子键带 ProviderID 或 UPN。系统自带的
        // EnrollmentState/EnrollmentType 条目不算登记残留。
        static int CountValidEnrollments(string kind, string path, List<string> summary)
        {
            int n = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null) return 0;
                    foreach (string sub in k.GetSubKeyNames())
                    {
                        using (RegistryKey sk = k.OpenSubKey(sub, false))
                        {
                            if (sk == null) return -1; // 枚举得到却打不开 = 未知
                            string provider = Convert.ToString(sk.GetValue("ProviderID"));
                            string upn = Convert.ToString(sk.GetValue("UPN"));
                            if (provider.Length == 0 && upn.Length == 0) continue;
                            n++;
                            if (summary != null && summary.Count < 10)
                                summary.Add("    登记 " + sub
                                    + (provider.Length > 0 ? " ProviderID=" + provider : "")
                                    + (upn.Length > 0 ? " UPN=" + MaskUpn(upn) : ""));
                        }
                    }
                }
            }
            catch { return -1; }
            return n;
        }
        static int CountWorkplaceJoin()
        {
            int n = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM",
                    @"SOFTWARE\Microsoft\WorkplaceJoin\JoinInfo", false))
                {
                    if (k == null) return 0;
                    foreach (string sub in k.GetSubKeyNames())
                        using (RegistryKey sk = k.OpenSubKey(sub, false))
                        {
                            if (sk == null) return -1;
                            if (Convert.ToString(sk.GetValue("TenantId")).Length > 0
                                || Convert.ToString(sk.GetValue("UserEmail")).Length > 0) n++;
                        }
                }
            }
            catch { return -1; }
            return n;
        }
        // GUID 命名子键数（DMClient/EnterpriseResourceManager 登记）；
        // Tracked 等系统骨架子键不计、清理也不删。
        static int CountGuidSubKeys(string path)
        {
            int n = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM", path, false))
                {
                    if (k == null) return 0;
                    foreach (string sub in k.GetSubKeyNames())
                        if (System.Text.RegularExpressions.Regex.IsMatch(sub,
                            "[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}"))
                            n++;
                }
            }
            catch { return -1; }
            return n;
        }
        // OMADM 账户：有值/有子键的子键才算账户残留（空骨架不计）。
        static int CountOmadmAccounts()
        {
            int n = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM",
                    @"SOFTWARE\Microsoft\Provisioning\OMADM\Accounts", false))
                {
                    if (k == null) return 0;
                    foreach (string sub in k.GetSubKeyNames())
                        using (RegistryKey sk = k.OpenSubKey(sub, false))
                        {
                            if (sk == null) return -1;
                            if (sk.GetValueNames().Length > 0
                                || sk.GetSubKeyNames().Length > 0) n++;
                        }
                }
            }
            catch { return -1; }
            return n;
        }
        // EnterpriseMgmt 计划任务文件数（清理注销任务，与计数同口径；
        // 旧版只删不数，仅剩任务时状态假报已优化、自动跳过删不掉）。
        static int CountEnterpriseMgmtTasks()
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    @"System32\Tasks\Microsoft\Windows\EnterpriseMgmt");
                if (!Directory.Exists(dir)) return 0;
                return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length;
            }
            catch { return -1; }
        }
        static List<CountLine> MdmBreakdown(List<string> enrollSummary)
        {
            List<CountLine> lines = new List<CountLine>();
            int enroll = CountValidEnrollments("HKLM",
                @"SOFTWARE\Microsoft\Enrollments", enrollSummary);
            foreach (HiveRef h in UserHives())
            {
                int more = CountValidEnrollments(h.Kind,
                    @"Software\Microsoft\Enrollments", enrollSummary);
                enroll = (enroll < 0 || more < 0) ? -1 : enroll + more;
            }
            lines.Add(new CountLine("有效 MDM 登记（ProviderID/UPN）", enroll));
            lines.Add(new CountLine(@"PolicyManager\current\device 策略值（除 knobs 电源默认值）",
                CountKeyValues("HKLM", @"SOFTWARE\Microsoft\PolicyManager\current\device", "knobs")));
            lines.Add(new CountLine(@"PolicyManager\current\user 策略值",
                CountKeyValues("HKLM", @"SOFTWARE\Microsoft\PolicyManager\current\user", null)));
            lines.Add(new CountLine("WorkplaceJoin 租户登记", CountWorkplaceJoin()));
            lines.Add(new CountLine("OMADM 登记账户", CountOmadmAccounts()));
            lines.Add(new CountLine("DMClient 登记 GUID",
                CountGuidSubKeys(@"SOFTWARE\Microsoft\DMClient")));
            lines.Add(new CountLine("EnterpriseResourceManager 登记 GUID",
                CountGuidSubKeys(@"SOFTWARE\Microsoft\EnterpriseResourceManager")));
            lines.Add(new CountLine("EnterpriseMgmt 计划任务", CountEnterpriseMgmtTasks()));
            return lines;
        }
        // null = 读取失败（未知）。本地组策略残留文件：>8 字节的
        // Registry.pol + Preferences\*.xml（组策略首选项，gpupdate
        // 会按它重新应用注册表/任务/服务）+ Scripts 下脚本文件。
        // 只删 Registry.pol 不删后两者，刷新后限制还会回来。
        // 目录骨架保留，只删文件。
        static bool IsGpoResidualFile(string f)
        {
            string name = Path.GetFileName(f);
            if (string.Equals(name, "Registry.pol", StringComparison.OrdinalIgnoreCase))
                return new FileInfo(f).Length > 8;
            string norm = f.Replace('/', '\\');
            if (norm.IndexOf(@"\Preferences\", StringComparison.OrdinalIgnoreCase) >= 0
                && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                return true;
            if (norm.IndexOf(@"\Scripts\", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }
        static List<string> GpoPolFiles()
        {
            List<string> files = new List<string>();
            try
            {
                string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                foreach (string dir in new string[] {
                    Path.Combine(sysRoot, @"System32\GroupPolicy"),
                    Path.Combine(sysRoot, @"System32\GroupPolicyUsers") })
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string f in Directory.GetFiles(dir, "*",
                        SearchOption.AllDirectories))
                    {
                        if (IsGpoResidualFile(f)) files.Add(f);
                    }
                }
            }
            catch { return null; }
            return files;
        }

        static readonly object ResidualGate = new object();
        static readonly Dictionary<string, int> ResidualCache = new Dictionary<string, int>();
        static readonly Dictionary<string, DateTime> ResidualCacheAt = new Dictionary<string, DateTime>();
        static readonly Dictionary<string, object> ResidualLocks = new Dictionary<string, object>();
        static int ResidualGen = 0;
        public static void InvalidateCache()
        {
            lock (ResidualGate) { ResidualCache.Clear(); ResidualCacheAt.Clear(); ResidualGen++; }
        }

        // 残留计数（状态检测用）：0 = 已清理干净，-1 = 读取失败（未知，
        // 调用方须显示未知、Verify 须失败，绝不假报已清理）。口径见上方统一规则；
        // 5 秒缓存防列表刷新反复递归数注册表，命令执行后由
        // CmdState.Invalidate 清掉，回读验证读最新值。
        // 按 kind 加锁：四类计数可并行（列表页后台探测），同类只数一次。
        public static int ResidualCount(string kind)
        {
            object kindLock;
            lock (ResidualGate)
            {
                int cached; DateTime at;
                if (ResidualCache.TryGetValue(kind, out cached)
                    && ResidualCacheAt.TryGetValue(kind, out at)
                    && (DateTime.Now - at).TotalSeconds < 5)
                    return cached;
                if (!ResidualLocks.TryGetValue(kind, out kindLock))
                {
                    kindLock = new object();
                    ResidualLocks[kind] = kindLock;
                }
            }
            lock (kindLock)
            {
                lock (ResidualGate)
                {
                    int cached; DateTime at;
                    if (ResidualCache.TryGetValue(kind, out cached)
                        && ResidualCacheAt.TryGetValue(kind, out at)
                        && (DateTime.Now - at).TotalSeconds < 5)
                        return cached;
                }
                int gen0;
                lock (ResidualGate) gen0 = ResidualGen;
                int n = ResidualCountFresh(kind);
                if (n >= 0) // 未知不缓存，下次探测重试读取
                {
                    lock (ResidualGate)
                    {
                        // 计数期间缓存被失效（刚清理过）：旧结果不写回
                        if (gen0 == ResidualGen)
                        {
                            ResidualCache[kind] = n;
                            ResidualCacheAt[kind] = DateTime.Now;
                        }
                    }
                }
                return n;
            }
        }
        static int AddCount(int total, int part)
        {
            return (total < 0 || part < 0) ? -1 : total + part;
        }
        static int ResidualCountFresh(string kind)
        {
            EnsureCatalog();
            int n = 0;
            try
            {
                if (kind == "policy")
                {
                    foreach (HiveRef h in PolicyHives())
                    {
                        foreach (string rel in PolicyRelRoots)
                            n = AddCount(n, CountKeyValues(h.Kind, rel, null));
                        n = AddCount(n, CountListedValues(h.Kind,
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                            ExplorerPolicyValues));
                        n = AddCount(n, CountListedValues(h.Kind,
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
                            SystemPolicyValues));
                        foreach (string sub in new string[] { "DisallowRun", "RestrictRun" })
                            n = AddCount(n, CountKeyValues(h.Kind,
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\" + sub,
                                null));
                        foreach (string sub in CvPolicySubKeys)
                            n = AddCount(n, CountKeyValues(h.Kind,
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\" + sub,
                                null));
                    }
                    foreach (string rel in PolicyHklmRoots)
                        n = AddCount(n, CountKeyValues("HKLM", rel, null));
                    n = AddCount(n, CountListedValues("HKLM",
                        @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", UxSettingsValues));
                    n = AddCount(n, CountListedValues("HKLM",
                        @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\Settings", UxSettingsValues));
                }
                else if (kind == "edge")
                {
                    foreach (HiveRef h in PolicyHives())
                        foreach (string rel in EdgeRelRoots)
                            n = AddCount(n, CountKeyValues(h.Kind, rel, null));
                    n = AddCount(n, CountKeyValues("HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge", null));
                    n = AddCount(n, CountKeyValues("HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate", null));
                }
                else if (kind == "mdm")
                {
                    foreach (CountLine line in MdmBreakdown(null))
                        n = AddCount(n, line.Count);
                }
                else if (kind == "gpo")
                {
                    List<string> pol = GpoPolFiles();
                    n = pol == null ? -1 : pol.Count;
                }
                else return -1;
            }
            catch { return -1; }
            return n;
        }

        // ================= 检测残留策略 =================

        static string FormatValue(object v)
        {
            if (v == null) return "(空)";
            string s;
            if (v is byte[])
            {
                byte[] b = (byte[])v;
                s = BitConverter.ToString(b, 0, Math.Min(b.Length, 32)).Replace("-", "");
                if (b.Length > 32) s += "…(" + b.Length + " 字节)";
            }
            else if (v is string[]) s = string.Join("; ", (string[])v);
            else s = Convert.ToString(v);
            if (s.Length > 120) s = s.Substring(0, 120) + "…";
            return s;
        }

        // 本次检测已计过的值（hive\\路径\\值名），各节重叠时只计一次。
        static HashSet<string> scanSeen;
        // 本次检测跳过的已优化策略值数（不计残留，结论单列说明）
        static int scanSkipped;
        // 本次检测任一处读取失败：结论只能报未知，不能报干净。
        static bool scanReadFailed;
        static string CountText(int n)
        {
            return n < 0 ? "未知（读取失败）" : n.ToString();
        }

        static string MaskUpn(string upn)
        {
            if (string.IsNullOrEmpty(upn)) return "";
            int at = upn.IndexOf('@');
            if (at > 0) return upn.Substring(0, 1) + "***" + upn.Substring(at);
            return upn.Substring(0, 1) + "***";
        }

        // 递归枚举一个键下的全部值；返回行数，超上限只计数不列出。
        static int ScanKey(StringBuilder sb, string hive, string path, string display,
            int maxLines, ref int omitted)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(hive, path))
                {
                    if (k == null) return 0;
                    int quota = maxLines;
                    count += ScanKeyRec(sb, k, display, hive, path,
                        ref quota, ref omitted);
                }
            }
            catch (Exception ex)
            {
                scanReadFailed = true;
                sb.AppendLine("  " + display + " 读取失败（未知，不算无残留）: " + ex.Message);
            }
            return count;
        }

        static int ScanKeyRec(StringBuilder sb, RegistryKey k, string display,
            string kind, string path, ref int maxLines, ref int omitted)
        {
            int count = 0;
            foreach (string name in k.GetValueNames())
            {
                if (scanSeen != null && !scanSeen.Add(kind + "\\" + path + "\\" + name))
                    continue; // 已在前一节计过，不重复计数/列出
                object raw = k.GetValue(name, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (IsProtected(kind, path, name, raw))
                {
                    scanSkipped++; // 已优化项自己写的策略值：跳过不计残留
                    continue;
                }
                count++;
                if (maxLines > 0)
                {
                    sb.AppendLine("  " + display + "  " + (name.Length == 0 ? "(默认)" : name)
                        + " = " + FormatValue(raw));
                    maxLines--;
                }
                else omitted++;
            }
            foreach (string sub in k.GetSubKeyNames())
            {
                try
                {
                    using (RegistryKey sk = k.OpenSubKey(sub, false))
                    {
                        if (sk == null) scanReadFailed = true;
                        else count += ScanKeyRec(sb, sk, display + "\\" + sub,
                                kind, path + "\\" + sub, ref maxLines, ref omitted);
                    }
                }
                catch { scanReadFailed = true; }
            }
            return count;
        }

        static int ScanValues(StringBuilder sb, string hive, string path, string[] names, string display)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(hive, path))
                {
                    if (k == null) return 0;
                    foreach (string name in names)
                    {
                        object v = k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (v != null)
                        {
                            if (scanSeen != null
                                && !scanSeen.Add(hive + "\\" + path + "\\" + name))
                                continue;
                            if (IsProtected(hive, path, name, v))
                            {
                                scanSkipped++;
                                continue;
                            }
                            count++;
                            sb.AppendLine("  " + display + "\\" + path + "  " + name
                                + " = " + FormatValue(v));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                scanReadFailed = true;
                sb.AppendLine("  " + display + "\\" + path + " 读取失败（未知，不算无残留）: " + ex.Message);
            }
            return count;
        }

        // 只计数不列举（MDM 残留可达 2 万值，逐条列出只会刷屏）。
        // 与 scanSeen 共用去重：已在前节计过的值不重复计。
        static int CountKey(string hive, string path, out int subKeys)
        {
            subKeys = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(hive, path))
                {
                    if (k == null) return 0;
                    return CountKeyRec(k, ref subKeys);
                }
            }
            catch { scanReadFailed = true; return -1; }
        }

        static int CountKeyRec(RegistryKey k, ref int subKeys)
        {
            int count = k.GetValueNames().Length;
            foreach (string sub in k.GetSubKeyNames())
            {
                subKeys++;
                using (RegistryKey sk = k.OpenSubKey(sub, false))
                {
                    if (sk == null) { scanReadFailed = true; return -1; }
                    int subCount = CountKeyRec(sk, ref subKeys);
                    if (subCount < 0) return -1;
                    count += subCount;
                }
            }
            return count;
        }

        public static string Scan()
        {
            EnsureCatalog();
            InvalidateCache();
            scanSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            scanSkipped = 0;
            scanReadFailed = false;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 残留策略检测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
            sb.AppendLine("说明：下列策略值只要存在，设置对应页就可能显示「其中一些设置由你的组织管理」。");
            sb.AppendLine("WinTune 已优化项自己写的策略值自动跳过：不计入残留，清理时保留。");
            sb.AppendLine();

            // 域 / MDM 状态：这类机器删了会被重新下发，先说清。
            // 传统域看 Tcpip Parameters 的 Domain（比 UserDomainName 可靠，
            // 后者在本机账户时是机器名、云账户时可能是组织名）；云加入看
            // CloudDomainJoin\\JoinInfo（Entra ID/Azure AD Join）。
            string domain = "";
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM",
                    @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", false))
                {
                    if (k != null)
                    {
                        domain = Convert.ToString(k.GetValue("Domain"));
                        if (domain.Length == 0) domain = Convert.ToString(k.GetValue("NV Domain"));
                    }
                }
            }
            catch { scanReadFailed = true; }
            bool domainJoined = domain.Length > 0;
            int cloudJoin = 0;
            string cloudUser = "";
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM",
                    @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo", false))
                {
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (RegistryKey sk = k.OpenSubKey(sub, false))
                            {
                                if (sk == null) { scanReadFailed = true; continue; }
                                if (Convert.ToString(sk.GetValue("TenantId")).Length > 0
                                    || Convert.ToString(sk.GetValue("UserEmail")).Length > 0)
                                {
                                    cloudJoin++;
                                    cloudUser = MaskUpn(Convert.ToString(sk.GetValue("UserEmail")));
                                }
                            }
                        }
                }
            }
            catch { scanReadFailed = true; }
            sb.AppendLine("[组织状态]");
            sb.AppendLine("  传统域: " + (domainJoined
                ? domain + "（已加域，域策略会在 gpupdate/重启后重新下发，本地清理只能临时解除）"
                : "未加域"));
            sb.AppendLine("  Entra ID 云加入: " + (cloudJoin > 0
                ? "已加入" + (cloudUser.Length > 0 ? "（" + cloudUser + "）" : "")
                    + "，组织策略可能经 MDM 重新下发"
                : "未检测到"));
            int enrollCount = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM", @"SOFTWARE\Microsoft\Enrollments", false))
                {
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (RegistryKey sk = k.OpenSubKey(sub, false))
                            {
                                if (sk == null) { scanReadFailed = true; continue; }
                                string provider = Convert.ToString(sk.GetValue("ProviderID"));
                                string upn = Convert.ToString(sk.GetValue("UPN"));
                                if (provider.Length > 0 || upn.Length > 0)
                                {
                                    enrollCount++;
                                    sb.AppendLine("  MDM 登记: " + sub
                                        + (provider.Length > 0 ? " ProviderID=" + provider : "")
                                        + (upn.Length > 0 ? " UPN=" + MaskUpn(upn) : ""));
                                }
                            }
                        }
                }
            }
            catch { scanReadFailed = true; }
            if (enrollCount == 0 && !scanReadFailed) sb.AppendLine("  MDM 登记: 未检测到有效登记");
            else if (enrollCount == 0) sb.AppendLine("  MDM 登记: 读取失败，未知（不算未登记）");
            sb.AppendLine();

            // 以下各节计数与状态检测 ResidualCount 完全同口径：
            // 只数有意义的值，空骨架键/系统默认值不计；列举仅供对照，
            // 每根封顶列几条，计数不依赖列举条数。
            int policyCount = ResidualCount("policy");
            int edgeCount = ResidualCount("edge");
            int mdmCount = ResidualCount("mdm");
            int polCount = ResidualCount("gpo");
            int total = (policyCount < 0 || edgeCount < 0 || mdmCount < 0)
                ? -1 : policyCount + edgeCount + mdmCount;

            // 开始菜单相关：个性化>开始 提示的直接来源（下面两节的子集，
            // 单列方便对照，不重复计入总数）
            sb.AppendLine("[开始菜单相关策略（个性化>开始 页，下方残留的子集）]");
            int startCount = 0;
            string[] startPaths = new string[]
            {
                @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer",
            };
            foreach (string p in startPaths)
                foreach (HiveRef h in PolicyHives())
                    startCount += ScanValues(sb, h.Kind, p, StartValues, h.Label);
            int omitted = 0;
            startCount += ScanKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\Start",
                @"HKLM\SOFTWARE\Microsoft\PolicyManager\current\device\Start", 20, ref omitted);
            startCount += ScanKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\user\Start",
                @"HKLM\SOFTWARE\Microsoft\PolicyManager\current\user\Start", 20, ref omitted);
            if (startCount == 0 && !scanReadFailed) sb.AppendLine("  无");
            else if (startCount == 0) sb.AppendLine("  读取失败，未知（不算无）");
            sb.AppendLine();

            // 组策略残留（与「清理组策略」项同清单：策略根 + 限制值 +
            // DisallowRun/RestrictRun + 更新 UX 暂停值，含两个 HKCU）
            sb.AppendLine("[组策略残留 " + CountText(policyCount) + " 个值]");
            omitted = 0;
            foreach (HiveRef h in PolicyHives())
            {
                foreach (string rel in PolicyRelRoots)
                    ScanKey(sb, h.Kind, rel, h.Label + "\\" + rel, 5, ref omitted);
                ScanValues(sb, h.Kind,
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                    ExplorerPolicyValues, h.Label);
                ScanValues(sb, h.Kind,
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
                    SystemPolicyValues, h.Label);
                foreach (string sub in new string[] { "DisallowRun", "RestrictRun" })
                {
                    string rel = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\" + sub;
                    ScanKey(sb, h.Kind, rel, h.Label + "\\" + rel, 5, ref omitted);
                }
                foreach (string sub in CvPolicySubKeys)
                {
                    string rel = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\" + sub;
                    ScanKey(sb, h.Kind, rel, h.Label + "\\" + rel, 5, ref omitted);
                }
            }
            foreach (string rel in PolicyHklmRoots)
                ScanKey(sb, "HKLM", rel, "HKLM\\" + rel, 5, ref omitted);
            ScanValues(sb, "HKLM", @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings",
                UxSettingsValues, "HKLM");
            ScanValues(sb, "HKLM", @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\Settings",
                UxSettingsValues, "HKLM");
            if (omitted > 0) sb.AppendLine("  …另有 " + omitted + " 个值未列出");
            if (policyCount == 0) sb.AppendLine("  无（空骨架键不计）");
            else if (policyCount < 0) sb.AppendLine("  读取失败，未知（不算已清理）");
            // WindowsSelfHost 明示：预览体验通道设置，不属组织策略，清理不删、不计数
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM", @"SOFTWARE\WindowsSelfHost", false))
                {
                    sb.AppendLine("  WindowsSelfHost（预览体验/Insider 通道）: "
                        + (k == null ? "不存在" : "存在（非组织策略，清理不会删除）"));
                }
            }
            catch { scanReadFailed = true; sb.AppendLine("  WindowsSelfHost 读取失败，未知"); }
            sb.AppendLine();

            // Edge 策略（与「清理 Edge 策略」项同清单）
            sb.AppendLine("[Edge 策略残留 " + CountText(edgeCount) + " 个值]");
            omitted = 0;
            foreach (HiveRef h in PolicyHives())
                foreach (string rel in EdgeRelRoots)
                    ScanKey(sb, h.Kind, rel, h.Label + "\\" + rel, 5, ref omitted);
            ScanKey(sb, "HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge",
                @"HKLM\SOFTWARE\WOW6432Node\Policies\Microsoft\Edge", 5, ref omitted);
            ScanKey(sb, "HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate",
                @"HKLM\SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate", 5, ref omitted);
            if (omitted > 0) sb.AppendLine("  …另有 " + omitted + " 个值未列出");
            if (edgeCount == 0) sb.AppendLine("  无（空骨架键不计）");
            else if (edgeCount < 0) sb.AppendLine("  读取失败，未知（不算已清理）");
            sb.AppendLine();

            // MDM 残留：只数有效登记与 PolicyManager 策略值；
            // Enrollments 系统条目、SyncML 默认 URI 表、knobs 电源
            // 默认值等骨架/默认值不计（清理触发时仍整键删除）。
            sb.AppendLine("[MDM / 组织登记残留 " + CountText(mdmCount) + " 处]");
            List<string> enrollSummary = new List<string>();
            foreach (CountLine line in MdmBreakdown(enrollSummary))
                sb.AppendLine("  " + line.Label + "：" + CountText(line.Count));
            foreach (string line in enrollSummary) sb.AppendLine(line);
            int knobsSub = 0;
            int knobsCount = CountKey("HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\knobs", out knobsSub);
            if (knobsCount > 0)
                sb.AppendLine(@"  （PolicyManager\current\device\knobs 另有 " + knobsCount
                    + " 个电源策略默认值，系统会自动重建，不计入残留）");
            if (mdmCount == 0)
                sb.AppendLine("  无有效登记/策略残留（系统骨架键与默认值不计）");
            else if (mdmCount < 0)
                sb.AppendLine("  读取失败，未知（不算已清理）");
            sb.AppendLine();

            // 本地组策略文件（与状态检测同口径：>8 字节的 Registry.pol）
            sb.AppendLine("[本地组策略文件（Registry.pol/Preferences/Scripts） " + CountText(polCount) + " 个]");
            List<string> polFiles = GpoPolFiles();
            if (polFiles == null) scanReadFailed = true;
            foreach (string f in polFiles ?? new List<string>())
            {
                try
                {
                    FileInfo fi = new FileInfo(f);
                    sb.AppendLine("  " + f + "（" + fi.Length + " 字节，"
                        + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "）");
                }
                catch { sb.AppendLine("  " + f); }
            }
            if (polCount == 0) sb.AppendLine("  无（或为空/仅文件头）");
            else if (polCount < 0) sb.AppendLine("  读取失败，未知（不算无文件）");
            sb.AppendLine();

            sb.AppendLine("[结论]");
            if (scanSkipped > 0)
                sb.AppendLine("已跳过 WinTune 已优化项的策略值 " + scanSkipped
                    + " 个（不计入残留，清理时保留）。");
            if (total < 0 || polCount < 0 || scanReadFailed)
            {
                sb.AppendLine("检测中有读取失败，残留状态未知，不能判定已清理干净。");
                sb.AppendLine("请以管理员身份运行后重新检测；仍失败把本结果复制出来对照。");
                if (total > 0 || polCount > 0)
                    sb.AppendLine("已确认的残留：组策略 " + CountText(policyCount)
                        + "、Edge 策略 " + CountText(edgeCount)
                        + "、MDM 登记/策略 " + CountText(mdmCount)
                        + "，本地组策略文件 " + CountText(polCount) + " 个。");
            }
            else if (total == 0 && polCount == 0)
            {
                sb.AppendLine("未检测到残留策略值与本地组策略文件。设置里若仍提示组织管理，");
                sb.AppendLine("多为清理后未注销/重启（开始菜单等策略需重新登录才刷新），或域/MDM 重新下发；");
                sb.AppendLine("注销或重启后再打开设置确认，并可再点一次本检测。");
            }
            else
            {
                sb.AppendLine("共检测到残留 " + total + " 处（组策略 " + CountText(policyCount)
                    + "、Edge 策略 " + CountText(edgeCount) + "、MDM 登记/策略 " + CountText(mdmCount)
                    + "），本地组策略文件 " + CountText(polCount) + " 个。");
                sb.AppendLine("处理：全部勾选本页清理项后点「优化」（含本地组策略文件），");
                sb.AppendLine("完成后注销或重启，再点本检测复查；仍有残留把本结果复制出来对照。");
                if (domainJoined || cloudJoin > 0 || enrollCount > 0)
                    sb.AppendLine("注意：本机疑似域/MDM 管理，策略会被重新下发，彻底解除需退出域/取消登记。");
            }
            return sb.ToString();
        }
    }
}
