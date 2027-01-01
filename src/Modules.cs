using System;
using System.Collections.Generic;

namespace WinTune
{
    public static class Modules
    {
        static RegEntry D(string hive, string path, string name, int opt, int? def)
        { return new RegEntry(hive, path, name, "DWORD", opt.ToString(), def.HasValue ? def.Value.ToString() : null); }
        static RegEntry S(string hive, string path, string name, string opt, string def)
        { return new RegEntry(hive, path, name, "STRING", opt, def); }

        static TuneItem I(string module, string id, string cat, string name, string desc, RiskLevel risk,
            OsScope os, EffectKind effect, string presets, params RegEntry[] entries)
        {
            TuneItem t = new TuneItem();
            t.Id = id; t.Module = module; t.Category = cat; t.Name = name; t.Description = desc;
            t.Risk = risk; t.Os = os; t.Effect = effect; t.Presets = presets;
            t.Entries.AddRange(entries);
            return t;
        }
        static TuneItem Cmd(TuneItem t, string cmd, string restore)
        { t.Command = cmd; t.CommandRestore = restore; return t; }
        static TuneItem CmdT(TuneItem t, string cmd, string restore, int timeoutSec)
        { t.Command = cmd; t.CommandRestore = restore; t.CommandTimeout = timeoutSec; return t; }
        static TuneItem Irr(TuneItem t) { t.ForceIrreversible = true; return t; }
        static RegEntry Abs(RegEntry e) { e.AbsentOptimized = true; return e; }
        // Old policy residue: delete on optimize, never recreate on restore.
        static RegEntry DelPol(string hive, string path, string name)
        { RegEntry e = new RegEntry(hive, path, name, "DWORD", null, null);
          e.AbsentOptimized = true; e.CleanupOnly = true; return e; }
        static RegEntry DelPolS(string hive, string path, string name)
        { RegEntry e = new RegEntry(hive, path, name, "STRING", null, null);
          e.AbsentOptimized = true; e.CleanupOnly = true; return e; }
        static TuneItem Probe(TuneItem t, string probe) { t.StateProbe = probe; return t; }
        static RegEntry Exist(RegEntry e) { e.OnlyIfKeyExists = true; return e; }
        // 桌面用户配置文件路径 PS 片段：提权账户与桌面用户不同时
        // $env:LocalAppData/$env:TEMP 是提权账户的，清理类命令会清错
        // 用户还报成功。按桌面用户 SID 查 ProfileList 解析，
        // TEMP 读桌面用户 Environment 注册表值（展开 %USERPROFILE% 等）。
        static string PsDesktopProfile()
        {
            string sid = Reg.Sys != null ? Reg.Sys.UserSid : null;
            string sidLit = sid != null && System.Text.RegularExpressions.Regex.IsMatch(
                sid, @"^S-[0-9-]+$") ? sid : "";
            return "$wtSid='" + sidLit + "'; $wtProf=$env:USERPROFILE; "
                + "if($wtSid){ $pp=(Get-ItemProperty -LiteralPath ('HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\'+$wtSid) -ErrorAction SilentlyContinue).ProfileImagePath; "
                + "if($pp){ $wtProf=[Environment]::ExpandEnvironmentVariables($pp) } }; "
                + "$wtLocal=Join-Path $wtProf 'AppData\\Local'; $wtTemp=Join-Path $wtLocal 'Temp'; "
                + "if($wtSid){ $t=(Get-ItemProperty -LiteralPath ('Registry::HKEY_USERS\\'+$wtSid+'\\Environment') -Name TEMP -ErrorAction SilentlyContinue).TEMP; "
                + "if($t){ $t=$t.Replace('%USERPROFILE%',$wtProf).Replace('%LOCALAPPDATA%',$wtLocal); "
                + "if([IO.Path]::IsPathRooted($t)){ $wtTemp=$t } } }; ";
        }

        // IPv6 网卡绑定开关：逐网卡按确切名称执行（不用管道传对象、
        // 不用 SilentlyContinue/exit 0 吞错），执行后回读每块网卡
        // Enabled，任一失败/回读不符 exit 1 并输出网卡名与原因，
        // 上层据此报失败回滚，不再假成功。网卡名可能含通配符字符，
        // 用 WildcardPattern.Escape 转义后再传 -Name。
        static string Ipv6BindingCmd(bool enable)
        {
            string verb = enable ? "Enable" : "Disable";
            string want = enable ? "True" : "False";
            string cond = enable ? "-not $x.Enabled" : "$x.Enabled";
            string done = enable ? "IPv6 绑定已勾选" : "IPv6 绑定已取消";
            string bad = enable ? "回读仍未勾选" : "回读仍为勾选";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + "$ErrorActionPreference='Stop'; $fail=@(); "
                + "try{ $b=@(Get-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6 -ErrorAction Stop) }"
                + "catch{ Write-Output ('读取网卡 IPv6 绑定失败: '+$_.Exception.Message); exit 1 }; "
                + "if($b.Count -eq 0){ Write-Output '未找到 ms_tcpip6 网卡绑定（IPv6 组件可能已被 DisabledComponents=255 禁用，请重启后再点还原）'; exit 1 }; "
                + "foreach($x in $b){ try{ if(" + cond + "){ " + verb
                + "-NetAdapterBinding -Name ([System.Management.Automation.WildcardPattern]::Escape($x.Name))"
                + " -ComponentID ms_tcpip6 -ErrorAction Stop }; "
                + "Write-Output ($x.Name+': " + done + "') }"
                + "catch{ $fail+=($x.Name+': '+$_.Exception.Message) } }; "
                + "try{ $a=@(Get-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6 -ErrorAction Stop) }"
                + "catch{ Write-Output ('回读网卡 IPv6 绑定失败: '+$_.Exception.Message); exit 1 }; "
                + "foreach($x in $a){ Write-Output ('回读 '+$x.Name+' Enabled='+$x.Enabled); "
                + "if([string]$x.Enabled -ne '" + want + "'){ $fail+=($x.Name+': " + bad + "') } }; "
                + "if($fail.Count -gt 0){ Write-Output ('IPv6 绑定" + (enable ? "启用" : "禁用")
                + "失败: '+($fail -join '; ')); exit 1 }; exit 0\"";
        }

        // DNS 设置：逐网卡执行并收集失败（旧版 SilentlyContinue 全吞，
        // 一块网卡都没设上也报成功，只能靠探针事后发现）。还原恢复
        // 自动获取同理；Clear-DnsClientCache 失败不掩盖主结果。
        static string DnsCmd(string servers)
        {
            string set = servers == null
                ? "Set-DnsClientServerAddress -InterfaceIndex $x.InterfaceIndex -ResetServerAddresses -ErrorAction Stop"
                : "Set-DnsClientServerAddress -InterfaceIndex $x.InterfaceIndex -ServerAddresses (" + servers + ") -ErrorAction Stop";
            // 设置方向逐网卡回读 ServerAddresses（探针只看活动网卡
            // 注册表，口径不一致时命令自身先如实报错）；恢复自动
            // 方向回读区分不了 DHCP 下发值，靠探针 NameServer 判定。
            string verify = servers == null ? ""
                : "$got=@((Get-DnsClientServerAddress -InterfaceIndex $x.InterfaceIndex -AddressFamily IPv4 -ErrorAction Stop).ServerAddresses); "
                  + "foreach($w in @(" + servers + ")){ if($got -notcontains $w){ throw ('回读 DNS=' + ($got -join ',') + '，缺 ' + $w) } }; ";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + "$fail=@(); $up=@(Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object {$_.Status -eq 'Up'} | ForEach-Object {$_.InterfaceIndex}); $list=@(Get-DnsClient | Where-Object {$_.InterfaceAlias -notmatch 'Loopback' -and $up -contains $_.InterfaceIndex}); "
                + "if($list.Count -eq 0){ Write-Output '未找到已连接的可设置 DNS 的网卡'; exit 1 }; "
                + "foreach($x in $list){ try{ " + set + "; " + verify + "Write-Output ($x.InterfaceAlias+': DNS 已设置并回读确认') }"
                + "catch{ $fail+=($x.InterfaceAlias+': '+$_.Exception.Message) } }; "
                + "try{ Clear-DnsClientCache -ErrorAction Stop }catch{ Write-Output ('清 DNS 缓存失败: '+$_.Exception.Message) }; "
                + "if($fail.Count -gt 0){ Write-Output ('DNS 设置失败: '+($fail -join '; ')); exit 1 }; exit 0\"";
        }

        // Nagle：逐网卡接口写/删值并收集失败；还原删不存在的值不算
        // 失败（先查存在再删），权限等真失败 exit 1。
        static string NagleCmd(bool disable)
        {
            string body = disable
                ? "New-ItemProperty -Path $x.PsPath -Name TcpAckFrequency -Value 1 -PropertyType DWord -Force -ErrorAction Stop | Out-Null; "
                  + "New-ItemProperty -Path $x.PsPath -Name TCPNoDelay -Value 1 -PropertyType DWord -Force -ErrorAction Stop | Out-Null; "
                  + "$v=Get-ItemProperty -Path $x.PsPath -ErrorAction Stop; "
                  + "if($v.TcpAckFrequency -ne 1 -or $v.TCPNoDelay -ne 1){ throw ('回读 TcpAckFrequency='+$v.TcpAckFrequency+' TCPNoDelay='+$v.TCPNoDelay+'，应为 1/1') }"
                : "foreach($n in @('TcpAckFrequency','TCPNoDelay')){ "
                  + "if(Get-ItemProperty -Path $x.PsPath -Name $n -ErrorAction SilentlyContinue){ "
                  + "Remove-ItemProperty -Path $x.PsPath -Name $n -ErrorAction Stop }; "
                  + "if(Get-ItemProperty -Path $x.PsPath -Name $n -ErrorAction SilentlyContinue){ throw ('回读 '+$n+' 仍存在') } }";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + "$fail=@(); $list=@(Get-ChildItem 'HKLM:\\\\SYSTEM\\\\CurrentControlSet\\\\Services\\\\Tcpip\\\\Parameters\\\\Interfaces'); "
                + "if($list.Count -eq 0){ Write-Output '未找到网卡接口注册表项'; exit 1 }; "
                + "foreach($x in $list){ try{ " + body + " }"
                + "catch{ $fail+=($x.PSChildName+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('Nagle 设置失败: '+($fail -join '; ')); exit 1 }; exit 0\"";
        }

        // NetBIOS：SetTcpipNetbios 返回码非 0 即失败（旧版 Out-Null
        // 丢弃返回值，失败也报成功）。0/1 均算成功（1=需重启）。
        static string NetbiosCmd(int mode)
        {
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + "$fail=@(); $list=@(Get-CimInstance Win32_NetworkAdapterConfiguration | Where-Object {$_.IPEnabled}); "
                + "if($list.Count -eq 0){ Write-Output '未找到已启用 IP 的网卡'; exit 1 }; "
                + "foreach($x in $list){ try{ $r=$x.SetTcpipNetbios(" + mode + "); "
                + "if($r.ReturnValue -ne 0 -and $r.ReturnValue -ne 1){ $fail+=($x.Description+': 返回码 '+$r.ReturnValue) } }"
                + "catch{ $fail+=($x.Description+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('NetBIOS 设置失败: '+($fail -join '; ')); exit 1 }; exit 0\"";
        }


        // 长路径文件枚举/删除（PS 版）：更新下载缓存等深层目录
        // >260 时 Get-ChildItem/Remove-Item 逐个失败且
        // SilentlyContinue 吞掉残留计数。改 [IO.Directory] +
        // \\?\ 前缀逐目录枚举（不跟随 junction），[IO.File]
        // 长路径删除；枚举错误计数到 $global:enumErr 并留首例，
        // 调用方聚合报告，不逐文件刷日志。
        static string PsLongHelper()
        {
            return "$global:enumErr=0; $global:enumFirst=''; "
                + "function StripLong($f){ if($f.StartsWith('\\\\?\\')){ return $f.Substring(4) }; return $f }; "
                + "function LongFiles($p){ $files=New-Object Collections.ArrayList; $filter='*'; $root=$p; "
                + "if($p -match '^(.*)\\\\([^\\\\]*\\*[^\\\\]*)$'){ $root=$Matches[1]; $filter=$Matches[2] }; "
                + "if(-not [IO.Directory]::Exists('\\\\?\\'+$root)){ "
                + "if([IO.File]::Exists('\\\\?\\'+$p)){ return @($p) }; return @() }; "
                + "$stack=New-Object Collections.Stack; $stack.Push($root); "
                + "while($stack.Count -gt 0){ $d=[string]$stack.Pop(); "
                + "try{ foreach($f in [IO.Directory]::GetFiles('\\\\?\\'+$d,$filter)){ [void]$files.Add((StripLong $f)) } } "
                + "catch{ $global:enumErr++; if(-not $global:enumFirst){ $global:enumFirst=$_.Exception.Message } }; "
                + "try{ foreach($sub in [IO.Directory]::GetDirectories('\\\\?\\'+$d)){ "
                + "$a=[IO.File]::GetAttributes($sub); "
                + "if(($a -band [IO.FileAttributes]::ReparsePoint) -eq 0){ $stack.Push((StripLong $sub)) } } } "
                + "catch{ $global:enumErr++; if(-not $global:enumFirst){ $global:enumFirst=$_.Exception.Message } } }; "
                + "return $files.ToArray() }; "
                + "function LongDel($f){ try{ [IO.File]::SetAttributes('\\\\?\\'+$f,[IO.FileAttributes]::Normal) }catch{}; "
                + "[IO.File]::Delete('\\\\?\\'+$f); "
                + "if([IO.File]::Exists('\\\\?\\'+$f)){ throw '删除后仍存在' } }; ";
        }

