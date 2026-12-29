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
            @"SOFTWARE\Policies\Microsoft\Dsh",
            @"SOFTWARE\Policies\Microsoft\SQMClient",
            @"SOFTWARE\Policies\Microsoft\Internet Explorer",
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
            "DisableWindowsConsumerFeatures", "DisableSoftLanding",
        };
        static readonly string[] SystemPolicyValues = new string[]
        {
            "DisableTaskMgr", "DisableRegistryTools", "DisableLockWorkstation",
            "DisableChangePassword", "NoDispCPL", "NoProfilePage", "NoFileSharingControl",
            "NoNetSetup", "NoNetSetupIDPage", "NoNetSetupSecurityPage", "NoConfigPage",
            "NoDevMgrPage", "NoFileSysPage", "NoVirtMemPage", "NoAdminPage",
            "NoHardwareTab", "NoUserNameInStartMenu", "NoLogoff", "NoClose",
            "LegalNoticeCaption", "LegalNoticeText", "DontDisplayLastUserName",
            "ShutdownWithoutLogon", "NoAutoUpdate", "DisableCAD",
        };
        // 开始菜单相关（个性化>开始 页提示的直接来源），检测时单列一节
        static readonly string[] StartValues = new string[]
        {
            "HideRecentlyAddedApps", "NoStartMenuMFUprogramsList", "NoStartMenuMorePrograms",
            "NoStartMenuPinnedList", "ConfigureStartPins", "LockedStartLayout",
            "StartLayoutFile", "NoChangeStartMenu", "NoRecentDocsHistory",
            "NoRecentDocsMenu", "NoStartMenuAllPrograms", "DisableWindowsConsumerFeatures",
        };
        // MDM / 组织登记残留（整键删）
        static readonly string[] MdmHklmRoots = new string[]
        {
            @"SOFTWARE\Microsoft\Enrollments",
            @"SOFTWARE\Microsoft\Provisioning\OMADM",
            @"SOFTWARE\Microsoft\Provisioning\SyncML",
            @"SOFTWARE\Microsoft\PolicyManager",
            @"SOFTWARE\Microsoft\EnterpriseResourceManager",
            @"SOFTWARE\Microsoft\DMClient",
            @"SOFTWARE\Microsoft\WorkplaceJoin",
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
        static string PsCommand(string script)
        {
            string pre =
                "$ErrorActionPreference='Continue'; $fails=@(); "
                + "$b=Join-Path $env:SystemDrive ('WinTune-Policy-Backup-'+(Get-Date -Format yyyyMMdd-HHmmss)); "
                + @"function Bak($k){ if(-not (Test-Path -LiteralPath $k)){return $true}; "
                + @"if(-not (Test-Path $script:b)){New-Item -ItemType Directory -Force $script:b | Out-Null}; "
                + @"$rp=$k -replace '^Registry::HKEY_USERS\\','HKU\' -replace '^HKLM:\\','HKLM\' -replace '^HKCU:\\','HKCU\'; "
                + @"$f=Join-Path $script:b (($rp -replace '[^A-Za-z0-9]+','_')+'.reg'); "
                + @"& reg.exe export $rp $f /y | Out-Null; "
                + @"if($LASTEXITCODE -ne 0){$script:fails+=('备份失败,未删除 '+$k); return $false}; return $true }; "
                // 取所有权+授予管理员完全控制（PolicyManager/Enrollments 等键归
                // SYSTEM 所有，管理员直接删会被 ACL 拒绝）。递归有预算上限，
                // 大树（如 PolicyManager 2 万值）靠 MDM 的 SYSTEM 任务兜底。
                + @"function OwnRec($hive,$rel,$depth){ if($script:ownBudget -le 0){return}; $script:ownBudget--; "
                + @"$sid=New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544'); "
                + @"$rights=[System.Security.AccessControl.RegistryRights]::TakeOwnership "
                + @"-bor [System.Security.AccessControl.RegistryRights]::ChangePermissions "
                + @"-bor [System.Security.AccessControl.RegistryRights]::ReadKey; "
                + @"try{ $key=$hive.OpenSubKey($rel,[Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,$rights); "
                + @"if($null -eq $key){return}; $subs=@(); "
                + @"try{ $acl=$key.GetAccessControl(); $acl.SetOwner($sid); $key.SetAccessControl($acl); "
                + @"$acl=$key.GetAccessControl(); "
                + @"$rule=New-Object System.Security.AccessControl.RegistryAccessRule($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'); "
                + @"$acl.AddAccessRule($rule); $key.SetAccessControl($acl); $subs=@($key.GetSubKeyNames()) } "
                + @"finally{ $key.Close() }; "
                + @"if($depth -lt 6){ foreach($s in $subs){ OwnRec $hive ($rel+'\'+$s) ($depth+1) } } }catch{} }; "
                + @"function OwnKey($k){ $script:ownBudget=3000; try{ $hive=$null; $rel=$null; "
                + @"if($k.StartsWith('HKLM:\')){$hive=[Microsoft.Win32.Registry]::LocalMachine; $rel=$k.Substring(6)} "
                + @"elseif($k.StartsWith('HKCU:\')){$hive=[Microsoft.Win32.Registry]::CurrentUser; $rel=$k.Substring(6)} "
                + @"elseif($k.StartsWith('Registry::HKEY_USERS\')){$hive=[Microsoft.Win32.Registry]::Users; $rel=$k.Substring(21)} "
                + @"else{return}; OwnRec $hive $rel 0 }catch{} }; "
                + @"function DelKey($k){ if(Test-Path -LiteralPath $k){ if(Bak $k){ "
                + @"try{Remove-Item -LiteralPath $k -Recurse -Force -ErrorAction Stop} "
                + @"catch{ OwnKey $k; "
                + @"try{Remove-Item -LiteralPath $k -Recurse -Force -ErrorAction Stop} "
                + @"catch{$script:fails+=($k+' : '+$_.Exception.Message)} } } } }; "
                + @"function DelVal($k,$n){ if(Test-Path -LiteralPath $k){ "
                + @"$p=Get-ItemProperty -LiteralPath $k -Name $n -ErrorAction SilentlyContinue; "
                + @"if($null -ne $p){ try{Remove-ItemProperty -LiteralPath $k -Name $n -Force -ErrorAction Stop} "
                + @"catch{$script:fails+=($k+'\'+$n+' : '+$_.Exception.Message)} } } }; ";
            string post =
                "if($fails.Count -gt 0){ Write-Output ('清理失败 '+$fails.Count+' 项:'); "
                + "$fails | ForEach-Object { Write-Output $_ }; "
                + "if(Test-Path $b){ Write-Output ('已删除项的备份目录: '+$b) }; exit 1 }; "
                + "if(Test-Path $b){ Write-Output ('清理完成,备份目录: '+$b) } "
                + "else { Write-Output '清理完成(无可删项,未生成备份)' }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + pre + script + post + "\"";
        }

        public static string PolicyCleanCommand()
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
                // Windows Update 暂停/策略残留在 UX Settings 里也会让更新页显示组织管理
                + "$n='PauseUpdatesExpiryTime,PauseFeatureUpdatesStartTime,PauseFeatureUpdatesEndTime,"
                + "PauseQualityUpdatesStartTime,PauseQualityUpdatesEndTime,PauseFeatureUpdateStatus,"
                + "PauseQualityUpdateStatus,BranchReadinessLevel,TargetReleaseVersion,TargetReleaseVersionInfo'.Split(','); "
                + "if(Bak 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UX\\Settings')"
                + "{foreach($v in $n){DelVal 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UX\\Settings' $v}}; ";
            return PsCommand(script);
        }

        public static string EdgeCleanCommand()
        {
            List<string> roots = new List<string>();
            AddPsPaths(roots, EdgeRelRoots, true);
            roots.Add(@"HKLM:\SOFTWARE\WOW6432Node\Policies\Microsoft\Edge");
            roots.Add(@"HKLM:\SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate");
            return PsCommand("$r=@(" + PsQuoteList(roots)
                + "); foreach($k in $r){DelKey $k}; ");
        }

        public static string MdmCleanCommand()
        {
            List<string> roots = new List<string>();
            foreach (string rel in MdmHklmRoots) roots.Add("HKLM:\\" + rel);
            roots.Add(@"HKCU:\Software\Microsoft\Enrollments");
            string sid = DesktopSid();
            if (sid.Length > 0) roots.Add("Registry::HKEY_USERS\\" + sid + @"\Software\Microsoft\Enrollments");
            // MDM 键归 SYSTEM 所有且 PolicyManager 树很大：先备份+普通删，
            // 删不掉的取所有权重试，仍残留的用 SYSTEM 计划任务删（SYSTEM
            // 是这些键的所有者，不受 ACL 限制），最后逐键验证，仍在的
            // 进失败清单如实报告，不假装成功。
            return PsCommand("$r=@(" + PsQuoteList(roots) + "); "
                + "$svc=Get-Service dmwappushservice -ErrorAction SilentlyContinue; "
                + "$wasRunning=($null -ne $svc -and $svc.Status -eq 'Running'); "
                + "if($wasRunning){Stop-Service dmwappushservice -Force -ErrorAction SilentlyContinue}; "
                + "$left=@(); "
                + "foreach($k in $r){ if(Test-Path -LiteralPath $k){ if(Bak $k){ "
                + "try{Remove-Item -LiteralPath $k -Recurse -Force -ErrorAction Stop} "
                + "catch{ OwnKey $k; "
                + "try{Remove-Item -LiteralPath $k -Recurse -Force -ErrorAction Stop} "
                + "catch{ $left+=$k } } } } }; "
                + "if($left.Count -gt 0){ "
                + "$sp=$env:SystemRoot+'\\Temp\\WinTuneMdmClean.ps1'; "
                + "$dp=$env:SystemRoot+'\\Temp\\WinTuneMdmClean.done'; "
                + "Remove-Item $dp -Force -ErrorAction SilentlyContinue; "
                + "$lines=@(); foreach($k in $left){ "
                + "$lines+=('Remove-Item -LiteralPath '''+$k+''' -Recurse -Force -ErrorAction SilentlyContinue') }; "
                + "$lines+=('New-Item -ItemType File -Force -Path '''+$dp+''' | Out-Null'); "
                + "Set-Content -LiteralPath $sp -Value $lines -Encoding ASCII; "
                + "& schtasks.exe /create /tn WinTuneMdmClean "
                + "/tr ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File '+$sp) "
                + "/sc once /st 00:00 /ru SYSTEM /f | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fails+=('创建 SYSTEM 清理任务失败,残留键未删除: '+($left -join '; ')) } "
                + "else{ & schtasks.exe /run /tn WinTuneMdmClean | Out-Null; "
                + "$wait=0; while((-not (Test-Path $dp)) -and $wait -lt 180){ Start-Sleep -Seconds 1; $wait++ }; "
                + "& schtasks.exe /delete /tn WinTuneMdmClean /f | Out-Null }; "
                + "Remove-Item $sp,$dp -Force -ErrorAction SilentlyContinue; "
                + "foreach($k in $left){ if(Test-Path -LiteralPath $k){ "
                + "$fails+=($k+' : 取所有权与 SYSTEM 任务删除后仍存在(可能被系统服务重建或仍被占用),注销/重启后重试') } "
                + "else{ Write-Output ('已由 SYSTEM 任务删除 '+$k) } } }; "
                + "if($wasRunning){Start-Service dmwappushservice -ErrorAction SilentlyContinue}; "
                + "$t=@(Get-ScheduledTask -TaskPath '\\Microsoft\\Windows\\EnterpriseMgmt\\*' "
                + "-ErrorAction SilentlyContinue); "
                + "foreach($x in $t){ try{Unregister-ScheduledTask -InputObject $x -Confirm:$false -ErrorAction Stop} "
                + "catch{$fails+=('计划任务 '+$x.TaskPath+$x.TaskName+' : '+$_.Exception.Message)} }; ");
        }

        // 本地组策略文件：只删 Registry.pol（先整目录备份），gpupdate 后不再重新应用。
        // 同时清组策略历史/状态缓存。域下发的策略不在此文件里，删了也会被重新下发。
        public static string LocalGpoCleanCommand()
        {
            List<string> hist = new List<string>();
            string[] histRel = new string[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Group Policy\History",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Group Policy\State",
            };
            AddPsPaths(hist, histRel, true);
            string script =
                "$g=Join-Path $env:SystemDrive ('WinTune-GPO-Backup-'+(Get-Date -Format yyyyMMdd-HHmmss)); "
                + "$src=@(($env:SystemRoot+'\\System32\\GroupPolicy'),($env:SystemRoot+'\\System32\\GroupPolicyUsers')); "
                + "foreach($s in $src){ if(Test-Path $s){ $ok=$true; "
                + "try{ if(-not (Test-Path $g)){New-Item -ItemType Directory -Force $g | Out-Null}; "
                + "Copy-Item $s (Join-Path $g (Split-Path $s -Leaf)) -Recurse -Force -ErrorAction Stop } "
                + "catch{ $ok=$false; $fails+=('备份失败,未删除 Registry.pol: '+$s+' : '+$_.Exception.Message) }; "
                + "if($ok){ Get-ChildItem $s -Recurse -Filter Registry.pol -Force -ErrorAction SilentlyContinue "
                + "| ForEach-Object { try{Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop} "
                + "catch{$fails+=($_.FullName+' : '+$_.Exception.Message)} } } } }; "
                + "if(Test-Path $g){ Write-Output ('组策略文件备份目录: '+$g) }; "
                + "$r=@(" + PsQuoteList(hist) + "); foreach($k in $r){DelKey $k}; ";
            return PsCommand(script);
        }

        // 残留计数（状态检测用）：0 = 已清理干净。只数存在与否，
        // 不深挖 PolicyManager 大树（knobs 电源默认值系统会自动重建）。
        public static int ResidualCount(string kind)
        {
            int n = 0;
            try
            {
                if (kind == "policy")
                {
                    foreach (string rel in PolicyRelRoots)
                    {
                        if (KeyExists("HKLM", rel)) n++;
                        if (KeyExists("HKCU", rel)) n++;
                    }
                    foreach (string rel in PolicyHklmRoots)
                        if (KeyExists("HKLM", rel)) n++;
                    n += CountValues("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", ExplorerPolicyValues);
                    n += CountValues("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", ExplorerPolicyValues);
                    n += CountValues("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", SystemPolicyValues);
                    n += CountValues("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\System", SystemPolicyValues);
                }
                else if (kind == "edge")
                {
                    foreach (string rel in EdgeRelRoots)
                    {
                        if (KeyExists("HKLM", rel)) n++;
                        if (KeyExists("HKCU", rel)) n++;
                    }
                    if (KeyExists("HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge")) n++;
                    if (KeyExists("HKLM", @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate")) n++;
                }
                else if (kind == "mdm")
                {
                    // 有效登记（有 ProviderID/UPN）才算残留，空 Enrollments 键系统常驻
                    using (RegistryKey k = Reg.OpenKey("HKLM", @"SOFTWARE\Microsoft\Enrollments", false))
                    {
                        if (k != null)
                            foreach (string sub in k.GetSubKeyNames())
                                using (RegistryKey sk = k.OpenSubKey(sub, false))
                                {
                                    if (sk == null) continue;
                                    if (Convert.ToString(sk.GetValue("ProviderID")).Length > 0
                                        || Convert.ToString(sk.GetValue("UPN")).Length > 0) n++;
                                }
                    }
                    if (KeyExists("HKLM", @"SOFTWARE\Microsoft\Provisioning\OMADM")) n++;
                    if (KeyExists("HKLM", @"SOFTWARE\Microsoft\Provisioning\SyncML")) n++;
                    if (KeyExists("HKLM", @"SOFTWARE\Microsoft\EnterpriseResourceManager")) n++;
                    if (KeyExists("HKLM", @"SOFTWARE\Microsoft\DMClient")) n++;
                    if (KeyExists("HKLM", @"SOFTWARE\Microsoft\WorkplaceJoin")) n++;
                    // PolicyManager 只看 current 下除 knobs 外的策略区
                    using (RegistryKey k = Reg.OpenKey("HKLM",
                        @"SOFTWARE\Microsoft\PolicyManager\current\device", false))
                    {
                        if (k != null)
                            foreach (string sub in k.GetSubKeyNames())
                                if (!string.Equals(sub, "knobs", StringComparison.OrdinalIgnoreCase)) n++;
                    }
                    using (RegistryKey k = Reg.OpenKey("HKLM",
                        @"SOFTWARE\Microsoft\PolicyManager\current\user", false))
                    {
                        if (k != null) n += k.GetSubKeyNames().Length;
                    }
                }
                else if (kind == "gpo")
                {
                    string root = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    foreach (string dir in new string[] { "GroupPolicy", "GroupPolicyUsers" })
                    {
                        string full = Path.Combine(root, dir);
                        if (!Directory.Exists(full)) continue;
                        foreach (string f in Directory.GetFiles(full, "Registry.pol",
                            SearchOption.AllDirectories))
                        {
                            try { if (new FileInfo(f).Length > 8) n++; } catch { n++; }
                        }
                    }
                }
            }
            catch { }
            return n;
        }
        static bool KeyExists(string hive, string path)
        {
            try
            {
                using (RegistryKey k = Reg.OpenKey(hive, path, false))
                    return k != null;
            }
            catch { return false; }
        }
        static int CountValues(string hive, string path, string[] names)
        {
            int n = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey(hive, path, false))
                {
                    if (k == null) return 0;
                    HashSet<string> present = new HashSet<string>(
                        k.GetValueNames(), StringComparer.OrdinalIgnoreCase);
                    foreach (string name in names) if (present.Contains(name)) n++;
                }
            }
            catch { }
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
                using (RegistryKey k = Reg.OpenKey(hive, path, false))
                {
                    if (k == null) return 0;
                    int quota = maxLines;
                    count += ScanKeyRec(sb, k, display, hive + "\\" + path,
                        ref quota, ref omitted);
                }
            }
            catch (Exception ex)
            {
                if (omitted == 0) sb.AppendLine("  " + display + " 读取失败: " + ex.Message);
            }
            return count;
        }

        static int ScanKeyRec(StringBuilder sb, RegistryKey k, string display,
            string keyPath, ref int maxLines, ref int omitted)
        {
            int count = 0;
            foreach (string name in k.GetValueNames())
            {
                if (scanSeen != null && !scanSeen.Add(keyPath + "\\" + name))
                    continue; // 已在前一节计过，不重复计数/列出
                count++;
                if (maxLines > 0)
                {
                    sb.AppendLine("  " + display + "  " + (name.Length == 0 ? "(默认)" : name)
                        + " = " + FormatValue(k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames)));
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
                        if (sk != null)
                            count += ScanKeyRec(sb, sk, display + "\\" + sub,
                                keyPath + "\\" + sub, ref maxLines, ref omitted);
                    }
                }
                catch { }
            }
            return count;
        }

        static int ScanValues(StringBuilder sb, string hive, string path, string[] names)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey(hive, path, false))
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
                            count++;
                            sb.AppendLine("  " + hive + "\\" + path + "  " + name
                                + " = " + FormatValue(v));
                        }
                    }
                }
            }
            catch { }
            return count;
        }

        // 只计数不列举（MDM 残留可达 2 万值，逐条列出只会刷屏）。
        // 与 scanSeen 共用去重：已在前节计过的值不重复计。
        static int CountKey(string hive, string path, out int subKeys)
        {
            subKeys = 0;
            try
            {
                using (RegistryKey k = Reg.OpenKey(hive, path, false))
                {
                    if (k == null) return 0;
                    return CountKeyRec(k, hive + "\\" + path, ref subKeys);
                }
            }
            catch { return 0; }
        }

        static int CountKeyRec(RegistryKey k, string keyPath, ref int subKeys)
        {
            int count = 0;
            foreach (string name in k.GetValueNames())
            {
                if (scanSeen != null && !scanSeen.Add(keyPath + "\\" + name))
                    continue;
                count++;
            }
            foreach (string sub in k.GetSubKeyNames())
            {
                subKeys++;
                try
                {
                    using (RegistryKey sk = k.OpenSubKey(sub, false))
                    {
                        if (sk != null)
                            count += CountKeyRec(sk, keyPath + "\\" + sub, ref subKeys);
                    }
                }
                catch { }
            }
            return count;
        }

        public static string Scan()
        {
            scanSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 残留策略检测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
            sb.AppendLine("说明：下列策略值只要存在，设置对应页就可能显示「其中一些设置由你的组织管理」。");
            sb.AppendLine("WinTune 自身在系统优化/隐私控制里写的策略项也会被列出，清理后那些项恢复未优化。");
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
            catch { }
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
                                if (sk == null) continue;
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
            catch { }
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
                                if (sk == null) continue;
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
            catch { }
            if (enrollCount == 0) sb.AppendLine("  MDM 登记: 未检测到有效登记");
            sb.AppendLine();

            int total = 0;

            // 开始菜单相关：个性化>开始 提示的直接来源
            sb.AppendLine("[开始菜单相关策略（个性化>开始 页）]");
            int startCount = 0;
            string[] startPaths = new string[]
            {
                @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer",
            };
            foreach (string p in startPaths)
            {
                startCount += ScanValues(sb, "HKLM", p, StartValues);
                startCount += ScanValues(sb, "HKCU", p, StartValues);
            }
            int omitted = 0;
            startCount += ScanKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\Start",
                @"HKLM\SOFTWARE\Microsoft\PolicyManager\current\device\Start", 20, ref omitted);
            startCount += ScanKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\user\Start",
                @"HKLM\SOFTWARE\Microsoft\PolicyManager\current\user\Start", 20, ref omitted);
            if (startCount == 0) sb.AppendLine("  无");
            total += startCount;
            sb.AppendLine();

            // 整键策略根
            sb.AppendLine("[组策略键残留（HKLM/HKCU Policies 等）]");
            int policyCount = 0;
            omitted = 0;
            foreach (string rel in PolicyRelRoots)
            {
                policyCount += ScanKey(sb, "HKLM", rel, "HKLM\\" + rel, 5, ref omitted);
                policyCount += ScanKey(sb, "HKCU", rel, "HKCU\\" + rel, 5, ref omitted);
            }
            foreach (string rel in PolicyHklmRoots)
                policyCount += ScanKey(sb, "HKLM", rel, "HKLM\\" + rel, 5, ref omitted);
            foreach (string rel in EdgeRelRoots)
            {
                policyCount += ScanKey(sb, "HKLM", rel, "HKLM\\" + rel, 5, ref omitted);
                policyCount += ScanKey(sb, "HKCU", rel, "HKCU\\" + rel, 5, ref omitted);
            }
            // CurrentVersion\Policies 只列清理清单内的限制值（不误报 UAC 默认值）
            policyCount += ScanValues(sb, "HKLM",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", ExplorerPolicyValues);
            policyCount += ScanValues(sb, "HKCU",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", ExplorerPolicyValues);
            policyCount += ScanValues(sb, "HKLM",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", SystemPolicyValues);
            policyCount += ScanValues(sb, "HKCU",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", SystemPolicyValues);
            // DisallowRun/RestrictRun 是 Explorer 下的子键（编号值=程序名），整键清理
            foreach (string sub in new string[] { "DisallowRun", "RestrictRun" })
            {
                string rel = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\" + sub;
                policyCount += ScanKey(sb, "HKLM", rel, "HKLM\\" + rel, 5, ref omitted);
                policyCount += ScanKey(sb, "HKCU", rel, "HKCU\\" + rel, 5, ref omitted);
            }
            if (omitted > 0) sb.AppendLine("  …另有 " + omitted + " 个值未列出");
            if (policyCount == 0) sb.AppendLine("  无");
            // WindowsSelfHost 明示：预览体验通道设置，不属组织策略，清理不删、不计数
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM", @"SOFTWARE\WindowsSelfHost", false))
                {
                    sb.AppendLine("  WindowsSelfHost（预览体验/Insider 通道）: "
                        + (k == null ? "不存在" : "存在（非组织策略，清理不会删除）"));
                }
            }
            catch { }
            total += policyCount;
            sb.AppendLine();

            // MDM 残留：只汇总计数不逐条列举（PolicyManager 可达 2 万值）。
            // current\device\knobs 是电源策略默认值，系统会自动重建，
            // 单列说明且不计入残留总数，免得清理后仍报上万「残留」。
            sb.AppendLine("[MDM / 组织登记残留（汇总计数）]");
            int mdmCount = 0;
            int knobsSub = 0;
            int knobsCount = CountKey("HKLM",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\knobs", out knobsSub);
            foreach (string rel in MdmHklmRoots)
            {
                int subKeys;
                int c = CountKey("HKLM", rel, out subKeys);
                if (c > 0 || subKeys > 0)
                    sb.AppendLine("  HKLM\\" + rel + "：" + c + " 个值，" + subKeys + " 个子键");
                mdmCount += c;
                // Enrollments 列出登记条目摘要（最多 10 条），便于判断来源
                if (rel == @"SOFTWARE\Microsoft\Enrollments")
                {
                    try
                    {
                        using (RegistryKey k = Reg.OpenKey("HKLM", rel, false))
                        {
                            if (k != null)
                            {
                                int shown = 0;
                                foreach (string sub in k.GetSubKeyNames())
                                {
                                    if (shown >= 10) break;
                                    using (RegistryKey sk = k.OpenSubKey(sub, false))
                                    {
                                        if (sk == null) continue;
                                        string state = Convert.ToString(sk.GetValue("EnrollmentState"));
                                        string type = Convert.ToString(sk.GetValue("EnrollmentType"));
                                        string provider = Convert.ToString(sk.GetValue("ProviderID"));
                                        string upn = Convert.ToString(sk.GetValue("UPN"));
                                        if (state.Length == 0 && type.Length == 0
                                            && provider.Length == 0 && upn.Length == 0) continue;
                                        shown++;
                                        sb.AppendLine("    登记 " + sub
                                            + (state.Length > 0 ? " EnrollmentState=" + state : "")
                                            + (type.Length > 0 ? " EnrollmentType=" + type : "")
                                            + (provider.Length > 0 ? " ProviderID=" + provider : "")
                                            + (upn.Length > 0 ? " UPN=" + MaskUpn(upn) : ""));
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            {
                int subKeys;
                int c = CountKey("HKCU", @"Software\Microsoft\Enrollments", out subKeys);
                if (c > 0 || subKeys > 0)
                    sb.AppendLine(@"  HKCU\Software\Microsoft\Enrollments：" + c
                        + " 个值，" + subKeys + " 个子键");
                mdmCount += c;
            }
            if (knobsCount > 0)
                sb.AppendLine(@"  （PolicyManager\current\device\knobs 另有 " + knobsCount
                    + " 个电源策略默认值，系统会自动重建，不计入残留）");
            if (mdmCount == 0) sb.AppendLine("  无");
            total += mdmCount;
            sb.AppendLine();

            // 本地组策略文件
            sb.AppendLine("[本地组策略文件 Registry.pol]");
            int polCount = 0;
            try
            {
                string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string[] dirs = new string[]
                {
                    Path.Combine(sysRoot, @"System32\GroupPolicy"),
                    Path.Combine(sysRoot, @"System32\GroupPolicyUsers"),
                };
                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string f in Directory.GetFiles(dir, "Registry.pol",
                        SearchOption.AllDirectories))
                    {
                        FileInfo fi = new FileInfo(f);
                        // 空文件或仅 8 字节文件头（PReg+版本）没有策略条目，不误报
                        if (fi.Length <= 8) continue;
                        polCount++;
                        sb.AppendLine("  " + f + "（" + fi.Length + " 字节，"
                            + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "）");
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("  读取失败: " + ex.Message); }
            if (polCount == 0) sb.AppendLine("  无（或为空/仅文件头）");
            sb.AppendLine();

            sb.AppendLine("[结论]");
            if (total == 0 && polCount == 0)
            {
                sb.AppendLine("未检测到残留策略值与本地组策略文件。设置里若仍提示组织管理，");
                sb.AppendLine("多为清理后未注销/重启（开始菜单等策略需重新登录才刷新），或域/MDM 重新下发；");
                sb.AppendLine("注销或重启后再打开设置确认，并可再点一次本检测。");
            }
            else
            {
                sb.AppendLine("共检测到策略值 " + total + " 个（开始菜单相关 " + startCount
                    + "、组策略键 " + policyCount + "、MDM 残留 " + mdmCount
                    + "；各节重叠值只计一次），本地组策略文件 " + polCount + " 个。");
                sb.AppendLine("处理：全部勾选本页清理项后点「应用」（含本地组策略文件与刷新组策略），");
                sb.AppendLine("完成后注销或重启，再点本检测复查；仍有残留把本结果复制出来对照。");
                if (domainJoined || cloudJoin > 0 || enrollCount > 0)
                    sb.AppendLine("注意：本机疑似域/MDM 管理，策略会被重新下发，彻底解除需退出域/取消登记。");
            }
            return sb.ToString();
        }
    }
}
