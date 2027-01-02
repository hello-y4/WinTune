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
        // 策略树整树清理：SOFTWARE\Policies\Microsoft 下全部子键
        // （Edge/EdgeUpdate 除外，归「清理Edge组织」项），含 WOW6432Node
        // 镜像。旧版逐根列清单（Explorer/Search/Appx/Printers…），漏列的根
        // （如新版 Windows 新增的策略根）检测不到也删不掉，设置页组织提示
        // 一直残留（2026-12-31 搜索页/高级应用设置实测：检测只剩 Printers
        // 1 个值，两页提示仍在）。整树口径与检测/计数共用，见
        // ResidualCountFresh 与 Scan；已优化项自己写的值靠保护清单保留。
        static readonly string[] PolicyTreeExcludeTop = new string[] { "Edge", "EdgeUpdate" };
        // CurrentVersion\Policies 整树清理时保留的普通系统值（本地安全策略/
        // UAC 本身的配置位置，删了会重置 UAC 等设置，不属组织残留）：
        // 键为小写「相对路径|值名」，相对 CurrentVersion\Policies。
        static readonly string[] CvKeepValues = new string[]
        {
            @"system|enablelua", @"system|consentpromptbehavioradmin",
            @"system|consentpromptbehavioruser", @"system|filteradministratortoken",
            @"system|promptonsecuredesktop", @"system|validateadmincodesignatures",
            @"system|enablevirtualization", @"system|enableinstallerdetection",
            @"system|enablesecureuiapaths", @"system|enableuiadesktoptoggle",
            @"system|scforceoption", @"explorer|confirmfiledelete",
        };
        static bool IsCvKeep(string path, string name)
        {
            const string marker = @"\currentversion\policies\";
            string low = path.ToLowerInvariant();
            int i = low.IndexOf(marker);
            if (i < 0) return false;
            string rel = low.Substring(i + marker.Length) + "|" + (name ?? "").ToLowerInvariant();
            foreach (string kv in CvKeepValues) if (rel == kv) return true;
            return false;
        }
        // 开始菜单相关（个性化>开始 页提示的直接来源），检测时单列一节
        static readonly string[] StartValues = new string[]
        {
            "HideRecentlyAddedApps", "NoStartMenuMFUprogramsList", "NoStartMenuMorePrograms",
            "NoStartMenuPinnedList", "ConfigureStartPins", "LockedStartLayout",
            "StartLayoutFile", "NoChangeStartMenu", "NoRecentDocsHistory",
            "NoRecentDocsMenu", "NoStartMenuAllPrograms", "DisableWindowsConsumerFeatures",
        };
        // Windows Update UX Settings 里的暂停/目标版本残留（更新页组织管理来源）
        static readonly string[] UxSettingsValues = new string[]
        {
            "PauseUpdatesExpiryTime", "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime",
            "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime", "PauseFeatureUpdateStatus",
            "PauseQualityUpdateStatus", "BranchReadinessLevel", "TargetReleaseVersion",
            "TargetReleaseVersionInfo",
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
        // 桌面用户实际 SID（与当前账户相同时也返回）：SYSTEM 计划
        // 任务里 HKCU 是 SYSTEM 的 profile，兜底删 HKCU 残留必须
        // 拼 HKEY_USERS\<SID>，不能用 DesktopSid 的空串口径。
        static string ActualDesktopSid()
        {
            if (Reg.Sys == null || string.IsNullOrEmpty(Reg.Sys.UserSid)) return "";
            return Reg.Sys.UserSid;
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
            // 候选表由 Program 在目录就绪后 RegisterCatalog 注册；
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
                // 路径/值名本身可含 '|'：只切首尾两个分隔符，
                // 旧版 Split 后 Length!=3 直接跳过，保护清单漏项，
                // 清理会误删该已优化值而检测仍跳过它（口径不一致）。
                int firstBar = kv.Key.IndexOf('|');
                int lastBar = kv.Key.LastIndexOf('|');
                if (firstBar < 0 || lastBar <= firstBar) continue;
                string kind = kv.Key.Substring(0, firstBar);
                string path = kv.Key.Substring(firstBar + 1, lastBar - firstBar - 1);
                string name = kv.Key.Substring(lastBar + 1);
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
                sb.Append("'").Append(items[i].Replace("'", "''")).Append("'");
            }
            return sb.ToString();
        }

        // powershell -Command "..." 形式经 cmd 执行：内层只用单引号，不出现双引号。
        // 公共前置：$fails 收集失败（不再全吞）；DelKey/DelVal 键或值不存在算成功；
        // 不做任何备份（不生成 WinTune-Policy-Backup / WinTune-GPO-Backup
        // 目录），直接删除；结尾有失败输出清单并 exit 1，全部成功 exit 0。
        static string PsCommand(string script) { return PsCommand(script, null); }
        static string PsCommand(string script, string keepFile)
        {
            // 前置须紧凑：整条命令经 cmd /c 有 8191 字符上限，
            // Policy/MDM 清理脚本本身已占大半（见 PolicyCleanCommand）。
            // 前置须紧凑（别名/短消息）：整条命令经 cmd /c 有 8191
            // 字符上限，Policy/MDM 清理脚本本身已占大半。
            // keep 文件缺失/读失败/为空必须在删任何东西前中止：
            // 旧版 Test-Path 不成立就带着空 $keep 继续清理，
            // 已优化项的策略值会被误删且报告成功（假成功）。
            string keepLoad = "$keep=@{};"
                + (keepFile == null ? ""
                    : "try{if(-not(Test-Path '" + keepFile + "')){throw 'keep file missing'};"
                        + "gc '" + keepFile + "' -ea Stop|%{if($_){$keep[$_.ToLower()]=$true}};"
                        + "if($keep.Count -eq 0){throw 'keep file empty'}}"
                        + "catch{Write-Output ('已优化项保护清单加载失败，已中止组织清理（未删除任何项）: '+$_);exit 1};"
                        + "ri '" + keepFile + "' -Force -ea 0;");
            string pre =
                "$ErrorActionPreference='Continue';$fails=@();" + keepLoad
                + @"function Fail($m){$global:fails+=$m};"
                // 删不掉的残留值/键攒批（Stub），结尾只起一次 SYSTEM
                // 计划任务批量兜底（参考注册表清理 SYSTEM 批）：如
                // Printers\DriverRanking 归 spooler/SYSTEM，管理员
                // 取所有权+reg delete 仍 Access denied，只有 SYSTEM
                // 本人删得掉。受保护值/$cvkeep 不进 Stub（DelVal 先跳过）。
                + @"$global:stub=@();$global:dsid='" + ActualDesktopSid() + @"';"
                // 系统骨架根硬拦截（整键删曾致 Settings 闪退）：
                // Stub/DelKey/DelSub/SYSTEM 子脚本共用，任何路径
                // 误传骨架根都拒绝整键删；CurrentVersion\Policies
                // 整棵也不进 K 批（内含 UAC 等 $cvkeep 普通值，
                // SYSTEM 整键删会连带删掉，残留值走 V 批逐值删）。
                + @"function IsSkel($k){$p=$k.ToLower().TrimEnd('\');"
                + @"if($p.Contains('\currentversion\policies')){return $true};"
                + @"foreach($x in @('\microsoft\policymanager','\policymanager\current',"
                + @"'\policymanager\current\device','\policymanager\current\user',"
                + @"'\policymanager\providers','\policymanager\default','\microsoft\provisioning',"
                + @"'\provisioning\syncml','\provisioning\omadm','\omadm\accounts',"
                + @"'\microsoft\enrollments','\microsoft\dmclient',"
                + @"'\microsoft\enterpriseresourcemanager','\microsoft\workplacejoin',"
                + @"'\workplacejoin\joininfo')){if($p.EndsWith($x)){return $true}};return $false};"
                + @"function Stub($t,$k,$n){if($t -eq 'K' -and ((IsSkel $k) -or (HasKeep $k))){return};"
                + @"$global:stub+=($t+[char]9+$k+[char]9+$n)};"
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
                // 枚举子键/值也须进 try：旧版枚举抛错在 Continue
                // 下被吞、无 Fail 记录，残留没删却报成功。
                // Fail 前缀统一 $k+':'，SYSTEM 成功后 PruneFail
                // 才能清掉对应失败（旧版「读失败未删」前缀对不上）。
                + @"function CleanKey($k){try{$i=gi $k -ea Stop;"
                + @"$subs=@($i.GetSubKeyNames());$vals=@($i.GetValueNames())}"
                + @"catch{Stub 'K' $k '';Fail($k+':读失败未删 '+$_);return};"
                + @"foreach($s in $subs){CleanKey ($k+'\'+$s)};"
                + @"foreach($v in $vals){DelVal $k $v};"
                + @"try{$i=gi $k -ea Stop;"
                + @"if(-not(IsSkel $k) -and $i.GetValueNames().Count -eq 0 -and $i.GetSubKeyNames().Count -eq 0){"
                + @"try{ri $k -Force -ea Stop}catch{OwnKey $k;ri $k -Force -ea Stop}}}"
                // 空骨架删不掉算成功（系统重建的骨架键无策略值，
                // 不触发组织提示），不记失败、不重复计数；非空才
                // 记失败并进 SYSTEM 兜底批。
                + @"catch{if((Test-Path $k -ea 0) -and -not(KeyEmpty $k)){Stub 'K' $k '';Fail($k+':空键删除失败 '+$_)}}};"
                // DelKey: ri 删不掉（如 Printers 键报 subkey does not exist）
                // 时 OwnKey 后再 ri、最后 reg.exe delete 兜底；删后键被系统
                // 重建成空骨架（无值无子键，如 spooler 重建 Printers）算成功；
                // 失败只记一条，不重复报删后仍存在。
                + @"function RegPath($k){$k.Replace('Registry::HKEY_USERS\','HKU\').Replace('HKLM:\','HKLM\').Replace('HKCU:\','HKCU\')};"
                // 无值判定须递归：Printers 等键被 spooler 重建成带空子键的
                // 骨架，只看顶层会误判删后仍存在（2026-12-31 实测
                // reg delete partially completed 后整项失败）。
                + @"function KeyEmpty($k){try{$i=gi $k -ea Stop;"
                + @"if($i.GetValueNames().Count -gt 0){return $false};"
                + @"foreach($s in @($i.GetSubKeyNames())){if(-not(KeyEmpty ($k+'\'+$s))){return $false}};"
                + @"return $true}catch{return $false}};"
                + @"function DelKey($k){if(IsSkel $k){Fail($k+':系统骨架根，拒绝整键删除');return};"
                + @"try{$e=Test-Path $k -ea Stop}"
                + @"catch{Stub 'K' $k '';Fail($k+':读失败未删 '+$_);return};"
                + @"if(-not $e){return};"
                + @"if(HasKeep $k){CleanKey $k;return};"
                + @"$err='';try{ri $k -Recurse -Force -ea Stop}catch{$err=''+$_;"
                + @"OwnKey $k;try{ri $k -Recurse -Force -ea Stop;$err=''}catch{$err=''+$_;"
                + @"$rout=& reg.exe delete (RegPath $k) /f 2>&1;"
                + @"if($LASTEXITCODE -eq 0){$err=''}else{$err='reg delete '+$LASTEXITCODE+' '+($rout -join ' ')}}}"
                // 整键删不掉时逐值清理兜底：值清完只剩骨架即成功，
                // 策略值没了组织提示就消失，不必强删系统骨架键。
                + @"try{if(Test-Path $k -ea Stop){if(KeyEmpty $k){return};"
                + @"$fb=$global:fails.Count;CleanKey $k;"
                + @"if(-not(Test-Path $k -ea 0) -or (KeyEmpty $k)){"
                + @"if($global:fails.Count -gt $fb){if($fb -eq 0){$global:fails=@()}"
                + @"else{$global:fails=@($global:fails[0..($fb-1)])}};return};"
                + @"Stub 'K' $k '';Fail($k+':删后仍存在 '+$err)}}"
                + @"catch{Stub 'K' $k '';Fail($k+':删后回读失败 '+$_)}};"
                // DelVal 直接删值，不备份。受保护值与 CurrentVersion\\Policies
                // 普通系统值（$cvkeep，UAC 等）跳过。rp 被 ACL 拒绝时（如
                // Printers\\DriverRanking 归 spooler/SYSTEM，普通删除一直
                // 失败、残留清不掉）取所有权重试，再 reg.exe delete /v 兜底。
                + @"function Names($k){@((gi $k -ea Stop).GetValueNames())};"
                + @"function IsCvKeep($k,$n){if($null -eq $global:cvkeep){return $false};"
                + @"$f=($k+'|'+$n).ToLower();foreach($x in $global:cvkeep){if($f.EndsWith($x)){return $true}};return $false};"
                + @"function DelVal($k,$n){if($keep.ContainsKey(($k+'|'+$n).ToLower())){return};"
                + @"if(IsCvKeep $k $n){return};"
                + @"try{if(-not(Test-Path $k -ea Stop)){return};"
                + @"if((Names $k) -notcontains $n){return};"
                + @"try{rp $k -Name $n -Force -ea Stop}catch{OwnKey $k;"
                + @"try{rp $k -Name $n -Force -ea Stop}catch{"
                + @"if($n -eq ''){& reg.exe delete (RegPath $k) /ve /f 2>&1|Out-Null}"
                + @"else{& reg.exe delete (RegPath $k) /v $n /f 2>&1|Out-Null}}};"
                + @"if((Names $k) -contains $n){Stub 'V' $k $n;Fail($k+'\'+$n+':删后仍存在')}}"
                + @"catch{Stub 'V' $k $n;Fail($k+'\'+$n+':'+$_)}};";
            // 结尾 SYSTEM 计划任务兜底：Stub 攒批的残留值/键先去重
            // 并回读过滤（已消失/空骨架算成功，清对应失败不重复
            // 计数），仍残留的写子脚本+清单，注册 SYSTEM 计划任务
            // 批量删（Register-ScheduledTask 失败再 schtasks 兜底），
            // 等结果文件（上限 90 秒），注销任务删临时文件，最后
            // 逐项回读验证：值消失/键消失或空骨架才清失败记录，
            // 仍残留如实保留失败。HKCU 残留转桌面用户 SID 路径。
            string sysFallback =
                @"function PruneFail($t,$k,$n){$prefix=if($t -eq 'V'){$k+'\'+$n+':'}else{$k+':'};"
                + @"$global:fails=@($global:fails|?{-not $_.StartsWith($prefix)})};"
                + @"function StillThere($t,$k,$n){try{"
                + @"if($t -eq 'V'){return ((Test-Path $k -ea Stop) -and ((Names $k) -contains $n))};"
                + @"return ((Test-Path $k -ea Stop) -and -not(KeyEmpty $k))}catch{return $true}};"
                + @"function SysFallback{if($global:stub.Count -eq 0){return};"
                + @"$targets=@();$seen=@{};"
                + @"foreach($line in $global:stub){if($seen.ContainsKey($line)){continue};$seen[$line]=$true;"
                + @"$p=$line.Split([char]9);if($p.Count -lt 2){continue};"
                + @"$n='';if($p.Count -gt 2){$n=$p[2]};"
                + @"if(StillThere $p[0] $p[1] $n){$targets+=$line}else{PruneFail $p[0] $p[1] $n}};"
                + @"if($targets.Count -eq 0){return};"
                + @"Write-Output ('普通删除残留 '+$targets.Count+' 项，SYSTEM 计划任务兜底批量删除');"
                + @"$uid=[guid]::NewGuid().ToString('N').Substring(0,12);$tn='WinTuneOrgClean-'+$uid;"
                + @"$dir=$env:SystemRoot+'\Temp';$sp=$dir+'\'+$tn+'.ps1';$dp=$dir+'\'+$tn+'.txt';$rp=$sp+'.result';"
                + @"$lines=@();$skipHkcu=0;"
                + @"foreach($line in $targets){$p=$line.Split([char]9);$k=$p[1];"
                + @"if($k.StartsWith('HKCU:\')){if($global:dsid){$k='Registry::HKEY_USERS\'+$global:dsid+'\'+$k.Substring(6)}"
                + @"else{$skipHkcu++;continue}};"
                + @"$n='';if($p.Count -gt 2){$n=$p[2]};$lines+=($p[0]+[char]9+$k+[char]9+$n)};"
                + @"if($skipHkcu -gt 0){Fail('SYSTEM兜底跳过 HKCU 残留 '+$skipHkcu+' 项（桌面用户 SID 未知）')};"
                + @"if($lines.Count -gt 0){try{"
                + @"[IO.File]::WriteAllLines($dp,$lines);"
                + @"$loop='foreach($line in @(gc '''+$dp+''')){$p=$line.Split([char]9);if($p.Count -lt 2){continue};"
                + @"$k=$p[1];$n='''';if($p.Count -gt 2){$n=$p[2]};"
                + @"if($p[0] -eq ''K'' -and (IsSkel $k)){continue};OwnKey $k;"
                + @"if($p[0] -eq ''V''){try{rp $k -Name $n -Force -ea Stop}catch{"
                + @"if($n -eq ''''){& reg.exe delete (RegPath $k) /ve /f 2>&1|Out-Null}"
                + @"else{& reg.exe delete (RegPath $k) /v $n /f 2>&1|Out-Null}}}"
                + @"else{try{ri $k -Recurse -Force -ea Stop}catch{& reg.exe delete (RegPath $k) /f 2>&1|Out-Null}}}';"
                + @"$child=@('$ErrorActionPreference=''Continue''',"
                + @"'$keep=@{};$global:fails=@();function Fail($m){};',"
                + @"'$sid=[System.Security.Principal.SecurityIdentifier]''S-1-5-32-544'';',"
                + @"'$RR=[System.Security.AccessControl.RegistryRights];',"
                + @"'$rights=$RR::TakeOwnership -bor $RR::ChangePermissions -bor $RR::ReadKey;',"
                + @"'$rule=New-Object System.Security.AccessControl.RegistryAccessRule($sid,''FullControl'',''ContainerInherit,ObjectInherit'',''None'',''Allow'');',"
                + @"('function IsSkel{'+${function:IsSkel}+'}'),"
                + @"('function OwnRec{'+${function:OwnRec}+'}'),"
                + @"('function OwnKey{'+${function:OwnKey}+'}'),"
                + @"('function RegPath{'+${function:RegPath}+'}'),"
                + @"('function Names{'+${function:Names}+'}'),"
                + @"$loop,"
                + @"('''done''|Set-Content -LiteralPath '''+$rp+''' -Encoding ASCII'));"
                + @"[IO.File]::WriteAllLines($sp,$child);"
                + @"$q=[char]34;$registered=$false;$taskErr='';"
                + @"try{$act=New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ('-NoProfile -ExecutionPolicy Bypass -File '+$q+$sp+$q);"
                + @"$prin=New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest;"
                + @"Register-ScheduledTask -TaskName $tn -Action $act -Principal $prin -Force -ea Stop|Out-Null;"
                + @"Start-ScheduledTask -TaskName $tn -ea Stop;$registered=$true}catch{$taskErr=''+$_};"
                + @"if(-not $registered){"
                + @"& schtasks.exe /create /tn $tn /tr ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File '+$q+$sp+$q) /ru SYSTEM /rl HIGHEST /sc ONCE /st 00:00 /f 2>&1|Out-Null;"
                + @"if($LASTEXITCODE -eq 0){& schtasks.exe /run /tn $tn 2>&1|Out-Null;$registered=($LASTEXITCODE -eq 0)}};"
                + @"if(-not $registered){Fail('SYSTEM计划任务注册/启动失败: '+$taskErr)}"
                + @"else{$waited=0;while($waited -lt 90000 -and -not(Test-Path $rp)){Start-Sleep -Milliseconds 500;$waited+=500};"
                + @"if(-not(Test-Path $rp)){Fail('SYSTEM计划任务兜底超时未完成（90秒）')}}"
                + @"}catch{Fail('SYSTEM计划任务兜底异常: '+$_)}"
                // 超时/异常时先停正在跑的 SYSTEM 子任务再注销删
                // 文件：旧版直接注销+删脚本，子进程可能仍在删
                // 注册表并在删后重建 .result 残留文件。
                + @"finally{try{Stop-ScheduledTask -TaskName $tn -ea Stop}"
                + @"catch{& schtasks.exe /end /tn $tn 2>&1|Out-Null};Start-Sleep -Milliseconds 500;"
                + @"try{Unregister-ScheduledTask -TaskName $tn -Confirm:$false -ea Stop}"
                + @"catch{& schtasks.exe /delete /tn $tn /f 2>&1|Out-Null};"
                + @"ri $sp,$dp,$rp -Force -ea 0;Start-Sleep -Milliseconds 300;"
                + @"ri $sp,$dp,$rp -Force -ea 0}};"
                + @"$okCount=0;$leftCount=0;"
                + @"foreach($line in $targets){$p=$line.Split([char]9);"
                + @"$n='';if($p.Count -gt 2){$n=$p[2]};"
                + @"if(StillThere $p[0] $p[1] $n){$leftCount++}else{$okCount++;PruneFail $p[0] $p[1] $n}};"
                + @"Write-Output ('SYSTEM兜底回读：成功 '+$okCount+' 项，仍残留 '+$leftCount+' 项')};"
                + @"SysFallback;";
            string post = sysFallback
                + "$fails=@($fails|Select-Object -Unique);"
                + "if($fails.Count){Write-Output ('清理失败 '+$fails.Count+' 项:');"
                + "$fails|%{Write-Output $_};exit 1};"
                + "Write-Output '清理完成';exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + pre + script + post + "\"";
        }

        public static string PolicyCleanCommand() { return PolicyCleanCommand(false); }
        public static string PolicyCleanCommand(bool forExecution)
        {
            // 整树清理：Policies\\Microsoft 全部子键（Edge/EdgeUpdate 除外）
            // + WOW6432Node 镜像 + CurrentVersion\\Policies 整树（UAC 等
            // 普通值 $cvkeep 与已优化保护值保留）。旧版逐根清单漏根导致
            // 搜索/高级应用设置组织提示清不掉，整树口径与检测计数一致。
            List<string> roots = new List<string>();
            string[] hives = new string[] { "HKLM:", "HKCU:" };
            foreach (string h in hives)
                roots.Add(h + @"\SOFTWARE\Policies\Microsoft");
            string sid = DesktopSid();
            if (sid.Length > 0)
                roots.Add(@"Registry::HKEY_USERS\" + sid + @"\SOFTWARE\Policies\Microsoft");
            roots.Add(@"HKLM:\SOFTWARE\WOW6432Node\Policies\Microsoft");
            roots.Add(@"HKCU:\Software\WOW6432Node\Policies\Microsoft");
            if (sid.Length > 0)
                roots.Add(@"Registry::HKEY_USERS\" + sid + @"\Software\WOW6432Node\Policies\Microsoft");
            List<string> cvRoots = new List<string>();
            foreach (string h in hives)
            {
                cvRoots.Add(h + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies");
                // WOW6432 镜像同口径：旧版漏清，32 位策略残留（如搜索
                // DisableSearchHistory 写在 WOW 下）检测/清理都看不到
                cvRoots.Add(h + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies");
            }
            if (sid.Length > 0)
            {
                cvRoots.Add(@"Registry::HKEY_USERS\" + sid
                    + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies");
                cvRoots.Add(@"Registry::HKEY_USERS\" + sid
                    + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies");
            }
            List<string> cvKeep = new List<string>();
            foreach (string kv in CvKeepValues)
                cvKeep.Add(@"\currentversion\policies\" + kv);
            string script =
                "$global:cvkeep=@(" + PsQuoteList(cvKeep) + "); "
                // CleanTree：删根下全部值 + 逐子键 DelKey（跳过 Edge/
                // EdgeUpdate，归 Edge 清理项）；根键本身保留骨架。
                + "function CleanTree($k){try{if(-not(Test-Path $k -ea Stop)){return};"
                + "$i=gi $k -ea Stop;$vals=@($i.GetValueNames());$subs=@($i.GetSubKeyNames())}"
                + "catch{Fail($k+':读失败未删 '+$_);return};"
                + "foreach($v in $vals){DelVal $k $v};"
                + "foreach($x in $subs){"
                + "if($x -eq 'Edge' -or $x -eq 'EdgeUpdate'){continue};"
                + "DelKey ($k+'\\'+$x)}}; "
                + "$r=@(" + PsQuoteList(roots) + "); foreach($k in $r){CleanTree $k}; "
                // Policies 下非 Microsoft 厂商根同样触发组织提示，旧版只清
                // Microsoft 整树漏掉（如第三方策略残留），逐厂商根删除；
                // 根下直属值一并删。Microsoft 根已由 CleanTree 处理。
                + "function CleanVendors($k){try{if(-not(Test-Path $k -ea Stop)){return};"
                + "$i=gi $k -ea Stop;$vals=@($i.GetValueNames());$subs=@($i.GetSubKeyNames())}"
                + "catch{Fail($k+':读失败未删 '+$_);return};"
                + "foreach($v in $vals){DelVal $k $v};"
                + "foreach($x in $subs){if($x -eq 'Microsoft'){continue};"
                + "DelKey ($k+'\\'+$x)}}; "
                + "$vr=@('HKLM:\\SOFTWARE\\Policies','HKCU:\\Software\\Policies',"
                + "'HKLM:\\SOFTWARE\\WOW6432Node\\Policies','HKCU:\\Software\\WOW6432Node\\Policies'"
                + (sid.Length > 0 ? ",'Registry::HKEY_USERS\\" + sid + "\\Software\\Policies','Registry::HKEY_USERS\\" + sid + "\\Software\\WOW6432Node\\Policies'" : "")
                + "); foreach($k in $vr){CleanVendors $k}; "
                // CurrentVersion\\Policies 整树逐值清理（CleanKey 递归，
                // DelVal 内跳过 $cvkeep 普通值与受保护值，空子键顺带删）
                + "$r=@(" + PsQuoteList(cvRoots) + "); foreach($k in $r){"
                + "try{if(Test-Path $k -ea Stop){CleanKey $k}}"
                + "catch{Fail($k+':读失败未删 '+$_)}}; "
                // Windows Update 暂停/策略残留在 UX Settings 里也会让更新页显示组织管理
                + "$n='" + string.Join(",", UxSettingsValues) + "'.Split(','); "
                + "foreach($v in $n){DelVal 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UX\\Settings' $v}; "
                + "foreach($v in $n){DelVal 'HKLM:\\SOFTWARE\\Microsoft\\WindowsUpdate\\UpdatePolicy\\Settings' $v}; "
                // 本地组策略文件一并删（原单列勾选项已移除并入本项）：
                // 只删注册表不删 Registry.pol，刷新组策略会重新应用限制
                + LocalGpoCleanScript();
            return PsCommand(script, forExecution ? WriteKeepFile() : null);
        }

        public static string EdgeCleanCommand() { return EdgeCleanCommand(false); }
        public static string EdgeCleanCommand(bool forExecution)
        {
            List<string> roots = new List<string>();
            AddPsPaths(roots, EdgeRelRoots, true);
            // WOW 镜像须含 HKCU/桌面用户两份：旧版只清 HKLM WOW，
            // 组策略项的 CleanTree 又跳过 Edge/EdgeUpdate，
            // HKCU WOW 下 Edge 策略三处口径全漏、永远清不掉。
            AddPsPaths(roots, new string[] {
                @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge",
                @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate" }, true);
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
            // EnterpriseResourceManager 子键。不备份直接删，删不掉取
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
                // DelSub：按谓词删子键；DelVals：删键下全部值（均不备份）。
                // 谓词/枚举读失败如实记 Fail（旧版谓词异常吞成 $false、
                // 枚举抛错被 Continue 吞，残留没删却报成功）；谓词
                // 未知时不进 SYSTEM 批（分不清登记还是系统子键）。
                // 确认要删的子键删不掉进 Stub，结尾 SYSTEM 批兜底
                // （只删该子键，骨架根被 IsSkel/Stub 双重拦截）；
                // 删后重建成空骨架算成功，与 DelKey/计数口径一致。
                + "function DelSub($k,$pred){ try{$e=Test-Path $k -ea Stop; "
                + "$subs=if($e){@((gi $k -ea Stop).GetSubKeyNames())}else{@()}}"
                + "catch{Fail($k+':读失败未删 '+$_);return}; "
                + "if(-not $e){return}; "
                + "foreach($s in $subs){ $full=$k+'\\'+$s; $do=$false; "
                + "try{$do=[bool](& $pred $s $full)}"
                + "catch{Fail($full+':谓词读取失败未删 '+$_);continue}; if($do){ "
                + "if(IsSkel $full){Fail($full+':系统骨架根，拒绝整键删除');continue}; "
                + "try{ri $full -Recurse -Force -ea Stop}catch{OwnKey $full; "
                + "try{ri $full -Recurse -Force -ea Stop}catch{}}; "
                + "try{if((Test-Path $full -ea Stop) -and -not(KeyEmpty $full))"
                + "{Stub 'K' $full '';Fail($full+':删后仍存在')}}"
                + "catch{Stub 'K' $full '';Fail($full+':删后回读失败 '+$_)} } } }; "
                + "function DelVals($k){ try{$e=Test-Path $k -ea Stop; "
                + "$vals=if($e){@((gi $k -ea Stop).GetValueNames())}else{@()}}"
                + "catch{Fail($k+':读失败未删 '+$_);return}; "
                + "if(-not $e){return}; "
                + "foreach($v in $vals){DelVal $k $v} }; "
                // 有效 MDM 登记子键（保留 EnrollmentState/Type 骨架）
                + "$r=@(" + PsQuoteList(enrollRoots) + "); "
                + "foreach($k in $r){ DelSub $k {param($s,$f) $v=gp $f -ea Stop; "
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
                + "{param($s,$f) @((gi $f -ea Stop).GetValueNames()).Count -gt 0 -or @((gi $f -ea Stop).GetSubKeyNames()).Count -gt 0}; "
                // DMClient 登记 GUID 子键（保留根与 Poll 等系统子键）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\DMClient' "
                + "{param($s,$f) $s -match '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'}; "
                // EnterpriseResourceManager 子键（保留根）
                // ERM 只删登记 GUID 子键，Tracked 等系统子键是骨架不碰
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\EnterpriseResourceManager' "
                + "{param($s,$f) $s -match '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'}; "
                // WorkplaceJoin 租户登记（保留根）
                + "DelSub 'HKLM:\\SOFTWARE\\Microsoft\\WorkplaceJoin\\JoinInfo' "
                + "{param($s,$f) $v=gp $f -ea Stop; "
                + "($null -ne $v) -and (($v.TenantId) -or ($v.UserEmail))}; "
                + "if($wasRunning){ try{ Start-Service dmwappushservice -ea Stop; "
                + "$svc=Get-Service dmwappushservice -ea Stop; "
                + "$svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $svc.Refresh(); "
                + "if($svc.Status -ne 'Running'){ $fails+=('dmwappushservice 回读未运行: '+$svc.Status) } } "
                + "catch{ $fails+=('启 dmwappushservice: '+$_) } }; "
                // EnterpriseMgmt 任务：直接注销（不导出 XML 备份），
                // 注销后回读确认任务已消失；枚举失败不算无任务。
                // 全量枚举后按 TaskPath 过滤（旧版 -TaskPath 通配
                // 可能漏直属任务）；计数数的是任务文件，注销成功
                // 后再清孤儿任务文件并回读，否则只剩文件时计数
                // 永远 >0、清理却报成功（假成功）。有任务注销
                // 失败时不删文件，免得文件没了任务还在、计数假 0。
                + "$t=@(); $taskBad=$false; "
                + "try{ $t=@(Get-ScheduledTask -ea Stop | "
                + "Where-Object{ $_.TaskPath -like '\\Microsoft\\Windows\\EnterpriseMgmt\\*' }) } "
                + "catch{ $taskBad=$true; $fails+=('枚举 EnterpriseMgmt 任务失败: '+$_) }; "
                + "foreach($x in $t){ try{ "
                + "Unregister-ScheduledTask -InputObject $x -Confirm:$false -ea Stop; "
                + "$still=Get-ScheduledTask -TaskPath $x.TaskPath -TaskName $x.TaskName -ea 0; "
                + "if($null -ne $still){ $taskBad=$true; "
                + "$fails+=('任务 '+$x.TaskPath+$x.TaskName+' 注销后仍存在') } } "
                + "catch{ $taskBad=$true; $fails+=('任务 '+$x.TaskPath+$x.TaskName+':'+$_) } }; "
                + "if(-not $taskBad){ $tdir=$env:SystemRoot+'\\System32\\Tasks\\Microsoft\\Windows\\EnterpriseMgmt'; "
                + "try{ if(Test-Path $tdir -ea Stop){ "
                + "foreach($f in @(Get-ChildItem $tdir -Recurse -File -Force -ea Stop)){ "
                + "try{ Remove-Item -LiteralPath $f.FullName -Force -ea Stop } "
                + "catch{ $fails+=('任务文件 '+$f.FullName+':'+$_) } }; "
                + "$left=@(Get-ChildItem $tdir -Recurse -File -Force -ea Stop); "
                + "if($left.Count -gt 0){ $fails+=('EnterpriseMgmt 任务文件残留 '+$left.Count+' 个') } } } "
                + "catch{ $fails+=('EnterpriseMgmt 任务文件清理/回读失败: '+$_) } }; ";
            return PsCommand(script);
        }

        // 本地组策略文件清理脚本（并入组策略清理项，不再单列勾选项）：
        // 直接删 Registry.pol 等残留（不备份），gpupdate 后不再重新应用。
        // 域下发的策略不在此文件里，删了也会被重新下发。
        static string LocalGpoCleanScript()
        {
            // 不删 Group Policy\History/State：那是 gpclient 常驻状态键，
            // 整键删会让组策略/设置状态异常；删 Registry.pol 已足够，
            // gpupdate 后状态由系统自行重建。
            string script =
                "$src=@(($env:SystemRoot+'\\System32\\GroupPolicy'),($env:SystemRoot+'\\System32\\GroupPolicyUsers')); "
                + "foreach($s in $src){ try{ $srcExists=Test-Path $s -ErrorAction Stop } "
                + "catch{ $fails+=('读取失败,未删除 Registry.pol: '+$s+' : '+$_.Exception.Message); continue }; "
                + "if($srcExists){ try{ $pols=@(Get-ChildItem $s -Recurse -File -Force -ErrorAction Stop | "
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
                + "catch{ $fails+=($s+' : 组策略文件残留回读失败 '+$_.Exception.Message) } } }; ";
            return script;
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
        //    清理命令只删登记/策略子键与值，绝不整键删这些骨架根。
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
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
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
            return CountKeyValues(kind, path,
                excludeSub == null ? null : new string[] { excludeSub });
        }
        static int CountKeyValues(string kind, string path, string[] excludeTop)
        {
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null) return 0;
                    return CountKeyValuesRec(k, kind, path, excludeTop, true);
                }
            }
            catch { return -1; }
        }
        static int CountKeyValuesRec(RegistryKey k, string kind, string path,
            string[] excludeTop, bool top)
        {
            int n = 0;
            bool mayProtect = MayHaveProtected(kind, path);
            foreach (string name in k.GetValueNames())
            {
                // 已优化项自己写的策略值不计残留；CurrentVersion\Policies
                // 普通系统值（UAC 等）不计残留、清理保留
                if (IsCvKeep(path, name)) continue;
                if (mayProtect && IsProtected(kind, path, name,
                        k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames)))
                    continue;
                n++;
            }
            foreach (string sub in k.GetSubKeyNames())
            {
                if (top && excludeTop != null)
                {
                    bool skip = false;
                    foreach (string ex in excludeTop)
                        if (string.Equals(sub, ex, StringComparison.OrdinalIgnoreCase))
                            skip = true;
                    if (skip) continue;
                }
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
                            "^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$"))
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
                CountKeyValues("HKLM", @"SOFTWARE\Microsoft\PolicyManager\current\user", (string[])null)));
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
                    // 整树口径与清理命令一致：Policies\Microsoft 全部子键
                    // （Edge/EdgeUpdate 除外）+ WOW 镜像 +
                    // CurrentVersion\Policies 整树（普通值/保护值不计）
                    foreach (HiveRef h in PolicyHives())
                    {
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"SOFTWARE\Policies\Microsoft", PolicyTreeExcludeTop));
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
                            (string[])null));
                    }
                    // Policies 非 Microsoft 厂商根 + HKCU WOW 镜像：
                    // 同样触发设置页组织提示，旧版检测/清理都漏（搜索页
                    // 提示残留时检测只剩 Printers 的可能来源之一）。
                    foreach (HiveRef h in PolicyHives())
                    {
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"SOFTWARE\Policies", new string[] { "Microsoft" }));
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"Software\WOW6432Node\Policies\Microsoft",
                            PolicyTreeExcludeTop));
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"Software\WOW6432Node\Policies",
                            new string[] { "Microsoft" }));
                        n = AddCount(n, CountKeyValues(h.Kind,
                            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies",
                            (string[])null));
                    }
                    n = AddCount(n, CountListedValues("HKLM",
                        @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", UxSettingsValues));
                    n = AddCount(n, CountListedValues("HKLM",
                        @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\Settings", UxSettingsValues));
                    // 本地组策略文件已并入本项清理，残留文件计入本项计数
                    List<string> pol = GpoPolFiles();
                    n = AddCount(n, pol == null ? -1 : pol.Count);
                }
                else if (kind == "edge")
                {
                    foreach (HiveRef h in PolicyHives())
                    {
                        foreach (string rel in EdgeRelRoots)
                            n = AddCount(n, CountKeyValues(h.Kind, rel, (string[])null));
                        // WOW 镜像含 HKCU 两份，与清理命令同口径
                        n = AddCount(n, CountKeyValues(h.Kind, @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge", (string[])null));
                        n = AddCount(n, CountKeyValues(h.Kind, @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate", (string[])null));
                    }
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
        // 被跳过的已优化策略值明细（结论列明是哪项，避免只报数字
        // 无法判断它是否触发设置页组织提示）
        static List<string> scanSkippedLines;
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
            return ScanKey(sb, hive, path, display, maxLines, ref omitted, null);
        }
        static int ScanKey(StringBuilder sb, string hive, string path, string display,
            int maxLines, ref int omitted, string[] excludeTop)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(hive, path))
                {
                    if (k == null) return 0;
                    int quota = maxLines;
                    count += ScanKeyRec(sb, k, display, hive, path,
                        ref quota, ref omitted, excludeTop, true);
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
            string kind, string path, ref int maxLines, ref int omitted,
            string[] excludeTop, bool top)
        {
            int count = 0;
            foreach (string name in k.GetValueNames())
            {
                if (scanSeen != null && !scanSeen.Add(kind + "\\" + path + "\\" + name))
                    continue; // 已在前一节计过，不重复计数/列出
                object raw = k.GetValue(name, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (IsCvKeep(path, name)) continue; // UAC 等普通值不计残留
                if (IsProtected(kind, path, name, raw))
                {
                    scanSkipped++; // 已优化项自己写的策略值：跳过不计残留
                    if (scanSkippedLines != null && scanSkippedLines.Count < 20)
                        scanSkippedLines.Add(display + "  "
                            + (name.Length == 0 ? "(默认)" : name)
                            + " = " + FormatValue(raw));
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
                if (top && excludeTop != null)
                {
                    bool skip = false;
                    foreach (string ex in excludeTop)
                        if (string.Equals(sub, ex, StringComparison.OrdinalIgnoreCase))
                            skip = true;
                    if (skip) continue;
                }
                try
                {
                    using (RegistryKey sk = k.OpenSubKey(sub, false))
                    {
                        if (sk == null) scanReadFailed = true;
                        else count += ScanKeyRec(sb, sk, display + "\\" + sub,
                                kind, path + "\\" + sub, ref maxLines, ref omitted,
                                null, false);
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
                                if (scanSkippedLines != null && scanSkippedLines.Count < 20)
                                    scanSkippedLines.Add(display + "\\" + path + "  "
                                        + name + " = " + FormatValue(v));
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

        // 搜索页专项列举：把某个键下的值逐项列出（存在才列），
        // 受保护的已优化策略值标注「清理保留」——它同样可能触发
        // 设置页组织提示，只是残留计数跳过它，专项必须露出来。
        // nameFilter 非空时只列值名含该子串的值。返回列出个数。
        static int ListKeyValues(StringBuilder sb, string kind, string path,
            string display, string nameFilter)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null) return 0;
                    foreach (string name in k.GetValueNames())
                    {
                        if (nameFilter != null)
                        {
                            bool hit = false;
                            foreach (string f in nameFilter.Split('|'))
                                if (name.IndexOf(f,
                                    StringComparison.OrdinalIgnoreCase) >= 0) hit = true;
                            if (!hit) continue;
                        }
                        object raw = k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);
                        count++;
                        sb.AppendLine("  " + display + "  "
                            + (name.Length == 0 ? "(默认)" : name)
                            + " = " + FormatValue(raw)
                            + (IsProtected(kind, path, name, raw)
                                ? "（WinTune 已优化项策略值，残留计数跳过、组织清理保留；若它触发提示，还原对应优化项）"
                                : IsCvKeep(path, name) ? "（普通系统值，清理保留）" : ""));
                    }
                }
            }
            catch (Exception ex)
            {
                scanReadFailed = true;
                sb.AppendLine("  " + display + " 读取失败（未知）: " + ex.Message);
            }
            return count;
        }
        // 普通键全列（SearchSettings/Search 等设置开关本身的位置）：
        // 含历史/要点/云搜索/SafeSearch 全部普通值，标注非策略。
        static int ListOrdinaryKey(StringBuilder sb, string kind, string path,
            string display)
        {
            int count = 0;
            try
            {
                using (RegistryKey k = OpenOrgKey(kind, path))
                {
                    if (k == null)
                    {
                        sb.AppendLine("  " + display + "：键不存在（全部默认）");
                        return 0;
                    }
                    foreach (string name in k.GetValueNames())
                    {
                        object raw = k.GetValue(name, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);
                        count++;
                        sb.AppendLine("  " + display + "  "
                            + (name.Length == 0 ? "(默认)" : name)
                            + " = " + FormatValue(raw) + "（普通键，非组织策略）");
                    }
                    if (count == 0) sb.AppendLine("  " + display + "：无值（全部默认）");
                }
            }
            catch (Exception ex)
            {
                scanReadFailed = true;
                sb.AppendLine("  " + display + " 读取失败（未知）: " + ex.Message);
            }
            return count;
        }

        static readonly object ScanGate = new object();
        public static string Scan()
        {
            // scanSeen/scanSkipped 等是静态状态：并发检测会互相
            // 污染计数，串行化（后点的一次等前一次跑完）。
            lock (ScanGate) return ScanCore();
        }
        static string ScanCore()
        {
            EnsureCatalog();
            InvalidateCache();
            scanSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            scanSkipped = 0;
            scanSkippedLines = new List<string>();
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

            // 组策略残留（与「清理组策略组织」项同清单：策略根 + 限制值 +
            // DisallowRun/RestrictRun + 更新 UX 暂停值，含两个 HKCU）
            sb.AppendLine("[组策略残留 " + CountText(policyCount) + " 个值]");
            omitted = 0;
            foreach (HiveRef h in PolicyHives())
            {
                ScanKey(sb, h.Kind, @"SOFTWARE\Policies\Microsoft",
                    h.Label + @"\SOFTWARE\Policies\Microsoft", 20, ref omitted,
                    PolicyTreeExcludeTop);
                ScanKey(sb, h.Kind,
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
                    h.Label + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
                    20, ref omitted);
            }
            foreach (HiveRef h in PolicyHives())
            {
                ScanKey(sb, h.Kind, @"SOFTWARE\Policies",
                    h.Label + @"\SOFTWARE\Policies（非Microsoft厂商）", 20, ref omitted,
                    new string[] { "Microsoft" });
                ScanKey(sb, h.Kind, @"Software\WOW6432Node\Policies\Microsoft",
                    h.Label + @"\Software\WOW6432Node\Policies\Microsoft", 20, ref omitted,
                    PolicyTreeExcludeTop);
                ScanKey(sb, h.Kind, @"Software\WOW6432Node\Policies",
                    h.Label + @"\Software\WOW6432Node\Policies（非Microsoft厂商）", 20, ref omitted,
                    new string[] { "Microsoft" });
                ScanKey(sb, h.Kind,
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies",
                    h.Label + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies",
                    20, ref omitted);
            }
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

            // Edge 策略（与「清理Edge组织」项同清单）
            sb.AppendLine("[Edge 策略残留 " + CountText(edgeCount) + " 个值]");
            omitted = 0;
            foreach (HiveRef h in PolicyHives())
            {
                foreach (string rel in EdgeRelRoots)
                    ScanKey(sb, h.Kind, rel, h.Label + "\\" + rel, 5, ref omitted);
                ScanKey(sb, h.Kind, @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge",
                    h.Label + @"\SOFTWARE\WOW6432Node\Policies\Microsoft\Edge", 5, ref omitted);
                ScanKey(sb, h.Kind, @"SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate",
                    h.Label + @"\SOFTWARE\WOW6432Node\Policies\Microsoft\EdgeUpdate", 5, ref omitted);
            }
            if (omitted > 0) sb.AppendLine("  …另有 " + omitted + " 个值未列出");
            if (edgeCount == 0) sb.AppendLine("  无（空骨架键不计）");
            else if (edgeCount < 0) sb.AppendLine("  读取失败，未知（不算已清理）");
            sb.AppendLine();

            // MDM 残留：只数有效登记与 PolicyManager 策略值；
            // Enrollments 系统条目、SyncML 默认 URI 表、knobs 电源
            // 默认值等骨架/默认值不计，清理也不整键删骨架根。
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

            // 搜索页专项：隐私和安全性>搜索（搜索权限）的组织提示
            // 真来源逐项列：Windows Search/Explorer/CloudContent
            // 策略键（HKLM+桌面 HKU+管理员 HKCU，含 WOW6432 与
            // CurrentVersion\Policies）、PolicyManager\current 的
            // Search/Experience/AboveLock、Edge 搜索策略；普通键
            // （SearchSettings 历史/要点/云搜索/SafeSearch、Search
            // Bing/任务栏模式）全列对照；WSearch 服务状态与
            // SearchHost 包设置存储一并列。索引已恢复、历史/要点
            // 已关而提示还在时，靠本节区分本地策略残留与云端管理。
            sb.AppendLine("[搜索页专项（隐私和安全性>搜索）]");
            int wsearchStart = -1;
            int wsearchDelayed = -1;
            try
            {
                using (RegistryKey k = Reg.OpenKey("HKLM",
                    @"SYSTEM\CurrentControlSet\Services\WSearch", false))
                {
                    if (k != null && k.GetValue("Start") != null)
                        wsearchStart = Convert.ToInt32(k.GetValue("Start"));
                    if (k != null && k.GetValue("DelayedAutoStart") != null)
                        wsearchDelayed = Convert.ToInt32(k.GetValue("DelayedAutoStart"));
                }
            }
            catch { scanReadFailed = true; }
            string wsearchRunning = "未知";
            try
            {
                string qOut;
                Runner.Run("sc.exe query WSearch", out qOut, 15);
                if (qOut != null && qOut.IndexOf("RUNNING",
                    StringComparison.OrdinalIgnoreCase) >= 0) wsearchRunning = "运行中";
                else if (qOut != null && qOut.IndexOf("STOPPED",
                    StringComparison.OrdinalIgnoreCase) >= 0) wsearchRunning = "已停止";
            }
            catch { }
            sb.AppendLine("  WSearch 索引服务: 启动类型 "
                + (wsearchStart == 2 ? "自动" + (wsearchDelayed == 1 ? "（延迟）" : "")
                : wsearchStart == 3 ? "手动"
                : wsearchStart == 4 ? "禁用"
                : "未知（" + wsearchStart + "）")
                + "，当前" + wsearchRunning
                + (wsearchStart == 4
                    ? "（索引未运行多为本工具「禁用索引服务」优化，搜索页可能因此灰显/提示，还原该项恢复自动，组织清理不会改服务）"
                    : wsearchStart == 3
                    ? "（手动可能未运行，多为「Windows Search 改为手动」优化，还原恢复自动）"
                    : "（索引正常，搜索页提示与 WSearch 无关，继续看下方策略来源）"));
            int searchPolicyHits = 0;
            sb.AppendLine("  -- 搜索相关策略值（存在即可能触发提示，清理可删）--");
            string[][] searchPolicyPaths = new string[][] {
                new string[] { @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", null },
                new string[] { @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "Search" },
                new string[] { @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", null },
                new string[] { @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Windows Search", null },
                new string[] { @"SOFTWARE\WOW6432Node\Policies\Microsoft\Windows\Explorer", "Search" },
                new string[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "Search" },
                new string[] { @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\Explorer", "Search" },
            };
            foreach (HiveRef h in PolicyHives())
                foreach (string[] pp in searchPolicyPaths)
                    searchPolicyHits += ListKeyValues(sb, h.Kind, pp[0],
                        h.Label + "\\" + pp[0], pp[1]);
            foreach (HiveRef h in PolicyHives())
                searchPolicyHits += ListKeyValues(sb, h.Kind,
                    @"SOFTWARE\Policies\Microsoft\Edge",
                    h.Label + @"\SOFTWARE\Policies\Microsoft\Edge", "Search|Bing");
            searchPolicyHits += ListKeyValues(sb, "HKLM",
                @"SOFTWARE\WOW6432Node\Policies\Microsoft\Edge",
                @"HKLM\SOFTWARE\WOW6432Node\Policies\Microsoft\Edge", "Search|Bing");
            string[] pmPaths = new string[] {
                @"SOFTWARE\Microsoft\PolicyManager\current\device\Search",
                @"SOFTWARE\Microsoft\PolicyManager\current\user\Search",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\Experience",
                @"SOFTWARE\Microsoft\PolicyManager\current\user\Experience",
                @"SOFTWARE\Microsoft\PolicyManager\current\device\AboveLock",
                @"SOFTWARE\Microsoft\PolicyManager\current\user\AboveLock",
            };
            foreach (string pp in pmPaths)
                searchPolicyHits += ListKeyValues(sb, "HKLM", pp, "HKLM\\" + pp, null);
            // PolicyManager\current 下其它含 Search 的策略区一并列
            foreach (string scope in new string[] { "device", "user" })
            {
                try
                {
                    using (RegistryKey k = Reg.OpenKey("HKLM",
                        @"SOFTWARE\Microsoft\PolicyManager\current\" + scope, false))
                    {
                        if (k != null)
                            foreach (string sub in k.GetSubKeyNames())
                                if (sub.IndexOf("Search",
                                    StringComparison.OrdinalIgnoreCase) >= 0
                                    && sub != "Search")
                                    searchPolicyHits += ListKeyValues(sb, "HKLM",
                                        @"SOFTWARE\Microsoft\PolicyManager\current\"
                                            + scope + "\\" + sub,
                                        @"HKLM\SOFTWARE\Microsoft\PolicyManager\current\"
                                            + scope + "\\" + sub, null);
                    }
                }
                catch { scanReadFailed = true; }
            }
            if (searchPolicyHits == 0)
                sb.AppendLine("  无搜索相关策略值（Windows Search/Explorer/CloudContent/Edge 策略键、"
                    + "CurrentVersion\\Policies、PolicyManager\\current 均无，含 WOW6432 与桌面用户 HKU）");
            sb.AppendLine("  -- 搜索普通键（设置开关本身，非组织策略）--");
            foreach (HiveRef h in UserHives())
            {
                ListOrdinaryKey(sb, h.Kind,
                    @"Software\Microsoft\Windows\CurrentVersion\SearchSettings",
                    h.Label + @"\Software\Microsoft\Windows\CurrentVersion\SearchSettings");
                ListOrdinaryKey(sb, h.Kind,
                    @"Software\Microsoft\Windows\CurrentVersion\Search",
                    h.Label + @"\Software\Microsoft\Windows\CurrentVersion\Search");
            }
            ListOrdinaryKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\SearchSettings",
                @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\SearchSettings");
            ListOrdinaryKey(sb, "HKLM",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Search",
                @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Search");
            sb.AppendLine("  普通键对照：IsDeviceSearchHistoryEnabled=搜索历史、"
                + "IsDynamicSearchBoxEnabled=搜索要点、IsMSACloudSearchEnabled/"
                + "IsAADCloudSearchEnabled=云内容搜索、SafeSearchMode=SafeSearch、"
                + "IsWebSuggestionsEnabled=联网建议、BingSearchEnabled=Bing 结果；"
                + "为 0 是开关已关，本身不触发组织提示。");
            // SearchHost/SearchUI 包设置存储：只列存在性，非策略来源，
            // 组织清理不删（重置包会丢搜索界面设置）。
            try
            {
                string profile = null;
                string dsid = ActualDesktopSid();
                if (dsid.Length > 0)
                    using (RegistryKey k = Reg.OpenKey("HKLM",
                        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\"
                            + dsid, false))
                    {
                        if (k != null)
                            profile = Convert.ToString(k.GetValue("ProfileImagePath"));
                    }
                if (string.IsNullOrEmpty(profile))
                    profile = Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile);
                foreach (string pkg in new string[] {
                    "MicrosoftWindows.Client.CBS_cw5n1h2txyewy",
                    "Microsoft.Windows.Search_cw5n1h2txyewy" })
                {
                    string settingsDat = Path.Combine(profile,
                        @"AppData\Local\Packages\" + pkg + @"\Settings\settings.dat");
                    sb.AppendLine("  SearchHost 包 " + pkg + " 设置存储: "
                        + (File.Exists(settingsDat)
                            ? "存在（" + new FileInfo(settingsDat).Length + " 字节，"
                                + new FileInfo(settingsDat).LastWriteTime
                                    .ToString("yyyy-MM-dd HH:mm")
                                + "；界面设置存储，非组织策略来源，清理不删）"
                            : "不存在"));
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("  SearchHost 包设置存储读取失败（未知）: " + ex.Message);
            }
            if (searchPolicyHits > 0)
                sb.AppendLine("  搜索页判定：上方 " + searchPolicyHits
                    + " 个搜索策略值即提示来源，勾选「清理组策略组织」"
                    + "（PolicyManager 的勾「清理MDM组织」、Edge 的勾「清理Edge组织」）"
                    + "点优化可删；标注「清理保留」的须还原对应优化项。删后注销再看。");
            else if (wsearchStart == 4 || wsearchStart == 3)
                sb.AppendLine("  搜索页判定：本地无搜索策略残留，首要嫌疑是 WSearch "
                    + (wsearchStart == 4 ? "被禁用" : "手动未运行")
                    + "，还原索引服务优化项恢复自动并启动后复查。");
            else
                sb.AppendLine("  搜索页判定：本地无搜索策略残留且索引正常，提示更可能来自"
                    + "微软账户云端 Consumer Cloud Policy / 家庭安全（SafeSearch 强制）"
                    + "或清理后未注销刷新；Printers 残留与被跳过的 AllowTelemetry "
                    + "与搜索页无关。云端策略组织清理删不到：注销/重启后仍提示且"
                    + "历史/要点开关灰显，即云端/家庭管理证据，需在微软账户/家庭设置里解除。");
            sb.AppendLine();

            sb.AppendLine("[结论]");
            if (scanSkipped > 0)
            {
                sb.AppendLine("已跳过 WinTune 已优化项的策略值 " + scanSkipped
                    + " 个（不计入残留，清理时保留）：");
                if (scanSkippedLines != null)
                    foreach (string line in scanSkippedLines)
                        sb.AppendLine("  跳过 " + line);
            }
            if (searchPolicyHits > 0)
                sb.AppendLine("搜索页提示来源：上方搜索页专项列出的 " + searchPolicyHits
                    + " 个搜索策略值，清理对应项可删（标注保留的还原对应优化项）。");
            else if (wsearchStart != 4 && wsearchStart != 3)
                sb.AppendLine("搜索页提示：本地无搜索策略残留且索引正常，若仍提示多为"
                    + "微软账户云端/家庭管理或未注销刷新，组织清理删不到云端策略。");
            if (total < 0 || polCount < 0 || scanReadFailed)
            {
                sb.AppendLine("检测中有读取失败，残留状态未知，不能判定已清理干净。");
                sb.AppendLine("请以管理员身份运行后重新检测；仍失败把本结果复制出来对照。");
                if (total > 0 || polCount > 0)
                    sb.AppendLine("已确认的残留：组策略 " + CountText(policyCount)
                        + "（含本地组策略文件 " + CountText(polCount) + " 个）、Edge 策略 "
                        + CountText(edgeCount) + "、MDM 登记/策略 " + CountText(mdmCount) + "。");
            }
            else if (total == 0 && polCount == 0)
            {
                sb.AppendLine("未检测到残留策略值与本地组策略文件。设置里若仍提示组织管理，");
                sb.AppendLine("多为清理后未注销/重启（开始菜单等策略需重新登录才刷新），或域/MDM 重新下发；");
                sb.AppendLine("注销或重启后再打开设置确认，并可再点一次本检测。");
            }
            else
            {
                // policyCount 已含本地组策略文件数，total 不再另加，
                // 否则同一批文件在结论里数两遍。
                sb.AppendLine("共检测到残留 " + total + " 处（组策略 " + CountText(policyCount)
                    + "（含本地组策略文件 " + CountText(polCount) + " 个）、Edge 策略 "
                    + CountText(edgeCount) + "、MDM 登记/策略 " + CountText(mdmCount) + "）。");
                sb.AppendLine("处理：全部勾选本页清理项后点「优化」（组策略项含本地组策略文件），");
                sb.AppendLine("完成后注销或重启，再点本检测复查；仍有残留把本结果复制出来对照。");
                if (domainJoined || cloudJoin > 0 || enrollCount > 0)
                    sb.AppendLine("注意：本机疑似域/MDM 管理，策略会被重新下发，彻底解除需退出域/取消登记。");
            }
            return sb.ToString();
        }
    }
}