        // 服务链（停服务→清文件/改目录→恢复服务）：先快照命名服务
        // 及正在运行的依赖服务（启动类型含延迟自动 + 运行状态），
        // 停时先停依赖、恢复时按原状态恢复（原停止的保持停止、原
        // 运行的启回，依赖服务一并启回），不再无条件全启动。
        // 停不掉则跳过删除/重命名（文件仍被占用），直接恢复快照。
        // 删除逐项收集失败并残留回读，残留即失败，不恒成功。
        // stopServices/startServices 逗号分隔服务名；deletePaths 为
        // PS 数组字面量（如 @('C:\a\*')，null=不删）；renamePairs 为
        // PS 代码片段（null=无，可用 $fail 收集失败）。
        static string SvcChainCmd(string stopServices, string deletePaths,
            string renameCode, string startServices)
        {
            string ps = "$fail=@(); $snap=@{}; $deps=@(); "
                + "function SnapSvc($n){ if($global:snap.ContainsKey($n)){return}; "
                + "try{ $s=Get-Service -Name $n -ErrorAction Stop } "
                + "catch{ $global:fail+=('快照服务 '+$n+': '+$_.Exception.Message); "
                + "$global:snap[$n]=@('Missing','',''); return }; "
                + "try{ if($s.Status -eq 'StartPending'){ $s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)) } "
                + "elseif($s.Status -eq 'StopPending'){ $s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) }; $s.Refresh() } "
                + "catch{ $global:fail+=('等服务 '+$n+' 终态: '+$_.Exception.Message) }; "
                + "$rk='HKLM:\\SYSTEM\\CurrentControlSet\\Services\\'+$n; "
                + "$sv=(Get-ItemProperty -LiteralPath $rk -Name Start -ErrorAction SilentlyContinue).Start; "
                + "$dv=(Get-ItemProperty -LiteralPath $rk -Name DelayedAutoStart -ErrorAction SilentlyContinue).DelayedAutoStart; "
                + "$global:snap[$n]=@($s.Status.ToString(),[string]$sv,[string]$dv); "
                + "foreach($d in $s.DependentServices){ "
                + "if($d.Status -eq 'Running' -or $d.Status -eq 'StartPending'){ "
                + "if($global:deps -notcontains $d.Name){ $global:deps+=$d.Name }; "
                + "SnapSvc $d.Name } } }; "
                + "foreach($n in @(" + QuoteList(stopServices) + ")){ SnapSvc $n }; "
                + "foreach($n in @(" + QuoteList(startServices) + ")){ SnapSvc $n }; "
                + "$stopOrder=@(); for($i=$deps.Count-1;$i -ge 0;$i--){ $stopOrder+=$deps[$i] }; "
                + "foreach($n in @(" + QuoteList(stopServices) + ")){ if($stopOrder -notcontains $n){ $stopOrder+=$n } }; "
                + "$failBefore=$fail.Count; "
                + "foreach($n in $stopOrder){ if($snap[$n][0] -eq 'Running'){ "
                + "try{ Stop-Service -Name $n -Force -ErrorAction Stop; "
                + "$s=Get-Service -Name $n -ErrorAction Stop; "
                + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                + "if($s.Status -ne 'Stopped'){ $fail+=($n+' 回读未停止: '+$s.Status) } } "
                + "catch{ $fail+=('停 '+$n+': '+$_.Exception.Message) } } }; "
                + "if($fail.Count -eq $failBefore){ ";
            if (deletePaths != null)
                ps += PsLongHelper()
                    + "foreach($p in " + deletePaths + "){ "
                    + "$before=@(LongFiles $p); $delFail=0; $delFirst=''; "
                    + "foreach($f in $before){ try{ LongDel $f } "
                    + "catch{ $delFail++; if(-not $delFirst){ $delFirst=($f+': '+$_.Exception.Message) } } }; "
                    + "$after=@(LongFiles $p); "
                    + "Write-Output ($p+' 清理前 '+$before.Count+' 个文件，残留 '+$after.Count+' 个'); "
                    + "if($delFail -gt 0){ $fail+=($p+' 删除失败 '+$delFail+' 个，例：'+$delFirst) }; "
                    + "if($after.Count -gt 0){ $fail+=($p+' 残留 '+$after.Count+' 个文件（可能被占用）') } }; "
                    + "if($enumErr -gt 0){ $fail+=('枚举无法读取 '+$enumErr+' 处，例：'+$enumFirst) }; ";
            if (renameCode != null) ps += renameCode + " ";
            ps += "} else { Write-Output '服务未全部停下，跳过删除/重命名，直接恢复快照' }; "
                + "$restoreOrder=@(); foreach($n in @(" + QuoteList(startServices) + ")){ if($restoreOrder -notcontains $n){ $restoreOrder+=$n } }; "
                + "foreach($n in @(" + QuoteList(stopServices) + ")){ if($restoreOrder -notcontains $n){ $restoreOrder+=$n } }; "
                + "foreach($n in $deps){ if($restoreOrder -notcontains $n){ $restoreOrder+=$n } }; "
                + "foreach($n in $restoreOrder){ $orig=$snap[$n]; if($orig[0] -eq 'Missing'){continue}; "
                + "$mode=switch($orig[1]){ '2'{if($orig[2] -eq '1'){'delayed-auto'}else{'auto'}} "
                + "'3'{'demand'} '4'{'disabled'} '0'{'boot'} '1'{'system'} default{$null} }; "
                + "if($mode){ & sc.exe config $n start= $mode | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=($n+' 恢复启动类型退出码 '+$LASTEXITCODE) } }; "
                + "try{ $s=Get-Service -Name $n -ErrorAction Stop; $s.Refresh(); "
                + "if($orig[0] -eq 'Running' -and $s.Status -ne 'Running'){ Start-Service -Name $n -ErrorAction Stop }; "
                + "if($orig[0] -eq 'Stopped' -and $s.Status -ne 'Stopped'){ Stop-Service -Name $n -Force -ErrorAction Stop }; "
                + "if($orig[0] -eq 'Running' -or $orig[0] -eq 'Stopped'){ "
                + "$s.WaitForStatus($orig[0],[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                + "Write-Output ($n+' 状态='+$s.Status+'（原 '+$orig[0]+'）'); "
                + "if($s.Status -ne $orig[0]){ $fail+=($n+' 回读状态 '+$s.Status+' 应为原状态 '+$orig[0]) } } } "
                + "catch{ $fail+=('恢复 '+$n+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }

        // 文件清理：长路径逐文件删除，失败聚合计数+首例，删后残留
        // 回读，仍有残留文件即 exit 1。旧版 del >nul 2>&1 & exit /b 0
        // 恒成功，一个没删掉也报清理完成。targets 为 PS 数组字面量，
        // 元素是路径/通配表达式（如 @($env:TEMP+'\*')）。
        static string CleanCmd(string targets)
        {
            // $env:TEMP/$env:LocalAppData 在跨账户提权时是提权账户的：
            // 换成桌面用户的 $wtTemp/$wtLocal 再执行。
            targets = targets.Replace("$env:LocalAppData", "$wtLocal")
                             .Replace("$env:TEMP", "$wtTemp");
            string ps = "$fail=@(); $failCount=0; $deleted=0; "
                + PsDesktopProfile() + PsLongHelper()
                + "foreach($p in " + targets + "){ "
                + "$before=@(LongFiles $p); $delFail=0; $delFirst=''; "
                + "foreach($f in $before){ try{ LongDel $f; $deleted++ } "
                + "catch{ $delFail++; if(-not $delFirst){ $delFirst=($f+': '+$_.Exception.Message) } } }; "
                + "$after=@(LongFiles $p); "
                + "Write-Output ($p+' 清理前 '+$before.Count+' 个文件，残留 '+$after.Count+' 个'); "
                + "if($delFail -gt 0){ $failCount+=$delFail; $fail+=($p+' 删除失败 '+$delFail+' 个，例：'+$delFirst) }; "
                + "if($after.Count -gt 0){ $failCount++; $fail+=($p+' 残留 '+$after.Count+' 个文件（可能被占用，请关闭相关程序后重试）') } }; "
                + "if($enumErr -gt 0){ $failCount+=$enumErr; $fail+=('枚举无法读取 '+$enumErr+' 处，例：'+$enumFirst) }; "
                + "Write-Output ('共删除 '+$deleted+' 个文件'); "
                + "if($failCount -gt 0){ Write-Output ('清理未完全成功，失败/残留 '+$failCount+' 处（聚合，例见下）:'); "
                + "$fail | ForEach-Object { Write-Output $_ }; exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }
        static string QuoteList(string csv)
        {
            if (string.IsNullOrEmpty(csv)) return "";
            string[] parts = csv.Split(',');
            for (int i = 0; i < parts.Length; i++)
                parts[i] = "'" + parts[i].Trim().Replace("'", "''") + "'";
            return string.Join(",", parts);
        }

        // 服务启/停并等终态回读：sc start/stop 返回时可能还在
        // pending，只看退出码会假成功。mode: start/stop/config-demand。
        static string SvcWaitCmd(string svc, string mode)
        {
            string body;
            if (mode == "start")
                body = "try{ $s=Get-Service -Name '" + svc + "' -ErrorAction Stop; "
                    + "if($s.Status -ne 'Running'){ Start-Service -Name '" + svc + "' -ErrorAction Stop }; "
                    + "$s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Running'){ Write-Output ('" + svc + " 回读未运行'); exit 1 }; exit 0 } "
                    + "catch{ Write-Output ('启 " + svc + " 失败: '+$_.Exception.Message); exit 1 }";
            else if (mode == "stop")
                body = "try{ $s=Get-Service -Name '" + svc + "' -ErrorAction Stop; "
                    + "if($s.Status -ne 'Stopped'){ Stop-Service -Name '" + svc + "' -Force -ErrorAction Stop }; "
                    + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Stopped'){ Write-Output ('" + svc + " 回读未停止'); exit 1 }; exit 0 } "
                    + "catch{ Write-Output ('停 " + svc + " 失败: '+$_.Exception.Message); exit 1 }";
            else
                body = "& sc.exe config " + svc + " start= demand | Out-Null; "
                    + "if($LASTEXITCODE -ne 0){ Write-Output ('" + svc + " 改手动退出码 '+$LASTEXITCODE); exit 1 }; "
                    + "$v=(Get-ItemProperty -LiteralPath 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\" + svc
                    + "' -Name Start -ErrorAction SilentlyContinue).Start; "
                    + "if($v -ne 3){ Write-Output ('" + svc + " Start 回读='+$v+' 应为 3'); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + body + "\"";
        }

        // 家庭组：服务缺失不算已禁用（逐项记失败），改启动类型后
        // 停服务等终态并回读 Start+状态。还原改手动并回读 Start=3。
        static string HomegroupCmd(bool disable)
        {
            string names = disable
                ? "'HomeGroupListener','HomeGroupProvider'"
                : "'HomeGroupProvider','HomeGroupListener'";
            string mode = disable ? "disabled" : "demand";
            string wantStart = disable ? "4" : "3";
            string ps = "$fail=@(); foreach($n in @(" + names + ")){ "
                + "$s=Get-Service -Name $n -ErrorAction SilentlyContinue; "
                + "if(-not $s){ $fail+=($n+' 服务不存在，无法确认已" + (disable ? "禁用" : "恢复")
                + "（缺失不算已禁用）'); continue }; "
                + "& sc.exe config $n start= " + mode + " | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=($n+' 改启动类型退出码 '+$LASTEXITCODE) }; ";
            if (disable)
                ps += "try{ $s.Refresh(); if($s.Status -ne 'Stopped'){ "
                    + "Stop-Service -Name $n -Force -ErrorAction Stop; "
                    + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) } } "
                    + "catch{ $fail+=('停 '+$n+': '+$_.Exception.Message) }; ";
            ps += "$v=(Get-ItemProperty -LiteralPath ('HKLM:\\SYSTEM\\CurrentControlSet\\Services\\'+$n) "
                + "-Name Start -ErrorAction SilentlyContinue).Start; "
                + "if($v -ne " + wantStart + "){ $fail+=($n+' Start 回读='+$v+' 应为 " + wantStart + "') }; ";
            if (disable)
                ps += "$s.Refresh(); if($s.Status -ne 'Stopped'){ $fail+=($n+' 回读未停止: '+$s.Status) }; ";
            ps += "}; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }

        // 服务启动类型经 SCM 改（sc config），不直写 Services\<svc>\Start：
        // DPS/WdiServiceHost/WdiSystemHost 等诊断服务键 ACL 受保护，
        // 管理员直写注册表被拒（xi 2026-12-31 日志失败回滚），
        // sc config 走服务控制管理器可改。改后回读 Start，并按需
        // 停/启等终态回读，任一失败 exit 1 如实报告。
        // startType: 2 auto / 3 demand / 4 disabled；action: start/stop/none。
        static string SvcOptCmd(string svc, int startType, string action)
        {
            string mode = startType == 2 ? "auto" : (startType == 4 ? "disabled" : "demand");
            string ps = "$fail=@(); "
                + "$s=Get-Service -Name '" + svc + "' -ErrorAction SilentlyContinue; "
                + "if(-not $s){ Write-Output ('" + svc + " 服务不存在，无法确认'); exit 1 }; "
                + "& sc.exe config " + svc + " start= " + mode + " | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=('" + svc + " 改启动类型退出码 '+$LASTEXITCODE) }; "
                + "$v=(Get-ItemProperty -LiteralPath 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\" + svc
                + "' -Name Start -ErrorAction SilentlyContinue).Start; "
                + "if($v -ne " + startType + "){ $fail+=('" + svc + " Start 回读='+$v+' 应为 " + startType + "') }; ";
            if (action == "stop")
                ps += "try{ $s.Refresh(); if($s.Status -ne 'Stopped'){ "
                    + "Stop-Service -Name '" + svc + "' -Force -ErrorAction Stop; "
                    + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) }; $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Stopped'){ $fail+=('" + svc + " 回读未停止: '+$s.Status) } } "
                    + "catch{ $fail+=('停 " + svc + ": '+$_.Exception.Message) }; ";
            else if (action == "start")
                ps += "try{ $s.Refresh(); if($s.Status -ne 'Running'){ "
                    + "Start-Service -Name '" + svc + "' -ErrorAction Stop; "
                    + "$s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)) }; $s.Refresh(); "
                    + "Write-Output ('" + svc + " 状态='+$s.Status); "
                    + "if($s.Status -ne 'Running'){ $fail+=('" + svc + " 回读未运行: '+$s.Status) } } "
                    + "catch{ $fail+=('启 " + svc + ": '+$_.Exception.Message) }; ";
            ps += "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }

        // 疑难解答三服务一并禁用/还原：逐个 sc config + 回读 Start，
        // 禁用时逐个停等终态，还原时 DPS 改自动并启动、Wdi 两项
        // 改手动。旧版直写三键 Start 全被 ACL 拒绝且回滚也失败。
        static string TroubleshootSvcCmd(bool disable)
        {
            string specs = disable
                ? "'DPS|disabled|4','WdiServiceHost|disabled|4','WdiSystemHost|disabled|4'"
                : "'DPS|auto|2','WdiServiceHost|demand|3','WdiSystemHost|demand|3'";
            string ps = "$fail=@(); foreach($spec in @(" + specs + ")){ "
                + "$a=$spec.Split('|'); $n=$a[0]; "
                + "$s=Get-Service -Name $n -ErrorAction SilentlyContinue; "
                + "if(-not $s){ $fail+=($n+' 服务不存在，无法确认'); continue }; "
                + "& sc.exe config $n start= $a[1] | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=($n+' 改启动类型退出码 '+$LASTEXITCODE) }; "
                + "$v=(Get-ItemProperty -LiteralPath ('HKLM:\\SYSTEM\\CurrentControlSet\\Services\\'+$n) "
                + "-Name Start -ErrorAction SilentlyContinue).Start; "
                + "if([string]$v -ne $a[2]){ $fail+=($n+' Start 回读='+$v+' 应为 '+$a[2]) } }; ";
            if (disable)
                ps += "foreach($n in @('WdiSystemHost','WdiServiceHost','DPS')){ "
                    + "try{ $s=Get-Service -Name $n -ErrorAction Stop; $s.Refresh(); "
                    + "if($s.Status -ne 'Stopped'){ Stop-Service -Name $n -Force -ErrorAction Stop; "
                    + "$s.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30)) }; $s.Refresh(); "
                    + "Write-Output ($n+' 状态='+$s.Status); "
                    + "if($s.Status -ne 'Stopped'){ $fail+=($n+' 回读未停止: '+$s.Status) } } "
                    + "catch{ $fail+=('停 '+$n+': '+$_.Exception.Message) } }; ";
            else
                ps += "try{ $s=Get-Service -Name 'DPS' -ErrorAction Stop; $s.Refresh(); "
                    + "if($s.Status -ne 'Running'){ Start-Service -Name 'DPS' -ErrorAction Stop; "
                    + "$s.WaitForStatus('Running',[TimeSpan]::FromSeconds(30)) }; $s.Refresh(); "
                    + "Write-Output ('DPS 状态='+$s.Status); "
                    + "if($s.Status -ne 'Running'){ $fail+=('DPS 回读未运行: '+$s.Status) } } "
                    + "catch{ $fail+=('启 DPS: '+$_.Exception.Message) }; ";
            ps += "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }

        // 还原点命令与探针统一口径：Disable-ComputerRestore +
        // DisableSR=1 回读 + vssadmin 删除全部卷影副本 + 回读确认
        // 无卷影副本残留，逐项退出码/失败收集。
        static string RestorePointCmd()
        {
            string ps = "$fail=@(); "
                + "try{ Disable-ComputerRestore -Drive $env:SystemDrive -ErrorAction Stop } "
                + "catch{ $fail+=('关闭系统保护: '+$_.Exception.Message) }; "
                + "try{ Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\SystemRestore' -Name DisableSR -ErrorAction SilentlyContinue; $rk='HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore'; "
                + "if(-not (Test-Path $rk)){ New-Item -Path $rk -Force -ErrorAction Stop | Out-Null }; "
                + "New-ItemProperty -LiteralPath $rk -Name DisableSR -Value 1 -PropertyType DWord -Force -ErrorAction Stop | Out-Null; "
                + "$v=(Get-ItemProperty -LiteralPath $rk -Name DisableSR -ErrorAction Stop).DisableSR; "
                + "if($v -ne 1){ $fail+=('DisableSR 回读='+$v+' 应为 1') } } "
                + "catch{ $fail+=('写 DisableSR: '+$_.Exception.Message) }; "
                + "& vssadmin.exe delete shadows /all /quiet | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=('删除还原点 vssadmin 退出码 '+$LASTEXITCODE) }; "
                + "$list=& vssadmin.exe list shadows 2>&1 | Out-String; "
                + "if($LASTEXITCODE -ne 0){ $fail+=('卷影副本残留回读 vssadmin 退出码 '+$LASTEXITCODE) } "
                + "elseif($list -match 'Shadow Copy ID|卷影副本 ID'){ $fail+=('仍有卷影副本残留') } "
                + "else{ Write-Output '卷影副本已清空' }; "
                + "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0";
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"";
        }

        // service start type: 2 auto, 3 manual, 4 disabled
        static TuneItem SvcOpt(string id, string cat, string name, string desc, string svc,
            int optStart, int defStart, RiskLevel risk, string presets)
        {
            TuneItem t;
            if (optStart == defStart)
            {
                // Optimized==Default entry would always read 已优化 and the
                // stop command would never run. Command-only: stop now,
                // restore starts it again; start type stays at the default.
                t = I("服务优化", id, cat, name,
                    desc + "（默认已是该启动类型，本项立即停止服务；还原时重新启动。）",
                    risk, OsScope.All, EffectKind.Immediate, presets);
                t.Command = SvcWaitCmd(svc, "stop");
                t.CommandRestore = SvcWaitCmd(svc, "start");
                t.StateProbe = "svc_stop:" + svc;
                return t;
            }
            // 启动类型经 sc config 改，不直写 Services 键（受保护
            // 服务直写被拒）；命令内回读 Start+运行状态双确认。
            t = I("服务优化", id, cat, name, desc, risk, OsScope.All, EffectKind.Immediate, presets);
            t.Command = SvcOptCmd(svc, optStart, optStart == 2 ? "start" : "stop");
            t.StateProbe = "svc_opt:" + svc + ":" + optStart + ":" + defStart;
            // Restore must exist or the item counts as irreversible:
            // auto-default services restart, manual-default only get
            // start type re-asserted via sc config.
            t.CommandRestore = SvcOptCmd(svc, defStart, defStart == 2 ? "start" : "none");
            return t;
        }

        public static List<TuneItem> All()
        {
            List<TuneItem> L = new List<TuneItem>();
            RiskLevel SF = RiskLevel.Safe, OP = RiskLevel.Optional, CA = RiskLevel.Caution;
            OsScope A = OsScope.All, W10 = OsScope.Win10, W11 = OsScope.Win11;
            EffectKind IM = EffectKind.Immediate, EX = EffectKind.Explorer, LO = EffectKind.Logoff, RB = EffectKind.Reboot;
            string NET = "网络优化", PRI = "隐私控制", SEC = "安全管理", CLN = "垃圾清理", FIX = "系统修复", DISK = "磁盘优化";

            // ================= 服务优化 =================
            L.Add(SvcOpt("svc_sysmain", "性能相关", "禁用 SysMain（原 Superfetch）", "SSD 机器上收益小，常导致磁盘占用高。机械硬盘建议保留。与「延迟启动 Superfetch 服务」互斥，二选一。", "SysMain", 4, 2, OP, "gaming"));
            L.Add(SvcOpt("svc_diagtrack", "遥测诊断", "禁用诊断跟踪服务 DiagTrack", "向微软发送诊断/遥测数据的核心服务。", "DiagTrack", 4, 2, OP, "privacy"));
            L.Add(SvcOpt("svc_dmwappush", "遥测诊断", "禁用 WAP Push 消息路由", "遥测相关的推送路由服务，日常用不到。", "dmwappushservice", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_retaildemo", "无用服务", "禁用零售演示服务", "商场演示模式服务，家用机用不到。", "RetailDemo", 4, 3, SF, "conservative,gaming,privacy"));
            L.Add(SvcOpt("svc_fax", "无用服务", "禁用传真服务", "不用传真机可禁用。", "Fax", 4, 3, SF, "conservative,gaming"));
            L.Add(SvcOpt("svc_xblsave", "游戏相关", "禁用 Xbox 游戏存档服务", "不玩 Xbox/微软商店游戏可禁用。", "XblGameSave", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_xboxnet", "游戏相关", "禁用 Xbox 网络服务", "不玩 Xbox 联机游戏可禁用。", "XboxNetApiSvc", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_xblauth", "游戏相关", "禁用 Xbox 身份验证服务", "不登录 Xbox 应用可禁用，微软商店游戏可能受影响。", "XblAuthManager", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_mapsbroker", "无用服务", "禁用下载地图管理器", "不用离线地图可禁用。", "MapsBroker", 4, 2, OP, "gaming,privacy"));
            L.Add(SvcOpt("svc_lfsvc", "定位相关", "禁用地理位置服务", "关闭系统定位服务，天气/地图等定位功能失效。", "lfsvc", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_remote_registry", "远程相关", "禁用远程注册表服务", "禁止远程修改本机注册表，更安全。", "RemoteRegistry", 4, 3, SF, "conservative,privacy"));
            L.Add(SvcOpt("svc_ajrouter", "无用服务", "禁用 AllJoyn 路由服务", "物联网设备发现协议，日常用不到。", "AJRouter", 4, 3, SF, "conservative,gaming"));
            L.Add(SvcOpt("svc_wallet", "无用服务", "禁用 Wallet 钱包服务", "不用微软钱包/NFC 支付可禁用。", "WalletService", 4, 3, SF, "conservative"));
            L.Add(SvcOpt("svc_phone", "无用服务", "禁用电话服务 PhoneSvc", "台式机/无 SIM 笔记本用不到。", "PhoneSvc", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_icssvc", "无用服务", "禁用移动热点服务", "不用电脑开热点可禁用。", "icssvc", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_wmpnetwork", "媒体相关", "禁用媒体播放器网络共享服务", "不用 Windows Media Player 共享媒体可禁用。", "WMPNetworkSvc", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_wersvc", "遥测诊断", "禁用错误报告服务", "程序崩溃不再向微软发送报告。", "WerSvc", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_pcasvc", "无用服务", "禁用程序兼容性助手", "不再弹出兼容性提示，老程序兼容检测失效。", "PcaSvc", 4, 2, OP, "gaming"));
            L.Add(SvcOpt("svc_trkwks", "无用服务", "禁用分布式链接跟踪客户端", "维护 NTFS 快捷方式链接，日常可禁用。", "TrkWks", 4, 2, OP, "gaming"));
            L.Add(SvcOpt("svc_remoteaccess", "远程相关", "禁用路由和远程访问服务", "不用 VPN 服务器/路由功能可禁用。", "RemoteAccess", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_printnotify", "打印相关", "禁用打印机通知服务", "不用打印机可禁用，打印相关弹窗消失。", "PrintNotify", 4, 3, OP, ""));
            L.Add(SvcOpt("svc_spooler_off", "打印相关", "禁用打印后台处理服务", "完全不用打印机/虚拟打印机时禁用，省资源。需要打印时勿关。", "Spooler", 4, 2, CA, ""));
            L.Add(SvcOpt("svc_wsearch_manual", "性能相关", "Windows Search 改为手动", "文件索引改为按需启动，减少后台磁盘占用，搜索变慢；隐私和安全性>搜索页索引状态显示未运行、可能显示组织管理提示（组织清理不会恢复服务，还原此项恢复自动后消失）。与磁盘优化「关闭磁盘索引服务」（禁用）互斥，二选一。", "WSearch", 3, 2, OP, "gaming"));
            L.Add(SvcOpt("svc_bits_manual", "更新相关", "立即停止 BITS 后台传输", "更新下载按需启动，减少后台占用。", "BITS", 3, 3, OP, ""));
            L.Add(SvcOpt("svc_dosvc_manual", "更新相关", "传递优化服务改为手动", "减少更新分发占用的带宽与后台活动。", "DoSvc", 3, 2, OP, "gaming"));
            L.Add(SvcOpt("svc_wuauserv_manual", "更新相关", "立即停止 Windows Update 服务", "更新不再自动后台运行，需手动检查更新。注意及时打补丁。", "wuauserv", 3, 3, CA, ""));
            L.Add(SvcOpt("svc_usosvc_manual", "更新相关", "更新 Orchestrator 改为手动", "减少更新调度后台活动，与上一项配合。", "UsoSvc", 3, 2, CA, ""));
            L.Add(SvcOpt("svc_dps_manual", "遥测诊断", "诊断策略服务改为手动", "减少诊断后台活动，疑难解答按需启动。", "DPS", 3, 2, OP, "privacy"));
            L.Add(SvcOpt("svc_wdi_manual", "遥测诊断", "立即停止诊断系统主机", "与诊断策略服务配合，减少后台诊断。", "WdiServiceHost", 3, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_ssh_agent_manual", "远程相关", "立即停止 OpenSSH 代理", "不用 SSH 密钥代理时按需启动。", "ssh-agent", 3, 3, OP, ""));
            L.Add(SvcOpt("svc_sensor", "定位相关", "禁用传感器服务", "台式机无传感器可禁用。", "SensorService", 4, 3, OP, "privacy"));
            L.Add(SvcOpt("svc_touch_keyboard_manual", "无用服务", "立即停止触摸键盘服务", "不用触摸键盘/手写时按需启动。", "TabletInputService", 3, 3, OP, ""));
            L.Add(SvcOpt("svc_bitlocker_off", "加密相关", "禁用 BitLocker 服务", "禁用 BitLocker 驱动器加密服务 BDESVC，不再自动加密。已加密的盘需另行解密。", "BDESVC", 4, 3, OP, "gaming"));

            // ================= 网络优化 =================
            L.Add(I(NET, "net_throttling", "延迟优化", "关闭网络限流（NetworkThrottlingIndex）", "解除多媒体网络限流，降低游戏/直播延迟。", OP, A, RB, "gaming",
                D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", -1, null)));
            L.Add(I(NET, "net_responsiveness", "延迟优化", "系统响应度调为游戏模式", "SystemResponsiveness 设 0，前台程序获得更多 CPU。", OP, A, RB, "gaming",
                D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 0, 20)));
            L.Add(Cmd(I(NET, "net_nagle", "延迟优化", "禁用 Nagle 算法（降低小包延迟）", "所有网卡设置 TcpAckFrequency/TCPNoDelay，游戏与远程桌面更跟手。", CA, A, RB, "gaming"),
                NagleCmd(true), NagleCmd(false)));
            L.Add(Probe(Cmd(I(NET, "net_qos", "带宽优化", "QoS 保留带宽设为 0", "逐网卡把 QoS 可保留带宽上限设为 0（普通配置键，并删除旧策略残留），新装网卡需重新执行。还原时删除逐网卡值恢复默认。", OP, A, RB, "gaming,download"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\Psched' -Name NonBestEffortLimit -ErrorAction SilentlyContinue; $a=@(Get-NetAdapter); if($a.Count -eq 0){ Write-Output '未找到网卡'; exit 1 }; foreach($x in $a){ $k='HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Psched\\Parameters\\Adapters\\'+$x.InterfaceGuid; if(-not (Test-Path -LiteralPath $k)){ New-Item -Path $k -Force | Out-Null }; Set-ItemProperty -LiteralPath $k -Name NonBestEffortLimit -Value 0 -Type DWord; $v=(Get-ItemProperty -LiteralPath $k -Name NonBestEffortLimit).NonBestEffortLimit; Write-Output ($x.Name+' NonBestEffortLimit='+$v); if($v -ne 0){ exit 1 } }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; foreach($x in @(Get-NetAdapter)){ Remove-ItemProperty -LiteralPath ('HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Psched\\Parameters\\Adapters\\'+$x.InterfaceGuid) -Name NonBestEffortLimit -ErrorAction SilentlyContinue }; Write-Output '已删除逐网卡 QoS 保留带宽值，恢复系统默认'; exit 0\""), "qos_off"));
            L.Add(I(NET, "net_dns_cache_ttl", "DNS 优化", "增大 DNS 缓存时间", "DNS 缓存上限提高到 1 天，减少重复解析。", OP, A, RB, "download",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters", "MaxCacheTtl", 86400, null),
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters", "MaxNegativeCacheTtl", 0, null)));
            L.Add(Cmd(I(NET, "net_autotuning", "带宽优化", "TCP 自动调优设为 normal", "先在网络状态里看当前 autotuninglevel，已是 normal 不用改。确保接收窗口自动调优开启，宽带跑满。确保型：还原时不恢复原值。", SF, A, IM, "conservative,gaming,broadband,download"),
                "netsh.exe interface tcp set global autotuninglevel=normal",
                "netsh.exe interface tcp set global autotuninglevel=normal"));
            L.Add(Cmd(I(NET, "net_ecn", "带宽优化", "启用 ECN 显式拥塞通知", "先看网络状态当前 ecncapability。支持的网络下减少丢包重传。个别老路由可能异常。", OP, A, IM, "broadband,download"),
                "netsh.exe interface tcp set global ecncapability=enabled",
                "netsh.exe interface tcp set global ecncapability=default"));
            L.Add(Cmd(I(NET, "net_rss", "带宽优化", "启用接收端缩放 RSS", "多核分担网卡中断，高速下载更稳。确保型：还原时不关闭 RSS。", SF, A, IM, "gaming,broadband,download"),
                "netsh.exe interface tcp set global rss=enabled",
                "netsh.exe interface tcp set global rss=enabled"));
            L.Add(Cmd(I(NET, "net_rsc_off", "延迟优化", "关闭接收段合并 RSC", "关闭 RSC 可降低部分网卡延迟与兼容问题。", OP, A, IM, "gaming"),
                "netsh.exe interface tcp set global rsc=disabled",
                "netsh.exe interface tcp set global rsc=enabled"));
            L.Add(Probe(Cmd(I(NET, "net_llmnr_off", "安全相关", "拦截 LLMNR 名称解析流量", "防火墙拦截 UDP 5355 进出流量，防 LLMNR 投毒（普通防火墙规则，并删除旧策略残留）。协议本身未关、流量被拦。还原时删除规则。", OP, A, RB, "privacy"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\DNSClient' -Name EnableMulticast -ErrorAction SilentlyContinue; if(-not (Get-NetFirewallRule -DisplayName 'WinTune Block LLMNR In' -ErrorAction SilentlyContinue)){ New-NetFirewallRule -DisplayName 'WinTune Block LLMNR In' -Direction Inbound -Protocol UDP -LocalPort 5355 -Action Block | Out-Null }; if(-not (Get-NetFirewallRule -DisplayName 'WinTune Block LLMNR Out' -ErrorAction SilentlyContinue)){ New-NetFirewallRule -DisplayName 'WinTune Block LLMNR Out' -Direction Outbound -Protocol UDP -RemotePort 5355 -Action Block | Out-Null }; Enable-NetFirewallRule -DisplayName 'WinTune Block LLMNR*'; $r=@(Get-NetFirewallRule -DisplayName 'WinTune Block LLMNR*' | Where-Object {$_.Enabled -eq 'True'}); Write-Output ('LLMNR 防火墙拦截规则已启用 '+$r.Count+' 条'); if($r.Count -lt 2){ exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-NetFirewallRule -DisplayName 'WinTune Block LLMNR*' -ErrorAction SilentlyContinue; Write-Output '已删除 LLMNR 防火墙拦截规则'; exit 0\""), "llmnr_fw"));
            L.Add(Cmd(I(NET, "net_netbios_off", "安全相关", "禁用 NetBIOS over TCP/IP", "关闭老旧 NetBIOS，局域网共享走 SMB 直连不受影响。", OP, A, RB, "privacy"),
                NetbiosCmd(2), NetbiosCmd(0)));
            // 注册表 DisabledComponents 与网卡 IPv6 绑定同步：只写注册表
            // 时网卡属性里 IPv6 仍勾着、状态也测不准；还原删值（系统
            // 默认不存在）并重新勾选全部网卡 IPv6 绑定，重启后完全生效。
            L.Add(Probe(Cmd(I(NET, "net_ipv6_off", "协议相关", "禁用 IPv6", "网络无 IPv6 或 IPv6 导致卡顿时禁用：写 DisabledComponents=255 并取消全部网卡 IPv6 绑定。还原删该值并重新勾选网卡 IPv6；若当前是 255 需重启后再点一次还原绑定才持久。部分应用/游戏可能需要 IPv6，重启后完全生效。状态按注册表+网卡绑定双回读判定，只改一半显示自定义。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 255, null)),
                Ipv6BindingCmd(false), Ipv6BindingCmd(true)), "net_ipv6_off"));
            L.Add(I(NET, "net_delivery_opt_off", "带宽优化", "关闭传递优化（更新 P2P 分发）", "Windows 更新不再向其它电脑上传分发，省上行带宽。写普通配置键并删除策略键，避免设置里出现「由你的组织管理」。", OP, A, IM, "conservative,gaming,privacy,broadband,download",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Config", "DODownloadMode", 0, null),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode")));
            L.Add(I(NET, "net_no_metered", "带宽优化", "关闭按流量计费连接", "以太网/Wi-Fi 默认不按流量计费，更新和应用下载不被限流。还原时删除显式值恢复系统默认。", OP, A, IM, "conservative,broadband,download",
                D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList\DefaultMediaCost", "Ethernet", 1, null),
                D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList\DefaultMediaCost", "WiFi", 1, null)));
            L.Add(CmdT(I(NET, "net_rdc_off", "带宽优化", "关闭远程差分压缩", "关闭 RDC 功能，减少文件复制时的 CPU 占用。", OP, A, RB, "gaming"),
                "dism.exe /online /disable-feature /featurename:MSRDC-Infrastructure /norestart",
                "dism.exe /online /enable-feature /featurename:MSRDC-Infrastructure /all /norestart", 1800));
            // 24H2+ 默认即要求签名（值不存在也算开启），探针按版本判定；
            // 还原时删除显式值恢复系统默认，而不是写 0 把签名关到
            // 默认以下。与共享修复「允许不安全来宾登录」互斥（二选一）。
            L.Add(Probe(I(NET, "net_smb_signing", "安全相关", "启用 SMB 客户端签名", "要求 SMB 签名防中间人，个别老 NAS/无密码来宾共享可能连不上。Win11 24H2 起系统默认已要求签名，本项用于修复被关闭的值；还原时删除显式值、恢复系统默认。与共享修复「允许不安全来宾登录」互斥，二选一。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 1, null)), "smb_signing_on"));
            L.Add(I(NET, "net_large_system_cache", "带宽优化", "文件系统缓存调为服务器模式", "LargeSystemCache 提高文件共享/大文件传输缓存。内存小慎用。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache", 1, 0)));
            L.Add(I(NET, "net_irp_stack_client", "共享相关", "增大共享客户端栈大小", "解决访问共享时资源不足类错误。", OP, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "IRPStackSize", 30, null)));


            L.Add(Cmd(I(NET, "net_winsock_reset", "修复入口", "重置 Winsock 目录", "解决代理残留、能上 QQ 不能上网。需重启，VPN/虚拟网卡可能需重装。", CA, A, RB, ""),
                "netsh.exe winsock reset", null));
            L.Add(Cmd(I(NET, "net_arp_clear", "修复入口", "清理 ARP 缓存", "清空 ARP 缓存，解决换路由/网关后连不上。", SF, A, IM, ""),
                "netsh.exe interface ip delete arpcache", null));
            L.Add(Cmd(I(NET, "net_route_clear", "修复入口", "清理路由缓存（route -f）", "删除全部路由后自动重建默认路由，执行瞬间会断网几秒。远程桌面慎用。", CA, A, IM, ""),
                // & 连接时退出码只剩 ipconfig 的，route 失败被吞：
                // 两步都收集退出码，任一失败如实报（renew 照常尝试恢复）。
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); & route.exe -f; if($LASTEXITCODE -ne 0){ $fail+=('route -f 退出码 '+$LASTEXITCODE) }; & ipconfig.exe /renew; if($LASTEXITCODE -ne 0){ $fail+=('ipconfig /renew 退出码 '+$LASTEXITCODE) }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));
            L.Add(Cmd(I(NET, "net_dns_ali", "DNS 优化", "DNS 设为阿里 223.5.5.5 / 223.6.6.6", "所有已连接网卡 DNS 改为阿里公共 DNS。还原时恢复自动获取。", OP, A, IM, "broadband"),
                DnsCmd("'223.5.5.5','223.6.6.6'"), DnsCmd(null)));
            L.Add(Cmd(I(NET, "net_dns_114", "DNS 优化", "DNS 设为 114.114.114.114 / 114.114.115.115", "所有已连接网卡 DNS 改为 114 公共 DNS。还原时恢复自动获取。", OP, A, IM, ""),
                DnsCmd("'114.114.114.114','114.114.115.115'"), DnsCmd(null)));
            L.Add(Cmd(I(NET, "net_congestion_cubic", "带宽优化", "TCP 拥塞控制设为 CUBIC", "先在网络状态看当前 congestionprovider，已是 cubic 不用改。还原时恢复默认。", OP, A, IM, "download"),
                "netsh.exe interface tcp set supplemental template=internet congestionprovider=cubic",
                "netsh.exe interface tcp set supplemental template=internet congestionprovider=default"));
            L.Add(Cmd(I(NET, "net_congestion_bbr", "延迟优化", "TCP 拥塞控制设为 BBR（Win11/新版 Win10）", "先看网络状态是否支持 bbr，不支持会报错不生效。还原时恢复默认。", OP, A, IM, ""),
                "netsh.exe interface tcp set supplemental template=internet congestionprovider=bbr",
                "netsh.exe interface tcp set supplemental template=internet congestionprovider=default"));
            // 注册表条目走桌面用户 hive（Reg 映射 SID），旧 reg.exe add
            // HKCU 写的是提权账户 hive，与探针读的不是同一处。
            L.Add(Probe(I(NET, "net_proxy_off", "代理", "关闭系统代理", "关闭 Internet 设置里的手动代理，解决代理软件关了还上不了网。确保型：还原时不恢复原代理设置（还原同样写关闭）。", OP, A, IM, "",
                Abs(D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable", 0, 0))), "proxy_off"));

            // ================= 隐私控制 =================
            L.Add(I(PRI, "pri_telemetry", "遥测诊断", "遥测级别降到最低", "写设置开关本身的普通配置键设为必需诊断数据（家庭/专业版最低级），并删除旧策略残留，诊断页不再提示组织管理。企业版安全级只能策略实现，本项不含。AllowTelemetry=1 在诊断页开关本身位置，残留检测跳过保留；诊断页若仍提示组织管理，还原此项。还原时删除显式值恢复默认。", OP, A, RB, "privacy",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 1, null),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry")));
            L.Add(I(PRI, "pri_ad_id", "广告跟踪", "关闭广告 ID", "应用不能再用广告 ID 跟踪你。", SF, A, IM, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, 1)));
            L.Add(I(PRI, "pri_app_launch_track", "广告跟踪", "关闭应用启动跟踪", "开始菜单不再根据使用习惯推荐应用。", SF, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 0, 1)));
            L.Add(I(PRI, "pri_location", "位置传感器", "关闭系统位置定位", "所有应用不能获取设备位置。", OP, A, IM, "privacy",
                S("HKCU", @"Software\Microsoft\Windows\CurrentVersion\DeviceAccess\Global\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}", "Value", "Deny", "Allow")));
            L.Add(I(PRI, "pri_typing", "输入数据", "关闭打字/墨迹数据收集", "不再发送键入与手写数据改善识别。", OP, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\Input\TIPC", "Enabled", 0, 1)));
            L.Add(I(PRI, "pri_voice_activation", "语音", "关闭语音激活助手", "应用不能在后台监听唤醒词。", OP, A, IM, "privacy",
                S("HKCU", @"Software\Microsoft\Windows\CurrentVersion\DeviceAccess\Global\{2227E718-087D-4D84-B5D9-964F713FFB9C}", "Value", "Deny", "Allow")));
            // 查找我的设备：写设置开关本身的普通配置键
            // (MdmCommon\SettingValues\LocationSyncEnabled=0) 关闭，
            // 并删除旧版写的策略值 AllowFindMyDevice——策略键存在
            // 就会让设置页显示「由你的组织管理」。还原写回 1 并
            // 保持策略值不存在，不再触发组织提示。状态走探针：
            // 策略残留未清时显示自定义，勾选优化即可清掉并保持关闭。
            L.Add(Probe(I(PRI, "pri_find_device", "位置传感器", "关闭「查找我的设备」", "设备位置不再上报微软账户。写普通配置键关闭并删除旧策略残留，设置页不再提示组织管理。", OP, A, IM, "privacy",
                D("HKLM", @"SOFTWARE\Microsoft\MdmCommon\SettingValues", "LocationSyncEnabled", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\FindMyDevice", "AllowFindMyDevice")), "find_my_device"));
            L.Add(I(PRI, "pri_clipboard_sync", "剪贴板", "关闭剪贴板云同步", "剪贴板内容不跨设备同步。写普通配置键并删除旧策略残留，不再触发组织管理提示。还原时删除显式值恢复默认（默认不同步）。", OP, A, IM, "privacy",
                Abs(D("HKCU", @"Software\Microsoft\Clipboard", "EnableCloudClipboard", 0, null)),
                Abs(D("HKCU", @"Software\Microsoft\Clipboard", "CloudClipboardAutomaticUpload", 0, null)),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "AllowCrossDeviceClipboard")));
            L.Add(I(PRI, "pri_cortana_policy", "搜索", "关闭 Cortana 与联网搜索", "撤回 Cortana 同意并关闭 Bing 联网搜索（普通配置键），删除旧策略残留。", OP, W10, RB, "privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "CortanaConsent", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Windows Search", "AllowCortana"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCloudSearch"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchHistory"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchHistory"),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDeviceSearchHistoryEnabled", 0, 1)));
            L.Add(I(PRI, "pri_webcam", "摄像头麦克风", "关闭应用摄像头权限", "所有应用默认不能用摄像头。视频会议前需手动打开。", CA, A, IM, "",
                S("HKCU", @"Software\Microsoft\Windows\CurrentVersion\DeviceAccess\Global\{E5323777-F976-4F5B-9B55-B94699C46E44}", "Value", "Deny", "Allow")));
            L.Add(I(PRI, "pri_microphone", "摄像头麦克风", "关闭应用麦克风权限", "所有应用默认不能用麦克风。语音通话前需手动打开。", CA, A, IM, "",
                S("HKCU", @"Software\Microsoft\Windows\CurrentVersion\DeviceAccess\Global\{2EEF81BE-33FA-4800-9670-1CD474972C3F}", "Value", "Deny", "Allow")));
            L.Add(I(PRI, "pri_notifications_app", "通知", "关闭应用通知", "关闭全部应用通知横幅，通知中心也不再记录。还原时恢复默认开启。", OP, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0, 1)));
            L.Add(I(PRI, "pri_tailored", "广告跟踪", "关闭个性化体验与提示", "关闭基于诊断数据的定制提示与推荐（含「关闭诊断数据个性化体验」同一开关，二选一，不要重复勾选）。", SF, A, IM, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338393Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "AllowOnlineTips"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed")));
            L.Add(I(PRI, "pri_feedback", "遥测诊断", "关闭反馈频率", "系统不再弹窗请求反馈。", SF, A, IM, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, null)));
            L.Add(I(PRI, "pri_diag_viewer", "遥测诊断", "关闭诊断数据查看器收集", "不保留本地诊断数据副本。写设置开关普通配置键并删除旧策略残留。", OP, A, RB, "privacy",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Diagnostics\DiagTrack\EventTranscriptKey", "EnableEventTranscript", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowDiagnosticDataViewer"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DisableDiagnosticDataViewer")));


            L.Add(I(PRI, "pri_background_apps", "后台应用", "关闭后台应用（全局）", "应用不在前台时不再后台运行，省电省流量；邮件/聊天推送可能延迟。Win11 部分应用需在设置里逐个关。", OP, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, 0)));
            L.Add(I(PRI, "pri_clipboard_history", "剪贴板", "关闭剪贴板历史记录", "Win+V 不再保存复制历史。", OP, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\Clipboard", "EnableClipboardHistory", 0, 1)));
            L.Add(I(PRI, "pri_explorer_recent", "活动记录", "关闭资源管理器最近/常用记录", "快速访问不显示最近文件与常用文件夹。", SF, A, EX, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowRecent", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent", 0, 1)));
            L.Add(I(PRI, "pri_input_personalization", "输入数据", "关闭输入个性化收集", "不再收集键入/手写数据做个性化词库，云端输入建议受影响。", OP, A, IM, "privacy",
                D("HKCU", @"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1, 0),
                D("HKCU", @"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1, 0),
                D("HKCU", @"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0, 1)));
            L.Add(I(PRI, "pri_windows_tips", "广告跟踪", "关闭 Windows 提示与建议", "关闭开始/锁屏/设置里的提示、建议与推荐内容。", SF, A, IM, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0, 1)));
            L.Add(I(PRI, "pri_diag_tailored_off", "遥测诊断", "关闭诊断数据个性化体验", "微软不再用诊断数据推送定制体验与广告。", SF, A, IM, "privacy,conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1)));
            L.Add(I(PRI, "pri_start_recommend", "广告跟踪", "关闭开始菜单推荐（Win11）", "开始菜单不显示推荐文件与应用。Win10 无此项。", OP, W11, EX, "privacy",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", 0, 1)));

            // ================= 安全管理 =================
            L.Add(I(SEC, "sec_uac_admin", "账户控制", "UAC 提升时要求确认（管理员）", "管理员提升权限时在安全桌面确认，防静默提权。写系统安全配置位置（UAC 设置/本地安全策略同款），不触发组织管理提示。", SF, A, RB, "conservative",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 2, 5),
                Abs(D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1, 1))));
            L.Add(I(SEC, "sec_uac_standard", "账户控制", "UAC 标准用户要求输入凭据", "标准用户提升时必须输入管理员凭据。写系统安全配置位置（UAC 设置/本地安全策略同款），不触发组织管理提示。", OP, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorUser", 1, 3)));
            L.Add(Probe(Cmd(I(SEC, "sec_defender_pua", "Defender", "开启 Defender 潜在有害应用防护", "拦截捆绑软件/广告软件类 PUA（Set-MpPreference 普通命令，并删除旧策略残留）。确保型：还原时不关闭此防护。", SF, A, IM, "conservative"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender' -Name PUAProtection -ErrorAction SilentlyContinue; Set-MpPreference -PUAProtection Enabled; $v=(Get-MpPreference).PUAProtection; Write-Output ('PUAProtection='+$v); if($v -ne 1){ exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender' -Name PUAProtection -ErrorAction SilentlyContinue; Set-MpPreference -PUAProtection Enabled; $v=(Get-MpPreference).PUAProtection; Write-Output ('PUAProtection='+$v); if($v -ne 1){ exit 1 }; exit 0\""), "mp_pua"));
            L.Add(Probe(Cmd(I(SEC, "sec_defender_cloud", "Defender", "开启 Defender 云保护", "云端实时判定新威胁（Set-MpPreference 普通命令，并删除旧策略残留）。确保型：还原时不关闭云保护。", SF, A, IM, "conservative"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SpynetReporting -ErrorAction SilentlyContinue; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SubmitSamplesConsent -ErrorAction SilentlyContinue; Set-MpPreference -MAPSReporting Advanced -SubmitSamplesConsent SendSafeSamples; $p=Get-MpPreference; Write-Output ('MAPSReporting='+$p.MAPSReporting+' SubmitSamplesConsent='+$p.SubmitSamplesConsent); if($p.MAPSReporting -ne 2 -or $p.SubmitSamplesConsent -ne 1){ exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SpynetReporting -ErrorAction SilentlyContinue; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SubmitSamplesConsent -ErrorAction SilentlyContinue; Set-MpPreference -MAPSReporting Advanced -SubmitSamplesConsent SendSafeSamples; $p=Get-MpPreference; Write-Output ('MAPSReporting='+$p.MAPSReporting+' SubmitSamplesConsent='+$p.SubmitSamplesConsent); if($p.MAPSReporting -ne 2 -or $p.SubmitSamplesConsent -ne 1){ exit 1 }; exit 0\""), "mp_cloud"));
            L.Add(I(SEC, "sec_smartscreen", "应用防护", "开启 SmartScreen 应用检查", "运行未知程序时检查信誉。写普通配置键并删除旧策略残留，不再触发组织管理提示。", SF, A, IM, "conservative",
                S("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Prompt", "Off"),
                Abs(D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\AppHost", "EnableWebContentEvaluation", 1, 1)),
                DelPolS("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen"),
                DelPolS("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControl"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControlEnabled"),
                DelPolS("HKCU", @"Software\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControl"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControlEnabled")));
            L.Add(Cmd(I(SEC, "sec_firewall_on", "防火墙", "开启 Windows 防火墙（全部配置文件）", "确保域/专用/公用三类防火墙都开启。还原时不关闭防火墙。", SF, A, IM, "conservative"),
                "netsh.exe advfirewall set allprofiles state on",
                "netsh.exe advfirewall set allprofiles state on"));
            L.Add(I(SEC, "sec_rdp_off", "远程访问", "关闭远程桌面", "禁止远程桌面连接本机。不用远程桌面时建议关。还原时删除显式值、恢复系统默认（默认拒绝连接），不会开启远程桌面。", OP, A, IM, "privacy",
                Abs(D("HKLM", @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1, null))));
            L.Add(I(SEC, "sec_remote_assist_off", "远程访问", "关闭远程协助", "禁止远程协助邀请。", SF, A, IM, "conservative,privacy",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp", 0, 1)));
            L.Add(I(SEC, "sec_autoplay_off", "移动介质", "关闭自动播放/自动运行", "插入 U 盘不自动运行程序，防病毒传播。写普通配置键并删除旧策略残留。", SF, A, IM, "conservative",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", "DisableAutoplay", 1, 0),
                DelPol("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun")));
            L.Add(CmdT(I(SEC, "sec_smb1_off", "共享安全", "关闭 SMB1 协议", "关闭过时且高危的 SMB1。老 NAS/打印机可能受影响。", OP, A, RB, "conservative"),
                "dism.exe /online /disable-feature /featurename:SMB1Protocol /norestart",
                "dism.exe /online /enable-feature /featurename:SMB1Protocol /all /norestart", 1800));
            L.Add(I(SEC, "sec_wdigest_off", "凭据保护", "禁止 WDigest 明文凭据缓存", "内存中不再缓存明文密码，防 Mimikatz 抓取。", OP, A, RB, "conservative",
                Abs(D("HKLM", @"SYSTEM\CurrentControlSet\Control\SecurityProviders\WDigest", "UseLogonCredential", 0, null))));
            L.Add(I(SEC, "sec_lsass_ppl", "凭据保护", "启用 LSASS 受保护进程", "LSA 作为受保护进程运行，防凭据窃取。个别驱动可能不兼容。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL", 1, null)));
            L.Add(Cmd(I(SEC, "sec_guest_off", "账户控制", "禁用 Guest 来宾账户", "确保来宾账户处于禁用状态。确保型：还原时不重新启用 Guest。", SF, A, IM, "conservative"),
                "net.exe user guest /active:no", "net.exe user guest /active:no"));
            L.Add(I(SEC, "sec_password_expiry", "账户控制", "密码过期提前 14 天提醒", "本地账户密码到期前 14 天开始提醒更换（系统默认即 14 天，本项用于修复被改小/关闭的值；还原时删除显式值恢复默认）。写 Winlogon 普通配置键并删除旧策略残留。", OP, A, IM, "",
                Abs(D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "PasswordExpiryWarning", 14, null)),
                DelPol("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PasswordExpiryWarning")));
            L.Add(Cmd(I(SEC, "sec_lockout", "账户控制", "账户锁定策略（5 次锁定 15 分钟）", "密码输错 5 次锁定账户 15 分钟，防暴力破解。", OP, A, IM, ""),
                "net.exe accounts /lockoutthreshold:5 /lockoutduration:15 /lockoutwindow:15",
                "net.exe accounts /lockoutthreshold:0 /lockoutduration:30 /lockoutwindow:30"));
            L.Add(I(SEC, "sec_share_password", "共享安全", "开启共享密码保护", "访问本机共享必须输账户密码（关闭来宾共享模式）。系统默认即开启，本项用于修复被设为来宾模式的值；还原时删除显式值、恢复系统默认。", OP, A, RB, "",
                Abs(D("HKLM", @"SYSTEM\CurrentControlSet\Control\Lsa", "forceguest", 0, null))));
            L.Add(I(SEC, "sec_script_host_off", "应用防护", "禁用 Windows 脚本宿主", "禁止 .vbs/.js 脚本直接运行，防脚本病毒。用脚本工具时勿关。", CA, A, IM, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows Script Host\Settings", "Enabled", 0, null)));
            L.Add(I(SEC, "sec_last_user_hide", "登录安全", "登录界面不显示上次用户名", "登录时需手动输入用户名，防账户枚举。写系统安全配置位置（UAC 设置/本地安全策略同款），不触发组织管理提示。", OP, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DontDisplayLastUserName", 1, 0)));
            L.Add(I(SEC, "sec_ctrl_alt_del", "登录安全", "登录需按 Ctrl+Alt+Del", "防仿冒登录界面窃取密码。写系统安全配置位置（UAC 设置/本地安全策略同款），不触发组织管理提示。", OP, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DisableCAD", 0, 1)));
            L.Add(I(SEC, "sec_bitlocker_auto_off", "加密相关", "禁用 BitLocker 自动加密", "阻止系统自动启用设备加密（新装系统/新盘不再自动加密）。", OP, A, RB, "gaming,conservative",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\BitLocker", "PreventDeviceEncryption", 1, null)));
            L.Add(Cmd(I(SEC, "sec_bitlocker_decrypt", "加密相关", "关闭 BitLocker 并解密系统盘", "对系统盘执行 manage-bde -off 开始解密，解密在后台进行，耗时取决于数据量。还原时不重新加密。", CA, A, IM, ""),
                "manage-bde.exe -off %SystemDrive%", null));

            // ================= 垃圾清理 =================
            // 逐文件删 + 残留回读：占用中的文件会残留并报告失败，
            // 不再 del 吞错恒成功。清理前先关闭相关程序。
            L.Add(CmdT(I(CLN, "cln_user_temp", "临时文件", "清理用户临时文件", "删除 %TEMP% 下临时文件。占用中的文件会残留并报告失败，关闭相关程序后重试。", SF, A, IM, "conservative"),
                CleanCmd("@($env:TEMP+'\\*')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_win_temp", "临时文件", "清理 Windows 临时文件", "删除 C:\\Windows\\Temp 下临时文件。占用中的会残留并报告失败。", SF, A, IM, "conservative"),
                CleanCmd("@($env:SystemRoot+'\\Temp\\*')"), null, 600));
            // Clear-RecycleBin 失败（如 HRESULT 0x8000FFFF）或仍残留时
            // 兜底逐文件删各固定盘 $Recycle.Bin 内容（保留 desktop.ini），
            // 删后回读残留如实报，不再只报接口失败就停。
            L.Add(Cmd(I(CLN, "cln_recycle", "回收站", "清空回收站", "永久删除回收站全部内容，不可恢复。系统接口失败时自动兜底逐文件删除并回读残留。", CA, A, IM, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + PsLongHelper()
                + "$fail=@(); " + PsDesktopProfile() + "$apiErr=''; try{ Clear-RecycleBin -Force -ErrorAction Stop }catch{ if($_.Exception.Message -notmatch 'empty|为空'){ $apiErr=$_.Exception.Message } }; "
                // 兜底逐文件删除只删桌面用户自己的 $Recycle.Bin\<SID>，
                // 不整盘清其他用户的回收站。
                + "$roots=@(); foreach($d in [IO.DriveInfo]::GetDrives()){ try{ if($d.IsReady -and $d.DriveType -eq 'Fixed'){ $r=$d.RootDirectory.FullName+'$Recycle.Bin'; if($wtSid){ $r=$r+'\\'+$wtSid }; if([IO.Directory]::Exists('\\\\?\\'+$r)){ $roots+=$r } } }catch{} }; "
                + "function RecycleLeft(){ $n=0; foreach($r in $roots){ foreach($f in @(LongFiles ($r+'\\*'))){ if([IO.Path]::GetFileName($f) -ne 'desktop.ini'){ $n++ } } }; return $n }; "
                + "$left=RecycleLeft; $fbDel=0; $fbFail=0; $fbFirst=''; "
                + "if($apiErr -or $left -gt 0){ foreach($r in $roots){ foreach($f in @(LongFiles ($r+'\\*'))){ if([IO.Path]::GetFileName($f) -eq 'desktop.ini'){ continue }; try{ LongDel $f; $fbDel++ }catch{ $fbFail++; if(-not $fbFirst){ $fbFirst=($f+': '+$_.Exception.Message) } } } }; "
                + "Write-Output ('回收站接口'+$(if($apiErr){'失败: '+$apiErr}else{'后仍残留'})+'，已兜底逐文件删除 '+$fbDel+' 个，失败 '+$fbFail+' 个'+$(if($fbFirst){'，例：'+$fbFirst}else{''})); $global:enumErr=0; $global:enumFirst=''; $left=RecycleLeft }; "
                + "Write-Output ('回收站残留文件 '+$left+' 个'); "
                + "if($left -gt 0){ $fail+=('回收站残留 '+$left+' 个文件') }; "
                + "if($enumErr -gt 0){ $fail+=('回收站枚举无法读取 '+$enumErr+' 处，例：'+$enumFirst) }; "
                + "if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));
            L.Add(Cmd(I(CLN, "cln_thumb_cache", "缓存", "清理缩略图缓存", "删除资源管理器缩略图缓存，之后自动重建。占用中残留会报告失败。", SF, A, EX, "conservative"),
                CleanCmd("@($env:LocalAppData+'\\Microsoft\\Windows\\Explorer\\thumbcache_*.db')"), null));
            L.Add(Cmd(I(CLN, "cln_icon_cache", "缓存", "清理图标缓存", "删除图标缓存，解决图标白板/错乱，之后自动重建。占用中残留会报告失败。", SF, A, EX, ""),
                CleanCmd("@($env:LocalAppData+'\\Microsoft\\Windows\\Explorer\\iconcache_*.db',$env:LocalAppData+'\\IconCache.db')"), null));
            L.Add(CmdT(I(CLN, "cln_wu_cache", "系统缓存", "清理 Windows Update 下载缓存", "停更新服务后删除已下载更新包，释放数 GB 空间；服务按原状态恢复。", OP, A, IM, ""),
                SvcChainCmd("wuauserv", "@($env:SystemRoot+'\\SoftwareDistribution\\Download\\*')", null, "wuauserv"), null, 600));
            L.Add(CmdT(I(CLN, "cln_delivery_cache", "系统缓存", "清理传递优化缓存", "删除更新分发缓存文件。占用中残留会报告失败。", SF, A, IM, "conservative"),
                CleanCmd("@($env:SystemRoot+'\\SoftwareDistribution\\DeliveryOptimization\\*')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_crash_dump", "系统缓存", "清理崩溃转储与错误报告", "删除内存转储、WER 错误报告存档。", OP, A, IM, ""),
                CleanCmd("@($env:SystemRoot+'\\Minidump\\*',$env:SystemRoot+'\\MEMORY.DMP',$env:ProgramData+'\\Microsoft\\Windows\\WER\\*')"), null, 600));
            L.Add(Cmd(I(CLN, "cln_prefetch", "系统缓存", "清理预读取文件", "删除 Prefetch 预读取记录，之后自动重建。", OP, A, IM, ""),
                CleanCmd("@($env:SystemRoot+'\\Prefetch\\*.pf')"), null));
            L.Add(CmdT(I(CLN, "cln_edge_cache", "浏览器缓存", "清理 Edge 缓存", "删除 Edge 浏览器缓存（不删收藏/密码/Cookie）。先关闭 Edge，占用中残留会报告失败。", OP, A, IM, ""),
                CleanCmd("@($env:LocalAppData+'\\Microsoft\\Edge\\User Data\\Default\\Cache\\*',$env:LocalAppData+'\\Microsoft\\Edge\\User Data\\Default\\Code Cache\\*')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_chrome_cache", "浏览器缓存", "清理 Chrome 缓存", "删除 Chrome 浏览器缓存（不删收藏/密码/Cookie）。先关闭 Chrome，占用中残留会报告失败。", OP, A, IM, ""),
                CleanCmd("@($env:LocalAppData+'\\Google\\Chrome\\User Data\\Default\\Cache\\*',$env:LocalAppData+'\\Google\\Chrome\\User Data\\Default\\Code Cache\\*')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_directx_cache", "缓存", "清理 DirectX 着色器缓存", "删除着色器缓存，解决部分游戏卡顿/花屏，之后重建。先关闭游戏。", OP, A, IM, "gaming"),
                CleanCmd("@($env:LocalAppData+'\\D3DSCache\\*',$env:LocalAppData+'\\NVIDIA\\DXCache\\*')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_font_cache", "缓存", "清理字体缓存", "删除字体缓存，解决字体显示异常，之后重建；服务按原状态恢复。", OP, A, RB, ""),
                SvcChainCmd("FontCache", "@($env:SystemRoot+'\\ServiceProfiles\\LocalService\\AppData\\Local\\FontCache\\*')", null, "FontCache"), null, 300));
            L.Add(CmdT(I(CLN, "cln_old_logs", "系统缓存", "清理系统旧日志文件", "删除 Windows\\Logs 下旧日志。占用中残留会报告失败。", SF, A, IM, "conservative"),
                CleanCmd("@($env:SystemRoot+'\\Logs\\*.log',$env:SystemRoot+'\\Logs\\*.etl')"), null, 600));
            L.Add(CmdT(I(CLN, "cln_component_cleanup", "系统缓存", "清理组件存储（WinSxS）", "DISM 清理旧组件版本，释放数 GB。耗时较久，不可回滚。", CA, A, IM, ""),
                "dism.exe /online /cleanup-image /startcomponentcleanup", null, 3600));
            L.Add(CmdT(I(CLN, "cln_windows_old", "系统缓存", "删除 Windows.old 旧系统", "升级后旧系统备份，删除后不能回退旧版本。", CA, A, IM, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); $d=$env:SystemDrive+'\\Windows.old'; if(Test-Path $d){ & takeown.exe /f $d /r /d y | Out-Null; if($LASTEXITCODE -ne 0){ $fail+=('takeown 退出码 '+$LASTEXITCODE) }; & icacls.exe $d /grant administrators:F /t | Out-Null; if($LASTEXITCODE -ne 0){ $fail+=('icacls 退出码 '+$LASTEXITCODE) }; try{ Remove-Item $d -Recurse -Force -ErrorAction Stop }catch{ $fail+=('删除 Windows.old: '+$_.Exception.Message) } }; if(Test-Path $d){ $left=@(Get-ChildItem $d -Recurse -Force -File -ErrorAction SilentlyContinue).Count; $fail+=('Windows.old 未删干净，残留文件 '+$left+' 个（可能被占用/权限不足）') } else { Write-Output 'Windows.old 已删除或不存在' }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null, 1800));

            // ================= 系统修复 =================
            L.Add(CmdT(I(FIX, "fix_sfc", "系统文件", "SFC 扫描修复系统文件", "sfc /scannow 检查并修复受保护系统文件。耗时 5-20 分钟。", SF, A, IM, "conservative"),
                "sfc.exe /scannow", null, 3600));
            L.Add(CmdT(I(FIX, "fix_dism_restore", "系统文件", "DISM 修复组件存储", "DISM RestoreHealth 从更新源修复组件损坏。耗时较久，需联网或本地源。", OP, A, IM, ""),
                "dism.exe /online /cleanup-image /restorehealth", null, 3600));
            L.Add(CmdT(I(FIX, "fix_dism_check", "系统文件", "DISM 检查组件存储健康", "只检查不修复，快速判断组件是否损坏。", SF, A, IM, "conservative"),
                "dism.exe /online /cleanup-image /checkhealth", null, 1800));
            L.Add(CmdT(I(FIX, "fix_chkdsk_scan", "磁盘", "磁盘扫描（C 盘在线扫描）", "chkdsk /scan 在线扫描文件系统错误，不重启。", SF, A, IM, "conservative"),
                "chkdsk.exe %SystemDrive% /scan", null, 1800));
            L.Add(Cmd(I(FIX, "fix_network_reset", "网络", "重置网络栈（Winsock + TCP/IP）", "解决能上 QQ 不能上网、代理残留等问题。需重启，VPN/虚拟网卡可能需重装。", CA, A, RB, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); foreach($c in @(@('netsh.exe','winsock','reset'),@('netsh.exe','int','ip','reset'),@('ipconfig.exe','/release'),@('ipconfig.exe','/renew'),@('ipconfig.exe','/flushdns'))){ & $c[0] $c[1..($c.Count-1)]; if($LASTEXITCODE -ne 0){ $fail+=(($c -join ' ')+' 退出码 '+$LASTEXITCODE) } }; if($fail.Count -gt 0){ Write-Output ('部分步骤失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));
            L.Add(Cmd(I(FIX, "fix_firewall_reset", "网络", "重置防火墙为默认", "防火墙规则恢复默认，全部自定义放行规则（如代理客户端）会清空。重置前自动导出规则备份到 ProgramData\\WinTune\\FirewallBackup，导出失败不重置；恢复用 netsh advfirewall import 备份文件。", CA, A, IM, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$d=Join-Path $env:ProgramData 'WinTune\\FirewallBackup'; New-Item -ItemType Directory -Force $d | Out-Null; $f=Join-Path $d ('firewall-'+(Get-Date -Format yyyyMMdd-HHmmss)+'.wfw'); & netsh.exe advfirewall export $f; if($LASTEXITCODE -ne 0){ Write-Output '防火墙规则备份失败，已取消重置'; exit 1 }; Write-Output ('防火墙规则已备份到 '+$f); & netsh.exe advfirewall reset; exit $LASTEXITCODE\"", null));
            L.Add(CmdT(I(FIX, "fix_wu_reset", "更新", "重置 Windows Update 组件", "停服务、重命名缓存目录、按原状态恢复服务（含依赖服务），解决更新卡住/报错。", OP, A, IM, ""),
                SvcChainCmd("wuauserv,bits,cryptsvc", null, "foreach($pair in @(@($env:SystemRoot+'\\SoftwareDistribution','SoftwareDistribution'),@($env:SystemRoot+'\\System32\\catroot2','catroot2'))){ if(Test-Path $pair[0]){ $dst=$pair[1]+'.old'; if(Test-Path (Join-Path (Split-Path $pair[0]) $dst)){ $dst=$pair[1]+'.old-'+(Get-Date -Format yyyyMMddHHmmss) }; try{ Rename-Item $pair[0] $dst -ErrorAction Stop; Write-Output ($pair[1]+' 已重命名为 '+$dst) }catch{ $fail+=('重命名 '+$pair[1]+': '+$_.Exception.Message) } } };", "cryptsvc,bits,wuauserv"), null, 600));
            L.Add(Cmd(I(FIX, "fix_store_reset", "应用", "重置微软商店缓存", "wsreset 清理商店缓存，解决商店打不开/下载失败。", SF, A, IM, "conservative"),
                "wsreset.exe", null));
            L.Add(CmdT(I(FIX, "fix_time_sync", "时间", "同步系统时间", "重新注册并同步 Windows 时间服务。", SF, A, IM, "conservative"),
                SvcChainCmd("w32time", null, "& w32tm.exe /unregister | Out-Null; if($LASTEXITCODE -ne 0){ Write-Output ('w32tm /unregister 退出码 '+$LASTEXITCODE+'（未注册时属正常）') }; & w32tm.exe /register | Out-Null; if($LASTEXITCODE -ne 0){ $fail+=('w32tm /register 退出码 '+$LASTEXITCODE) };", "w32time") + " && w32tm.exe /resync /force", null, 300));
            L.Add(Cmd(I(FIX, "fix_gpupdate", "策略", "刷新组策略", "立即应用组策略变更。", SF, A, IM, ""),
                "gpupdate.exe /force", null));
            L.Add(Cmd(I(FIX, "fix_power_restore", "电源", "恢复默认电源计划", "电源计划恢复出厂默认，自定义计划丢失。", CA, A, IM, ""),
                "powercfg.exe /restoredefaultschemes", null));
            L.Add(CmdT(I(FIX, "fix_search_rebuild", "搜索", "重建搜索索引", "删除索引数据库，Search 服务按原状态恢复，解决搜索无结果。重建需时间。", OP, A, IM, ""),
                SvcChainCmd("WSearch", "@($env:ProgramData+'\\Microsoft\\Search\\Data\\Applications\\Windows\\*')", null, "WSearch"), null, 600));
            L.Add(CmdT(I(FIX, "fix_spooler_reset", "打印", "修复打印服务（清队列重启）", "停 Spooler、清空打印队列、按原状态恢复（含依赖服务），解决打印卡住。", SF, A, IM, "conservative"),
                SvcChainCmd("Spooler", "@($env:SystemRoot+'\\System32\\spool\\PRINTERS\\*')", null, "Spooler"), null, 300));
            L.Add(CmdT(I(FIX, "fix_audio_restart", "声音", "重启音频服务", "重启 Windows Audio（含依赖服务按原状态恢复），解决突然没声音。原为停止时保持停止。", SF, A, IM, "conservative"),
                SvcChainCmd("Audiosrv", null, null, "Audiosrv"), null, 300));
            L.Add(Cmd(I(FIX, "fix_explorer_restart", "桌面", "重启资源管理器", "桌面/任务栏卡死时重启 Explorer，并回读确认已启动。", SF, A, IM, "conservative"),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); & taskkill.exe /f /im explorer.exe | Out-Null; if($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 128){ $fail+=('taskkill explorer 退出码 '+$LASTEXITCODE) }; Start-Process explorer.exe; $wait=0; while((-not (Get-Process explorer -ErrorAction SilentlyContinue)) -and $wait -lt 15){ Start-Sleep -Seconds 1; $wait++ }; if(-not (Get-Process explorer -ErrorAction SilentlyContinue)){ $fail+=('Explorer 启动后回读不存在') } else { Write-Output 'Explorer 已重启' }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"", null));

            // ================= 按清单新增 =================
            string SYS = "系统优化", SECU = "安全更新", ORG = "清理组织管理";
            L.Add(I(SYS, "sys_no_error_report", "系统", "禁止 Windows 发送错误报告", "程序崩溃不再向微软发送错误报告。", OP, A, IM, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1, 0),
                D("HKCU", @"Software\Microsoft\Windows\Windows Error Reporting", "Disabled", 1, 0)));
            L.Add(CmdT(I(SYS, "sys_no_restore_point", "系统", "关闭系统保护并删除还原点", "关闭系统保护、写 DisableSR=1 并删除全部还原点/卷影副本，释放磁盘。删除后不能用还原点恢复。状态按 DisableSR+无卷影副本双回读判定。写普通配置键并删除旧策略残留。", CA, A, IM, ""),
                RestorePointCmd(), null, 600));
            L.Add(I(SYS, "sys_no_uac", "系统", "关闭用户账户控制（UAC）", "不再弹 UAC 确认，安全性降低。需重启生效。写系统安全配置位置（UAC 设置/本地安全策略同款），不触发组织管理提示。", CA, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 0, 1)));
            L.Add(I(SYS, "sys_no_ceip", "系统", "关闭客户体验改善计划", "不再参加客户体验改善计划（CEIP）。写普通配置键并删除旧策略残留。", OP, A, IM, "",
                D("HKLM", @"SOFTWARE\Microsoft\SQMClient\Windows", "CEIPEnable", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\SQMClient\Windows", "CEIPEnable")));
            L.Add(I(SYS, "sys_hide_action_center", "任务栏", "隐藏通知中心铃铛图标", "隐藏 Win11 任务栏通知铃铛图标（普通配置键），并删除旧策略残留。通知中心仍可用 Win+N 打开。还原时恢复显示。", OP, W11, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowNotificationIcon", 0, 1),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter")));
            L.Add(I(SYS, "sys_no_crash_dump", "系统", "禁用内存转储", "蓝屏不再写内存转储文件，省磁盘。", OP, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\CrashControl", "CrashDumpEnabled", 0, 3)));
            L.Add(Cmd(I(SYS, "sys_no_homegroup", "服务", "关闭家庭组", "禁用家庭组监听与提供程序服务并停止（Win10）。服务缺失不算已禁用，会报告失败。还原时恢复手动启动。", OP, W10, IM, ""),
                HomegroupCmd(true), HomegroupCmd(false)));
            L.Add(I(SYS, "sys_win11_classic_menu", "右键菜单", "Win11 恢复经典右键菜单", "右键直接显示完整菜单，不用再点显示更多选项。", OP, W11, EX, "",
                S("HKCU", @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", "", null)));
            L.Add(I(SYS, "sys_skip_ie_first_run", "应用", "跳过 IE 首次运行向导", "IE 不再弹首次运行设置向导（Win10，Win11 IE 已退役不适用）。写普通配置键并删除旧策略残留。", SF, W10, IM, "",
                D("HKCU", @"Software\Microsoft\Internet Explorer\Main", "DisableFirstRunCustomize", 1, 0),
                D("HKCU", @"Software\Microsoft\Internet Explorer\Main", "RunOnceHasShown", 1, 0),
                D("HKCU", @"Software\Microsoft\Internet Explorer\Main", "RunOnceComplete", 1, 0),
                DelPol("HKCU", @"Software\Policies\Microsoft\Internet Explorer\Main", "DisableFirstRunCustomize")));
            L.Add(I(SYS, "sys_desktop_this_pc", "桌面", "桌面上显示此电脑", "桌面显示此电脑图标。", SF, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", 0, 1)));
            L.Add(I(SYS, "sys_desktop_user_folder", "桌面", "桌面上显示个人文件夹", "桌面显示用户个人文件夹图标。", SF, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{59031a47-3f72-44a7-89c5-5595fe6b30ee}", 0, 1)));
            L.Add(I(SYS, "sys_taskbar_combine", "任务栏", "任务栏始终合并", "任务栏按钮始终合并、不显示标签。系统默认即合并，本项用于修复被设为不合并的值；与「任务栏按钮从不合并」互斥，二选一。还原时删除显式值、恢复系统默认。", OP, A, EX, "",
                Abs(D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarGlomLevel", 0, null))));
            L.Add(I(SYS, "sys_tray_all_icons", "任务栏", "始终显示所有托盘图标和通知", "系统托盘不再折叠图标。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "EnableAutoTray", 0, 1)));
            L.Add(I(SYS, "sys_no_shortcut_suffix", "桌面", "去掉快捷方式字样", "新建快捷方式不再带快捷方式后缀。", SF, A, EX, "",
                new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "link", "BINARY", "00000000", "1e000000")));
            L.Add(I(SYS, "sys_no_shortcut_arrow", "桌面", "去掉快捷方式箭头", "快捷方式图标不再显示小箭头。", OP, A, EX, "",
                S("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Shell Icons", "29", "%SystemRoot%\\System32\\shell32.dll,50", null)));
            L.Add(I(SYS, "sys_sysmain_delayed", "服务", "延迟启动 Superfetch 服务", "SysMain 改为自动延迟启动。与「禁用 SysMain」互斥，二选一。", OP, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\SysMain", "Start", 2, 2),
                D("HKLM", @"SYSTEM\CurrentControlSet\Services\SysMain", "DelayedAutoStart", 1, 0)));

            L.Add(Cmd(I(SECU, "sec_firewall_off", "防火墙", "关闭 Windows 防火墙", "关闭全部防火墙配置文件，安全性降低。", CA, A, IM, ""),
                "netsh.exe advfirewall set allprofiles state off", "netsh.exe advfirewall set allprofiles state on"));
            L.Add(Probe(Cmd(I(SECU, "sec_defender_off", "安全相关", "关闭 Defender 实时保护", "关闭 Defender 实时监控（Set-MpPreference 普通命令，并删除旧策略残留）。需先在 Windows 安全中心手动关闭篡改防护，否则不生效。还原时重新开启实时保护。", CA, A, IM, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender' -Name DisableAntiSpyware -ErrorAction SilentlyContinue; Remove-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Real-Time Protection' -Name DisableRealtimeMonitoring -ErrorAction SilentlyContinue; Set-MpPreference -DisableRealtimeMonitoring $true; $v=(Get-MpPreference).DisableRealtimeMonitoring; Write-Output ('DisableRealtimeMonitoring='+$v); if(-not $v){ Write-Output '未生效：请先在 Windows 安全中心手动关闭篡改防护'; exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Set-MpPreference -DisableRealtimeMonitoring $false; $v=(Get-MpPreference).DisableRealtimeMonitoring; Write-Output ('DisableRealtimeMonitoring='+$v); if($v){ exit 1 }; exit 0\""), "mp_rtp_off"));
            L.Add(Probe(Cmd(I(SECU, "sec_wu_service_off", "更新", "禁用 Windows 自动更新服务", "禁用 wuauserv 服务并立即停止，系统不再自动更新。注意及时手动打补丁。", CA, A, IM, ""),
                SvcOptCmd("wuauserv", 4, "stop"), SvcOptCmd("wuauserv", 3, "none")), "svc_opt:wuauserv:4:3"));
            L.Add(I(SECU, "sec_smartscreen_off", "应用防护", "关闭 SmartScreen 应用筛选器", "运行未知应用不再弹 SmartScreen 拦截。写普通配置键并删除旧策略残留，不再触发组织管理提示。还原时恢复提示。", CA, A, IM, "",
                S("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Off", "Prompt"),
                DelPolS("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen"),
                DelPolS("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControl"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControlEnabled"),
                DelPolS("HKCU", @"Software\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControl"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControlEnabled")));
            L.Add(I(SECU, "sec_no_auto_driver", "更新", "禁止系统自动安装驱动", "新设备不再自动联网搜驱动（SearchOrderConfig=0），设备元数据/制造商应用不再联网下载（设备安装设置普通配置键）。手动装驱动不受影响；新硬件需自己装驱动。还原时恢复默认。写普通配置键并删除旧策略残留，设备安装设置不再提示组织管理。注：Windows 更新质量更新里排除驱动只能策略实现，本项不含，更新仍可能推送驱动。", OP, A, RB, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching", "SearchOrderConfig", 0, 1),
                D("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Metadata", "PreventDeviceMetadataFromNetwork", 1, 0),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching", "SearchOrderConfig")));
            // 组策略「隐藏所有通知」对应普通键：安全中心通知镜像键
            // （非 Policies）+ 通知发送方开关（设置>系统>通知同款），
            // 不写 Policies 不触发组织提示；微软文档只记载 Policies
            // 键才真正隐藏全部通知，镜像键大概率不生效，实际靠
            // 发送方开关，关键警告能否拦住未证实，说明文案不夸大。
            // 旧策略残留一并删除，否则组策略页仍显示已启用、
            // 设置页提示组织管理。
            L.Add(I(SECU, "sec_hide_all_notifications", "安全相关", "隐藏所有通知", "关掉安全中心通知发送方开关（设置>系统>通知同款）并写安全中心通知普通键，尽量不弹安全中心通知；保护本身仍运行。注：组策略「隐藏所有通知」只有 Policies 键才完全生效，本项不写 Policies（避免组织管理提示），普通通知可拦，关键警告（如实时保护已关闭）可能仍会弹出，不能保证全部隐藏。删除旧策略残留。还原时恢复显示通知。", OP, A, IM, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows Defender Security Center\Notifications", "DisableNotifications", 1, 0),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Windows.Defender.SecurityCenter", "Enabled", 0, 1),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Windows.SystemToast.SecurityAndMaintenance", "Enabled", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender Security Center\Notifications", "DisableNotifications"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows Defender Security Center\Notifications", "DisableEnhancedNotifications"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows Defender Security Center\Notifications", "DisableNotifications"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows Defender Security Center\Notifications", "DisableEnhancedNotifications")));
            // 清理组织管理：清单与检测共用 OrgPolicy 定义。全部勾选后点应用，
            // 顺序为策略键（含本地组策略文件）-> Edge -> MDM，完成后注销/重启生效。
            L.Add(CmdT(I(ORG, "org_clean_policy", "组策略", "清理组策略组织", "删除 Policies 策略键（Microsoft 与其它厂商，含 WOW6432Node 与 CurrentVersion\\Policies 镜像）与本地组策略文件（Registry.pol 等），解除组织管理；已优化项自己写的策略值自动跳过保留。管理员删不掉的残留（如 Printers\\DriverRanking）自动攒批用 SYSTEM 计划任务兜底删除并回读验证，空骨架键算成功。受影响页：任务栏/开始菜单、搜索、应用（高级应用设置）、传递优化、查找我的设备、设备安装、Windows 更新、个性化、隐私等。不可逆，还原时不恢复。", CA, A, LO, ""),
                OrgPolicy.PolicyCleanCommand(), null, 600));
            L.Add(CmdT(I(ORG, "org_clean_edge_policy", "浏览器策略", "清理Edge组织", "删除 Edge 与 EdgeUpdate 策略键（含 WOW6432Node），解除浏览器组织管理；已优化项自己写的策略值自动跳过保留。受影响页：Edge 设置页组织提示。不可逆，还原时不恢复。", CA, A, LO, ""),
                OrgPolicy.EdgeCleanCommand(), null, 300));
            L.Add(CmdT(I(ORG, "org_clean_mdm", "组织登记", "清理MDM组织", "只删登记/策略子键：有效 MDM 登记（ProviderID/UPN）、PolicyManager\\current 策略（保留 providers/default 骨架与 knobs）、OMADM 账户、DMClient 登记 GUID、EnterpriseResourceManager 登记 GUID、WorkplaceJoin 租户与 EnterpriseMgmt 计划任务，绝不整键删系统骨架根（整键删会让 Windows 设置闪退）。不备份直接删，删不掉的取所有权重试并逐项回读，失败清单如实报告。已登记 MDM 的机器清理后可能失去组织应用/证书，域/MDM 会重新下发。受影响页：任务栏/开始菜单、搜索、应用、更新、隐私等各设置页组织提示。不可逆，还原时不恢复。", CA, A, LO, ""),
                OrgPolicy.MdmCleanCommand(), null, 900));


            L.Add(I(SYS, "sys_no_uac_shield", "桌面", "去除 UAC 小盾牌", "图标不再显示 UAC 盾牌覆盖标记。", OP, A, EX, "",
                S("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Shell Icons", "77", "%SystemRoot%\\System32\\shell32.dll,50", null)));
            L.Add(Probe(Cmd(I(SYS, "sys_no_troubleshoot_svc", "服务", "禁用疑难解答和系统诊断服务", "经服务控制管理器禁用诊断策略服务与诊断系统主机并立即停止（服务键受保护不直写注册表）。还原时 DPS 恢复自动并启动、诊断主机恢复手动。", OP, A, IM, ""),
                TroubleshootSvcCmd(true), TroubleshootSvcCmd(false)), "troubleshoot_svc_off"));


            L.Add(I(SYS, "sys_no_item_checkbox", "资源管理器", "移除所选项复选框", "文件前不再显示勾选框。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "AutoCheckSelect", 0, 1)));
            // 系统 cmd 右键项在 HKLM\...\Directory\shell\cmd，ACL
            // 受 TrustedInstaller 保护，管理员直写被拒（xi 日志）。
            // 改当前用户独立 verb（openCmdHere），不碰系统项；
            // Shift+右键时与系统项同名重复显示，属已知取舍。
            // 还原删除本项写入的值（空键残留不显示菜单）。
            L.Add(I(SYS, "sys_cmd_context_menu", "右键菜单", "显示右键命令提示符图标", "文件夹右键直接显示「在此处打开命令窗口」，不用按 Shift。写入当前用户右键项（系统项受保护无法直写），Shift+右键会与系统项重复显示。还原时删除该右键项。", OP, A, EX, "",
                S("HKCU", @"Software\Classes\Directory\shell\openCmdHere", "", "在此处打开命令窗口", null),
                S("HKCU", @"Software\Classes\Directory\shell\openCmdHere", "Icon", "cmd.exe", null),
                S("HKCU", @"Software\Classes\Directory\shell\openCmdHere\command", "", "cmd.exe /s /k pushd \"%V\"", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\openCmdHere", "", "在此处打开命令窗口", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\openCmdHere", "Icon", "cmd.exe", null),
                S("HKCU", @"Software\Classes\Directory\Background\shell\openCmdHere\command", "", "cmd.exe /s /k pushd \"%V\"", null)));
            L.Add(I(SYS, "sys_small_taskbar_icons", "任务栏", "使用小任务栏图标", "任务栏图标变小，高度变窄。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarSmallIcons", 1, 0),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarSi", 0, 1)));
            L.Add(I(SYS, "sys_no_transparency", "视觉效果", "关闭透明效果", "关闭窗口与任务栏的亚克力透明效果（辅助功能>视觉效果同名开关），低配机器更流畅。还原时恢复默认开启。", OP, A, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0, 1),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "DisableAcrylicBackgroundOnLogon")));
            L.Add(I(SYS, "sys_always_scrollbars", "视觉效果", "始终显示滚动条", "滚动条始终显示，不再自动隐藏（辅助功能>视觉效果同名开关）。还原时恢复默认自动隐藏，注销后完全生效。", SF, A, LO, "",
                D("HKCU", @"Control Panel\Accessibility", "DynamicScrollbars", 0, 1)));
            L.Add(I(SYS, "sys_no_animation", "视觉效果", "关闭动画效果", "关闭窗口最小化/最大化动画与任务栏动画（辅助功能>视觉效果同名开关），响应更干脆。还原时恢复默认开启，注销后完全生效。", OP, A, LO, "gaming",
                S("HKCU", @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", "1"),
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0, 1)));
            L.Add(I(SYS, "sys_open_maximized", "视觉效果", "以最大化方式打开应用", "新打开的应用窗口自动最大化（Win11 辅助功能>视觉效果同名开关，新版本系统才有此功能，旧版本写入无效果）。还原时恢复默认按上次大小打开。", OP, W11, IM, "",
                D("HKCU", @"Software\Microsoft\Accessibility", "MaximizeWindowsByDefault", 1, 0)));
            L.Add(I(SYS, "sys_notify_duration", "通知", "通知关闭时间延长到 10 秒", "通知横幅停留时间从默认 5 秒延长到 10 秒（辅助功能>视觉效果「在此时间后关闭通知」），不容易错过。还原时恢复默认 5 秒。", OP, A, IM, "",
                D("HKCU", @"Control Panel\Accessibility", "MessageDuration", 10, 5)));
            L.Add(I(SYS, "sys_ime_default_english", "输入法", "输入法默认模式设为英语", "微软拼音/五笔默认以英语模式启动，需要中文时按 Shift 切换（输入法设置>常规>默认模式）。还原时恢复默认中文模式。", OP, A, IM, "",
                D("HKCU", @"Software\Microsoft\InputMethod\Settings\CHS", "Default Mode", 1, 0)));
            L.Add(I(SYS, "sys_no_first_logon_anim", "登录", "禁用 Windows 10 首次登录动画", "新用户首次登录不再播放动画。", OP, W10, IM, "",
                D("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "EnableFirstLogonAnimation", 0, 1)));
            L.Add(I(SYS, "sys_hide_task_view", "任务栏", "隐藏 Windows 10 任务视图按钮", "任务栏不再显示任务视图按钮。", OP, W10, EX, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 0, 1)));
            L.Add(I(SYS, "sys_hide_security_center_icon", "任务栏", "关闭任务栏安全中心图标", "禁用安全中心托盘启动项（设置>应用>启动同款普通配置），下次登录不再显示盾牌图标，安全中心本身仍运行。还原时删除禁用标记恢复显示。并删除旧策略残留。", OP, A, LO, "",
                new RegEntry("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "SecurityHealth", "BINARY", "030000000000000000000000", null),
                DelPol("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "HideSCAHealth")));
            L.Add(CmdT(I(SYS, "sys_no_reserved_storage", "磁盘", "隐藏 Windows 10 系统保留空间", "关闭系统保留存储，释放约 7GB 空间。", OP, W10, IM, ""),
                "dism.exe /Online /Set-ReservedStorageState /State:Disabled",
                "dism.exe /Online /Set-ReservedStorageState /State:Enabled", 1800));
            L.Add(Irr(Cmd(I(SYS, "sys_remove_onedrive", "应用", "移除 OneDrive 安装", "卸载 OneDrive 并删除旧禁止策略残留（不写策略键，功能更新可能装回）。不可逆：还原不会自动装回 OneDrive，需手动重装。提权账户与桌面用户不同时卸载只作用于提权账户，桌面用户 OneDrive 仍在会如实报失败。", CA, A, IM, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); " + PsDesktopProfile() + "Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue; $ran=$false; foreach($p in @($env:SystemRoot+'\\SysWOW64\\OneDriveSetup.exe',$env:SystemRoot+'\\System32\\OneDriveSetup.exe')){ if(Test-Path $p){ $ran=$true; & $p /uninstall; if($LASTEXITCODE -ne 0){ $fail+=($p+' 卸载退出码 '+$LASTEXITCODE) } } }; if(-not $ran){ Write-Output '未找到 OneDriveSetup.exe（可能已卸载）' }; Remove-ItemProperty -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\OneDrive' -Name DisableFileSyncNGSC -ErrorAction SilentlyContinue; $exe=Join-Path $wtProf 'AppData\\Local\\Microsoft\\OneDrive\\OneDrive.exe'; if(Test-Path -LiteralPath $exe){ $fail+=('桌面用户 OneDrive 仍存在: '+$exe+'（提权账户与桌面用户不同时请以桌面用户身份卸载）') }; if(Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\OneDrive' -Name DisableFileSyncNGSC -ErrorAction SilentlyContinue){ $fail+=('禁止策略残留回读仍存在') }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"try{ if(Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\OneDrive' -Name DisableFileSyncNGSC -ErrorAction SilentlyContinue){ Remove-ItemProperty -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\OneDrive' -Name DisableFileSyncNGSC -ErrorAction Stop }; Write-Output '已删除旧禁止策略残留（OneDrive 需手动重装）'; exit 0 }catch{ Write-Output ('解除策略失败: '+$_.Exception.Message); exit 1 }\"")));
            // 只写本机已存在的驱动服务键：不存在的驱动建空键会冒充
            // 服务注册（OnlyIfKeyExists，状态/回读对缺键中性跳过）。
            L.Add(I(SYS, "sys_mergeide", "硬盘", "使用 MergeIDE 工具绕过硬盘控制接口检查", "AHCI/IDE 驱动设为开机启动，换主板/接口模式不蓝屏。只改本机已存在的驱动服务键，不存在的跳过不建空键。", CA, A, RB, "",
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\msahci", "Start", 0, 3)),
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\pciide", "Start", 0, 3)),
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\iaStorV", "Start", 0, 3)),
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\storahci", "Start", 0, 3))));
            L.Add(I(SYS, "sys_no_crash_reboot", "故障", "禁用系统故障时自动重启", "蓝屏时停留显示错误，不自动重启。", OP, A, IM, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\CrashControl", "AutoReboot", 0, 1)));
            L.Add(I(SYS, "sys_usb_power_off_remove", "USB", "安全移除后关闭 USB 设备", "安全删除硬件后切断 USB 设备电源。", OP, A, IM, "",
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\usbhub", "DisableOnSoftRemove", 1, 0)),
                Exist(D("HKLM", @"SYSTEM\CurrentControlSet\Services\usbstor", "DisableOnSoftRemove", 1, 0))));
            L.Add(Probe(Cmd(I(SYS, "sys_no_boot_autochk", "磁盘", "跳过开机磁盘自检", "所有固定磁盘开机不再自动 chkdsk 自检（chkntfs /x），异常关机后开机更快；磁盘真有错误也不会自动修，需手动 chkdsk 检查。还原时恢复默认自检。重启生效。", CA, A, RB, ""),
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$fail=@(); Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { chkntfs.exe /x $_.DeviceID | Out-Null; if($LASTEXITCODE -ne 0){ $fail+=($_.DeviceID+' 退出码 '+$LASTEXITCODE) } }; if($fail.Count -gt 0){ Write-Output ('失败: '+($fail -join '; ')); exit 1 }; exit 0\"",
                "chkntfs.exe /d"), "boot_autochk_off"));
            L.Add(Probe(Cmd(I(SYS, "sys_no_defrag_schedule", "磁盘", "关闭磁盘碎片整理计划", "禁用计划碎片整理任务。SSD 建议关（TRIM 仍可手动优化）；机械硬盘建议保留计划。还原时重新启用计划。与磁盘优化同名项为同一设置，二选一。", OP, A, IM, ""),
                "schtasks.exe /change /tn \"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\" /disable",
                "schtasks.exe /change /tn \"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\" /enable"), "defrag_schedule_off"));
            // 同 Catalog 搜索关闭联网结果：搜索要点/搜索历史等旧策略
            // 残留（EnableDynamicContentInWSB/DisableSearchHistory 等）
            // 存在就触发搜索权限页组织管理提示，须全删，普通键保持关闭。
            L.Add(I(SYS, "sys_no_search_ad", "搜索", "关闭搜索框广告", "关闭搜索框建议与 Bing 联网结果、搜索要点、搜索历史与云内容搜索，Win10/Win11 通用。还原时恢复默认。写普通配置键并删除旧策略残留；本地策略清完搜索页仍提示组织管理，多为微软账户云端/家庭管理，见组织清理页检测残留的搜索页专项。", SF, A, EX, "conservative",
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions"),
                DelPol("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions"),
                DelPol("HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchHistory"),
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
            L.Add(Probe(Cmd(I(SYS, "sys_no_search_index", "磁盘", "禁用索引服务", "禁用 Windows Search 索引服务并立即停止，减少后台磁盘占用；文件搜索变慢，隐私和安全性>搜索页索引状态显示未运行、可能显示组织管理提示（组织清理不会恢复服务）。还原时恢复自动并启动，提示随之消失。与磁盘优化「关闭磁盘索引服务」为同一设置，二选一。", OP, A, IM, ""),
                SvcOptCmd("WSearch", 4, "stop"), SvcOptCmd("WSearch", 2, "start")), "svc_opt:WSearch:4:2"));

            // ================= 磁盘优化 =================
            // 勾选=优化、点应用才执行；命令项无恢复命令的为不可逆，说明里标注。
            L.Add(Probe(Cmd(I(DISK, "disk_no_index", "索引与服务", "关闭磁盘索引服务", "禁用 Windows Search 索引服务并立即停止，减少后台磁盘占用；文件搜索变慢，隐私和安全性>搜索页索引状态显示未运行、可能显示组织管理提示（组织清理不会恢复服务）。与系统优化「禁用索引服务」为同一设置，二选一。还原时恢复自动并启动，提示随之消失。", OP, A, IM, ""),
                SvcOptCmd("WSearch", 4, "stop"), SvcOptCmd("WSearch", 2, "start")), "svc_opt:WSearch:4:2"));
            L.Add(I(DISK, "disk_no_8dot3", "文件系统", "关闭 8.3 短文件名创建", "新建文件不再生成 8.3 短文件名，减少目录项开销；老软件可能依赖短文件名。只影响新建文件，已有短文件名不删除。重启生效，还原时恢复默认（按卷）。", CA, A, RB, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisable8dot3NameCreation", 1, 2)));
            // 最后访问时间：0x80000003=系统托管禁用，0x80000002=系统托管启用（Win10 1803+/Win11，
            // 与 fsutil behavior set disablelastaccess 3/2 等效），这样未改过的机器状态显示为默认。
            L.Add(I(DISK, "disk_no_last_access", "文件系统", "关闭最后访问时间更新", "NTFS 不再更新文件最后访问时间，减少元数据写入，SSD 友好；依赖访问时间的备份软件注意。重启生效，还原时恢复系统托管启用。", OP, A, RB, "",
                new RegEntry("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", "DWORD", "2147483651", "2147483650")));
            L.Add(Cmd(I(DISK, "disk_no_defrag_schedule", "优化执行", "关闭磁盘碎片整理计划", "禁用计划碎片整理任务。SSD 建议关（TRIM 仍可手动优化）；机械硬盘建议保留计划。还原时重新启用计划。与系统优化同名项为同一设置，二选一。", OP, A, IM, ""),
                "schtasks.exe /change /tn \"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\" /disable",
                "schtasks.exe /change /tn \"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\" /enable"));
            L.Add(Cmd(I(DISK, "disk_trim_on", "优化执行", "启用 SSD TRIM", "fsutil 开启 NTFS 删除通知（TRIM），SSD 回收已删数据块、保持写入速度。已开启时重复执行无害。不可逆：本工具不提供关闭入口，还原时不会关闭 TRIM。", SF, A, IM, ""),
                "fsutil.exe behavior set DisableDeleteNotify 0", null));
            L.Add(CmdT(I(DISK, "disk_optimize_now", "优化执行", "立即优化系统盘", "对系统盘执行优化：SSD 做 TRIM 回收，机械硬盘做碎片整理。耗时较久，运行中不要关机。不可逆：执行后不能回滚。", OP, A, IM, ""),
                "defrag.exe %SystemDrive% /O /U", null, 3600));
            L.Add(Cmd(I(DISK, "disk_no_hibernate", "空间释放", "关闭休眠释放磁盘空间", "关闭休眠并删除 hiberfil.sys，释放数 GB；快速启动同时失效。已删除的休眠文件/休眠会话不可恢复，还原时可重新开启休眠（重新生成文件）。与响应/游戏/电源同名项为同一设置，二选一，不要重复勾选。", CA, A, IM, "",
                D("HKLM", @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled", 0, 1)),
                "powercfg.exe /hibernate off", "powercfg.exe /hibernate on"));
            L.Add(I(DISK, "disk_no_autorun", "安全", "禁用驱动器自动运行", "插入 U 盘/移动硬盘不自动运行程序，防病毒传播。写普通配置键并删除旧策略残留。还原时恢复默认。", SF, A, IM, "",
                D("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", "DisableAutoplay", 1, 0),
                DelPol("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun")));

            return L;
        }
    }
}
