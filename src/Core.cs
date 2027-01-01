using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;
using System.Security.AccessControl;

namespace WinTune
{
    public class SysInfo
    {
        public string ProductName = "Windows";
        public string DisplayVersion = "";
        public int Build;
        public string Edition = "";
        public bool Is64;
        public bool IsLaptop;
        public bool MachineKnown;
        public bool IsAdmin;
        public string UserSid = "";
        public string CurrentSid = "";
        public bool IsWin11 { get { return Build >= 22000; } }
        public string Summary
        {
            get
            {
                return ProductName + " " + DisplayVersion + " (" + Build + ") " + (Is64 ? "64位" : "32位")
                    + " · " + (MachineKnown ? (IsLaptop ? "笔记本" : "台式机") : "机型未知")
                    + " · " + (IsAdmin ? "管理员" : "非管理员");
            }
        }
    }

    public static class AppPaths
    {
        public static string BaseDir, ConfigDir, BackupDir, LogDir;
        public static bool Portable = true;
        public static void Init()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            BaseDir = exeDir;
            try
            {
                string probe = Path.Combine(exeDir, ".wintune_probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
            }
            catch
            {
                Portable = false;
                BaseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinTune");
            }
            string dataDir = Path.Combine(BaseDir, "WinTuneData");
            ConfigDir = Path.Combine(dataDir, "Config");
            BackupDir = Path.Combine(dataDir, "Backup");
            LogDir = Path.Combine(dataDir, "Logs");
            Directory.CreateDirectory(ConfigDir);
            Directory.CreateDirectory(BackupDir);
            Directory.CreateDirectory(LogDir);
            // 旧目录迁移只做一次：冲突文件按设计保留在旧目录，
            // 无标记时每次启动都递归枚举旧 Config/Backup/Logs 全树。
            string migratedMark = Path.Combine(dataDir, ".migrated");
            if (!File.Exists(migratedMark))
            {
                MigrateOld(Path.Combine(BaseDir, "Config"), ConfigDir);
                MigrateOld(Path.Combine(BaseDir, "Backup"), BackupDir);
                MigrateOld(Path.Combine(BaseDir, "Logs"), LogDir);
                try { File.WriteAllText(migratedMark, "1"); } catch { }
            }
        }
        static void MigrateOld(string oldDir, string newDir)
        {
            // 冲突保留不删：目标已有同名文件时旧文件留在原地（旧实现
            // 跳过移动后整目录递归删除，冲突的旧备份/配置被直接删掉）。
            // 逐文件迁移，单个失败不影响其余；最后只删已空的目录。
            try
            {
                if (!Directory.Exists(oldDir)) return;
                if ((File.GetAttributes(oldDir) & FileAttributes.ReparsePoint) != 0) return;
                List<string> migFiles = new List<string>();
                List<string> migDirs = new List<string>();
                Stack<string> migStack = new Stack<string>();
                migStack.Push(oldDir);
                while (migStack.Count > 0)
                {
                    string md = migStack.Pop();
                    try { migFiles.AddRange(Directory.GetFiles(md)); } catch { }
                    try
                    {
                        foreach (string sub in Directory.GetDirectories(md))
                        {
                            try { if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue; }
                            catch { continue; }
                            migDirs.Add(sub); migStack.Push(sub);
                        }
                    }
                    catch { }
                }
                foreach (string f in migFiles)
                {
                    try
                    {
                        string rel = f.Substring(oldDir.Length).TrimStart('\\', '/');
                        string dst = Path.Combine(newDir, rel);
                        if (File.Exists(dst)) continue; // 冲突：保留旧文件
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        File.Move(f, dst);
                    }
                    catch { /* 该文件留在旧目录，不删 */ }
                }
                // 自底向上只删空目录；还有冲突/失败文件的目录保留。
                string[] dirs = migDirs.ToArray();
                Array.Sort(dirs, delegate(string a, string b)
                { return b.Length.CompareTo(a.Length); });
                foreach (string d in dirs)
                {
                    try
                    {
                        if (Directory.GetFileSystemEntries(d).Length == 0)
                            Directory.Delete(d, false);
                    }
                    catch { }
                }
                try
                {
                    if (Directory.GetFileSystemEntries(oldDir).Length == 0)
                        Directory.Delete(oldDir, false);
                }
                catch { }
            }
            catch { }
        }
        public static string JournalFile { get { return Path.Combine(BackupDir, "journal.txt"); } }
    }

    public static class Logger
    {
        static object gate = new object();
        public static void Log(string msg)
        {
            // 命令全文/输出可能数十 KB（组织清理脚本），逐条落盘拖慢
            // 批量执行且日志膨胀：截断保留头尾关键信息。
            if (msg != null && msg.Length > 8000)
                msg = msg.Substring(0, 6000) + " …[日志截断 "
                    + (msg.Length - 8000) + " 字符]… "
                    + msg.Substring(msg.Length - 2000);
            try
            {
                lock (gate)
                {
                    string f = Path.Combine(AppPaths.LogDir, "WinTune-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
                    File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n", Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    public static class SysDetect
    {
        public static SysInfo Detect()
        {
            SysInfo s = new SysInfo();
            s.Is64 = Environment.Is64BitOperatingSystem;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k != null)
                    {
                        s.ProductName = Convert.ToString(k.GetValue("ProductName"));
                        s.DisplayVersion = Convert.ToString(k.GetValue("DisplayVersion"));
                        if (string.IsNullOrEmpty(s.DisplayVersion)) s.DisplayVersion = Convert.ToString(k.GetValue("ReleaseId"));
                        int b; int.TryParse(Convert.ToString(k.GetValue("CurrentBuildNumber")), out b);
                        s.Build = b;
                        s.Edition = Convert.ToString(k.GetValue("EditionID"));
                    }
                }
            }
            catch { }
            if (s.Build >= 22000 && s.ProductName.IndexOf("11") < 0)
                s.ProductName = s.ProductName.Replace("Windows 10", "Windows 11");
            try
            {
                WindowsPrincipal p = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                s.IsAdmin = p.IsInRole(WindowsBuiltInRole.Administrator);
                s.CurrentSid = WindowsIdentity.GetCurrent().User.Value;
            }
            catch { }
            s.UserSid = GetExplorerOwnerSid();
            if (string.IsNullOrEmpty(s.UserSid)) s.UserSid = s.CurrentSid;
            // Desktop user's hive must be loaded under HKEY_USERS, otherwise
            // every HKCU read would miss and report 未优化: fall back to the
            // current (elevated) account in that case.
            if (!string.IsNullOrEmpty(s.UserSid) && s.UserSid != s.CurrentSid)
            {
                try
                {
                    using (RegistryKey u = Registry.Users.OpenSubKey(s.UserSid, false))
                        if (u == null) s.UserSid = s.CurrentSid;
                }
                catch { s.UserSid = s.CurrentSid; }
            }
            // Machine type (battery/chassis WMI) is deferred: it only
            // affects the title text and DesktopOnly applicability, and
            // WMI cold queries delayed first window. MainForm runs
            // DetectMachine in background after Shown and refreshes.
            return s;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr token, int infoClass,
            IntPtr info, int length, out int needed);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet =
            System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
        static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr strSid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr p);

        static string GetExplorerOwnerSid()
        {
            // Prefer the explorer in our own session (multi-user / RDP:
            // the first explorer overall may belong to another desktop).
            // Native token read first: WMI Win32_Process enumeration +
            // GetOwnerSid per explorer was a visible chunk of startup.
            try
            {
                int mySession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
                foreach (System.Diagnostics.Process proc in
                    System.Diagnostics.Process.GetProcessesByName("explorer"))
                {
                    using (proc)
                    {
                        try
                        {
                            if (proc.SessionId != mySession) continue;
                            string sid = ProcessOwnerSid(proc.Id);
                            if (!string.IsNullOrEmpty(sid)) return sid;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            // Fallback: WMI (e.g. token access denied in odd sessions).
            try
            {
                int mySession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(
                    "SELECT ProcessId, SessionId FROM Win32_Process WHERE Name='explorer.exe'"))
                {
                    foreach (ManagementObject mo in q.Get())
                    {
                        ManagementBaseObject outParams = mo.InvokeMethod("GetOwnerSid", null, null);
                        if (outParams == null) continue;
                        string sid = Convert.ToString(outParams["Sid"]);
                        if (string.IsNullOrEmpty(sid)) continue;
                        int session = -1;
                        try { session = Convert.ToInt32(mo["SessionId"]); } catch { }
                        if (session == mySession) return sid;
                    }
                }
            }
            catch { }
            return "";
        }

        static string ProcessOwnerSid(int pid)
        {
            IntPtr process = OpenProcess(0x1000 /*QUERY_LIMITED*/, false, pid);
            if (process == IntPtr.Zero) return "";
            try
            {
                IntPtr token;
                if (!OpenProcessToken(process, 0x0008 /*TOKEN_QUERY*/, out token))
                    return "";
                try
                {
                    int needed;
                    GetTokenInformation(token, 1 /*TokenUser*/, IntPtr.Zero, 0, out needed);
                    if (needed <= 0) return "";
                    IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(needed);
                    try
                    {
                        if (!GetTokenInformation(token, 1, buf, needed, out needed))
                            return "";
                        IntPtr sidPtr = System.Runtime.InteropServices.Marshal.ReadIntPtr(buf);
                        IntPtr strPtr;
                        if (!ConvertSidToStringSid(sidPtr, out strPtr)) return "";
                        try
                        {
                            return System.Runtime.InteropServices.Marshal
                                .PtrToStringAuto(strPtr) ?? "";
                        }
                        finally { LocalFree(strPtr); }
                    }
                    finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        public static void DetectMachine(SysInfo s)
        {
            try
            {
                // Two WMI queries in parallel: startup waits for the slower
                // one instead of the sum (each can take ~100ms+ cold).
                bool hasBattery = false;
                int chassis = 0;
                using (System.Threading.ManualResetEvent done =
                    new System.Threading.ManualResetEvent(false))
                {
                    int[] remaining = new int[] { 2 };
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            using (ManagementObjectSearcher q = new ManagementObjectSearcher(
                                "SELECT * FROM Win32_Battery"))
                            {
                                foreach (ManagementObject mo in q.Get())
                                { hasBattery = true; break; }
                            }
                        }
                        catch { }
                        finally
                        {
                            if (System.Threading.Interlocked.Decrement(
                                ref remaining[0]) == 0) done.Set();
                        }
                    });
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            using (ManagementObjectSearcher q = new ManagementObjectSearcher(
                                "SELECT ChassisTypes FROM Win32_SystemEnclosure"))
                            {
                                foreach (ManagementObject mo in q.Get())
                                {
                                    ushort[] types = mo["ChassisTypes"] as ushort[];
                                    if (types != null && types.Length > 0) chassis = types[0];
                                }
                            }
                        }
                        catch { }
                        finally
                        {
                            if (System.Threading.Interlocked.Decrement(
                                ref remaining[0]) == 0) done.Set();
                        }
                    });
                    done.WaitOne();
                }
                // 8/9/10/11/12/14/18/21/30/31/32 = portable/laptop/tablet types
                int[] laptopTypes = new int[] { 8, 9, 10, 11, 12, 14, 18, 21, 30, 31, 32 };
                bool laptopChassis = Array.IndexOf(laptopTypes, chassis) >= 0;
                bool desktopChassis = Array.IndexOf(new int[] { 3, 4, 5, 6, 7, 15, 16, 35 }, chassis) >= 0;
            // UPS 也出现在 Win32_Battery：台式机箱不被电池翻案成笔记本
            s.IsLaptop = laptopChassis || (hasBattery && !desktopChassis);
                s.MachineKnown = chassis != 0 || hasBattery;
            }
            catch { }
        }
    }

    public static class Reg
    {
        public static SysInfo Sys;

        static RegistryKey BaseKey(string hive)
        {
            RegistryView view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
            if (hive == "HKLM") return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            if (hive == "HKCU")
            {
                if (Sys != null && !string.IsNullOrEmpty(Sys.UserSid) && Sys.UserSid != Sys.CurrentSid)
                    return RegistryKey.OpenBaseKey(RegistryHive.Users, view);
                return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            }
            throw new ArgumentException("未知注册表根: " + hive);
        }
        static string FullPath(string hive, string path)
        {
            if (hive == "HKCU" && Sys != null && !string.IsNullOrEmpty(Sys.UserSid) && Sys.UserSid != Sys.CurrentSid)
                return Sys.UserSid + "\\" + path;
            return path;
        }

        // ---- 强制删除：HKLM 下系统键归 TrustedInstaller 所有，管理员直接删
        // 会被 ACL 拒绝。先启用 SeTakeOwnershipPrivilege，递归取所有权并
        // 授予管理员完全控制，再删。删后回读，仍存在抛异常如实报告。 ----
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct TokenPrivileges { public int Count; public long Luid; public int Attr; }
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
            ref TokenPrivileges newState, int len, IntPtr prev, IntPtr retLen);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        static void EnableTakeOwnership()
        {
            try
            {
                IntPtr token;
                if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle,
                        0x0020 | 0x0008, out token)) return;
                try
                {
                    long luid;
                    if (!LookupPrivilegeValue(null, "SeTakeOwnershipPrivilege", out luid)) return;
                    TokenPrivileges tp = new TokenPrivileges();
                    tp.Count = 1; tp.Luid = luid; tp.Attr = 0x00000002; // SE_PRIVILEGE_ENABLED
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
                finally { CloseHandle(token); }
            }
            catch { }
        }

        static string OwnTree(RegistryKey baseKey, string path, int depth)
        {
            if (depth > 8) return null;
            string[] subs = null;
            try
            {
                using (RegistryKey k = baseKey.OpenSubKey(path,
                    RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.TakeOwnership | RegistryRights.ChangePermissions | RegistryRights.ReadKey))
                {
                    if (k == null) return "键不存在";
                    SecurityIdentifier admins = new SecurityIdentifier("S-1-5-32-544");
                    RegistrySecurity sec = k.GetAccessControl();
                    sec.SetOwner(admins);
                    k.SetAccessControl(sec);
                    sec = k.GetAccessControl();
                    sec.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    k.SetAccessControl(sec);
                    subs = k.GetSubKeyNames();
                }
            }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
            if (subs != null)
                foreach (string s in subs)
                {
                    string e = OwnTree(baseKey, path + "\\" + s, depth + 1);
                    if (e != null) return e;
                }
            return null;
        }

        public static bool SubKeyGone(string hive, string parentPath, string keyName)
        {
            try
            {
                using (RegistryKey parent = OpenKey(hive, parentPath, false))
                {
                    if (parent == null) return true;
                    using (RegistryKey k = parent.OpenSubKey(keyName, false))
                        return k == null;
                }
            }
            catch { return false; }
        }
        // 普通删除 + 取所有权重试，不走 SYSTEM。删不掉返回 false，
        // 调用方把多项攒成一批只起一次 SYSTEM 服务，避免每项等数秒。
        public static bool TryDeleteSubKeyTreeForce(string hive, string parentPath,
            string keyName, out string diag)
        {
            diag = "";
            try
            {
                using (RegistryKey parent = OpenExisting(hive, parentPath))
                {
                    if (parent == null) return true; // 父键不存在=已删，不反建残留
                    parent.DeleteSubKeyTree(keyName, false);
                }
                if (SubKeyGone(hive, parentPath, keyName)) return true;
                diag = "first delete no-op";
            }
            catch (Exception ex) { diag = ex.GetType().Name + ": " + ex.Message; }
            try
            {
                EnableTakeOwnership();
                string ownErr, ownParentErr;
                using (RegistryKey baseKey = BaseKey(hive))
                {
                    ownErr = OwnTree(baseKey, FullPath(hive, parentPath + "\\" + keyName), 0);
                    ownParentErr = OwnTree(baseKey, FullPath(hive, parentPath), 8);
                }
                diag += " own=" + (ownErr ?? "ok") + " parent=" + (ownParentErr ?? "ok");
                using (RegistryKey parent = OpenExisting(hive, parentPath))
                    if (parent != null) parent.DeleteSubKeyTree(keyName, false);
            }
            catch (Exception ex) { diag += " second=" + ex.GetType().Name + ": " + ex.Message; }
            return SubKeyGone(hive, parentPath, keyName);
        }
        // 一批系统键（TrustedInstaller ACL）只起一次 SYSTEM 服务统一删：
        // 100ms 轮询、先查后睡、整批最多等 15 秒，超时快速返回由调用方报失败，
        // 不再每项固定等 5 秒。targets 每项 {hive, parentPath, keyName}。
        public static string DeleteSubKeyTreesViaSystem(List<string[]> targets)
        {
            if (targets == null || targets.Count == 0) return "无待删项";
            string uid = Guid.NewGuid().ToString("N").Substring(0, 12);
            string tn = "WinTuneRegClean-" + uid;
            string sp = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.Windows), "Temp", tn + ".ps1");
            string rp = sp + ".result";
            StringBuilder sb = new StringBuilder();
            sb.Append("$ErrorActionPreference='Continue'\n");
            sb.Append("$sid=[System.Security.Principal.SecurityIdentifier]'S-1-5-32-544'\n");
            sb.Append("$RR=[System.Security.AccessControl.RegistryRights]\n");
            sb.Append("$rights=$RR::TakeOwnership -bor $RR::ChangePermissions -bor $RR::ReadKey\n");
            sb.Append("$rule=New-Object System.Security.AccessControl.RegistryAccessRule($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')\n");
            sb.Append("function OwnRec($h,$r,$d){try{$k=$h.OpenSubKey($r,2,$rights);if($null -eq $k){return};$subs=@();"
                + "try{$a=$k.GetAccessControl();$a.SetOwner($sid);$k.SetAccessControl($a);"
                + "$a=$k.GetAccessControl();$a.AddAccessRule($rule);$k.SetAccessControl($a);"
                + "$subs=@($k.GetSubKeyNames())}finally{$k.Close()};"
                + "if($d -lt 8){foreach($x in $subs){OwnRec $h ($r+'\\'+$x) ($d+1)}}}catch{}}\n");
            foreach (string[] t in targets)
            {
                // SYSTEM 下 HKCU 是 SYSTEM 的 profile，必须拼桌面用户 SID
                string userSid = Sys != null && !string.IsNullOrEmpty(Sys.UserSid)
                    ? Sys.UserSid : "";
                string full = t[0] == "HKLM"
                    ? "Registry::HKEY_LOCAL_MACHINE\\" + t[1] + "\\" + t[2]
                    : "Registry::HKEY_USERS\\" + userSid + "\\" + t[1] + "\\" + t[2];
                sb.Append("OwnRec ([Microsoft.Win32.Registry]::")
                  .Append(t[0] == "HKLM" ? "LocalMachine" : "Users")
                  .Append(") '").Append(((t[0] == "HKLM" ? "" : userSid + "\\")
                      + t[1] + "\\" + t[2]).Replace("'", "''")).Append("' 0\n");
                sb.Append("Remove-Item -LiteralPath '")
                  .Append(full.Replace("'", "''"))
                  .Append("' -Recurse -Force -ea SilentlyContinue\n");
            }
            sb.Append("'done' | Set-Content -LiteralPath '")
              .Append(rp.Replace("'", "''")).Append("' -Encoding ASCII\n");
            string diag = "";
            try
            {
                File.WriteAllText(sp, sb.ToString(), Encoding.ASCII);
                string outText;
                int rc = Runner.Run("sc.exe create " + tn
                    + " binPath= \"powershell.exe -NoProfile -ExecutionPolicy Bypass -File " + sp + "\""
                    + " type= own start= demand obj= LocalSystem", out outText, 10);
                diag = "create rc=" + rc;
                rc = Runner.Run("sc.exe start " + tn, out outText, 10);
                diag += " run rc=" + rc;
                // 先查后睡、100ms 一查、整批上限 15 秒
                for (int waited = 0; waited <= 15000; waited += 100)
                {
                    bool allGone = true;
                    foreach (string[] t in targets)
                        if (!SubKeyGone(t[0], t[1], t[2])) { allGone = false; break; }
                    if (allGone || File.Exists(rp)) break;
                    System.Threading.Thread.Sleep(100);
                }
                diag += File.Exists(rp) ? " script=done" : " script=超时未完成";
                Runner.Run("sc.exe delete " + tn, out outText, 10);
            }
            catch (Exception ex) { diag += " " + ex.GetType().Name + ": " + ex.Message; }
            try { File.Delete(sp); File.Delete(rp); } catch { }
            Logger.Log("SYSTEM 批量删除 " + targets.Count + " 项 " + diag);
            return diag;
        }
        public static void DeleteValueForce(string hive, string parentPath, string valueName)
        {
            try
            {
                using (RegistryKey parent = OpenExisting(hive, parentPath))
                {
                    if (parent == null) return;
                    parent.DeleteValue(valueName, false);
                }
            }
            catch
            {
                EnableTakeOwnership();
                // 只取父键所有权（depth=8 不递归子键）：删一个值不该
                // 把整棵子树的 ACL 全改成管理员完全控制。
                using (RegistryKey baseKey = BaseKey(hive))
                    OwnTree(baseKey, FullPath(hive, parentPath), 8);
                using (RegistryKey parent = OpenExisting(hive, parentPath))
                    if (parent != null) parent.DeleteValue(valueName, false);
            }
            // 回读确认：调用方据此计数，删后仍存在必须抛错，
            // 不能靠 DeleteValue 不抛异常就报删除成功。
            string nowValue, nowKind;
            if (TryReadTyped(new RegEntry(hive, parentPath, valueName,
                    "STRING", null, null), out nowValue, out nowKind))
                throw new Exception("删除后回读仍存在: " + hive + "\\"
                    + parentPath + "\\" + valueName);
        }

        // 只打开已存在的键（可写），不存在返回 null；删除路径专用
        public static RegistryKey OpenExisting(string hive, string path)
        {
            return BaseKey(hive).OpenSubKey(FullPath(hive, path), true);
        }
        public static RegistryKey OpenKey(string hive, string path, bool writable)
        {
            RegistryKey baseKey = BaseKey(hive);
            string full = FullPath(hive, path);
            return writable ? baseKey.CreateSubKey(full) : baseKey.OpenSubKey(full, false);
        }

        // returns string representation, null = absent. Throws on read failure
        // (access denied etc.) so callers never mistake failure for "absent".
        static readonly object AbsentSentinel = new object();

        public static string Read(RegEntry e)
        {
            string value, kind;
            return TryReadTyped(e, out value, out kind) ? value : null;
        }

        public static bool KeyExists(RegEntry e)
        {
            using (RegistryKey baseKey = BaseKey(e.Hive))
            using (RegistryKey k = baseKey.OpenSubKey(FullPath(e.Hive, e.Path), false))
                return k != null;
        }

        // true = value exists; value/kind then hold the actual registry type
        // (DWORD/QWORD/STRING/EXPAND_SZ/MULTI_SZ/BINARY). MULTI_SZ is encoded
        // length-prefixed ("2:ab1:c") so elements may contain any separator.
        // false = key or value genuinely absent. Read errors throw.
        public static bool TryReadTyped(RegEntry e, out string value, out string kind)
        {
            value = null; kind = null;
            using (RegistryKey baseKey = BaseKey(e.Hive))
            using (RegistryKey k = baseKey.OpenSubKey(FullPath(e.Hive, e.Path), false))
            {
                if (k == null) return false;
                // Sentinel default distinguishes absent from present-null
                // without enumerating every value name in the key (keys
                // with hundreds of values made list rebuilds crawl).
                object v = k.GetValue(e.Name, AbsentSentinel,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (object.ReferenceEquals(v, AbsentSentinel)) return false;
                RegistryValueKind vk = k.GetValueKind(e.Name);
                kind = KindName(vk);
                if (v == null) { value = ""; return true; }
                if (v is int) value = ((uint)(int)v).ToString();
                else if (v is long) value = ((ulong)(long)v).ToString();
                else if (v is byte[]) value = BitConverter.ToString((byte[])v).Replace("-", "");
                else if (v is string[]) value = EncodeMulti((string[])v);
                else value = Convert.ToString(v);
                return true;
            }
        }

        static string KindName(RegistryValueKind vk)
        {
            if (vk == RegistryValueKind.DWord) return "DWORD";
            if (vk == RegistryValueKind.QWord) return "QWORD";
            if (vk == RegistryValueKind.String) return "STRING";
            if (vk == RegistryValueKind.ExpandString) return "EXPAND_SZ";
            if (vk == RegistryValueKind.MultiString) return "MULTI_SZ";
            if (vk == RegistryValueKind.Binary) return "BINARY";
            return vk.ToString().ToUpperInvariant(); // None/Unknown: restore refuses these
        }

        static string EncodeMulti(string[] parts)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string part in parts)
            {
                string x = part ?? "";
                sb.Append(x.Length).Append(':').Append(x);
            }
            return sb.ToString();
        }
        static string[] DecodeMulti(string encoded)
        {
            List<string> parts = new List<string>();
            int i = 0;
            while (i < encoded.Length)
            {
                int colon = encoded.IndexOf(':', i);
                int len;
                if (colon < 0 || !int.TryParse(encoded.Substring(i, colon - i), out len) || len < 0
                    || colon + 1 + len > encoded.Length)
                    throw new FormatException("MULTI_SZ 编码损坏: " + encoded);
                parts.Add(encoded.Substring(colon + 1, len));
                i = colon + 1 + len;
            }
            return parts.ToArray();
        }

        public static void Write(RegEntry e, string value)
        {
            WriteInternal(e, value, e.Kind, true);
        }

        // Restore path: write exactly the recorded original type, no upgrading.
        public static void WriteTyped(RegEntry e, string value, string kind)
        {
            WriteInternal(e, value, kind, false);
        }

        static void WriteInternal(RegEntry e, string value, string kind, bool preserveExisting)
        {
            string writtenKind = null;
            string writtenValue = null;
            using (RegistryKey baseKey = BaseKey(e.Hive))
            {
                string path = FullPath(e.Hive, e.Path);
                if (value == null)
                {
                    using (RegistryKey k = baseKey.OpenSubKey(path, true))
                    {
                        if (k != null) k.DeleteValue(e.Name, false);
                    }
                }
                else if (e.OnlyIfKeyExists)
                {
                    // 驱动服务键等：键不存在说明该驱动/服务本机没有，
                    // 跳过不建空服务键（建了会冒充服务注册）。
                    using (RegistryKey probe = baseKey.OpenSubKey(path, false))
                        if (probe == null) return;
                    writtenKind = WriteValue(baseKey, path, e, value, kind,
                        preserveExisting, out writtenValue);
                }
                else
                {
                    writtenKind = WriteValue(baseKey, path, e, value, kind,
                        preserveExisting, out writtenValue);
                }
            }
            // 写后回读：SetValue/DeleteValue 不抛异常不等于生效
            // （策略即时改写、重定向、权限半拒都可能假成功）。
            // 所有调用方（优化/还原/回滚/已知文件夹同步）统一受益。
            string nowValue, nowKind;
            bool exists = TryReadTyped(e, out nowValue, out nowKind);
            if (value == null)
            {
                if (exists)
                    throw new Exception("注册表删除后回读仍存在: " + e.Hive
                        + "\\" + e.Path + "\\" + e.Name);
                return;
            }
            if (!exists
                || !string.Equals(nowKind, writtenKind,
                    StringComparison.OrdinalIgnoreCase)
                || !Eq(nowValue, writtenValue, writtenKind))
                throw new Exception("注册表写入回读不一致: " + e.Hive + "\\"
                    + e.Path + "\\" + e.Name + " 当前="
                    + (exists ? nowValue + "/" + nowKind : "<不存在>")
                    + " 应为=" + writtenValue + "/" + writtenKind);
        }

        // 实际写入，返回最终类型；writtenValue 为回读应比较的
        // 规范形（MULTI_SZ 为长度前缀编码，与 TryReadTyped 一致）。
        static string WriteValue(RegistryKey baseKey, string path, RegEntry e,
            string value, string kind, bool preserveExisting,
            out string writtenValue)
        {
            writtenValue = value;
            using (RegistryKey k = baseKey.CreateSubKey(path))
            {
                string useKind = (kind ?? "STRING").ToUpperInvariant();
                if (preserveExisting)
                {
                    // Catalog STRING/DWORD must not downgrade an existing
                    // EXPAND_SZ/MULTI_SZ/QWORD (e.g. %SystemRoot% paths).
                    // 类型读失败不吞：吞了会静默降级类型写坏原值，
                    // 抛错由上层回滚如实报告。
                    object curVal = k.GetValue(e.Name, AbsentSentinel,
                        RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (!object.ReferenceEquals(curVal, AbsentSentinel))
                    {
                        RegistryValueKind cur = k.GetValueKind(e.Name);
                        if (useKind == "STRING" && cur == RegistryValueKind.ExpandString) useKind = "EXPAND_SZ";
                        else if (useKind == "STRING" && cur == RegistryValueKind.MultiString) useKind = "MULTI_SZ";
                        else if (useKind == "DWORD" && cur == RegistryValueKind.QWord) useKind = "QWORD";
                    }
                }
                if (useKind == "DWORD")
                {
                    long n = long.Parse(value);
                    k.SetValue(e.Name, unchecked((int)(uint)n), RegistryValueKind.DWord);
                }
                else if (useKind == "QWORD")
                {
                    ulong n;
                    if (!ulong.TryParse(value, out n)) n = unchecked((ulong)long.Parse(value));
                    k.SetValue(e.Name, unchecked((long)n), RegistryValueKind.QWord);
                }
                else if (useKind == "BINARY")
                {
                    k.SetValue(e.Name, HexToBytes(value), RegistryValueKind.Binary);
                }
                else if (useKind == "EXPAND_SZ")
                {
                    k.SetValue(e.Name, value, RegistryValueKind.ExpandString);
                }
                else if (useKind == "MULTI_SZ")
                {
                    // Preserve-existing STRING->MULTI_SZ: value is one element,
                    // not length-prefixed; only typed restore passes encoding.
                    string[] parts = preserveExisting && (kind ?? "").ToUpperInvariant() == "STRING"
                        ? new string[] { value } : DecodeMulti(value);
                    writtenValue = EncodeMulti(parts);
                    k.SetValue(e.Name, parts, RegistryValueKind.MultiString);
                }
                else if (useKind == "STRING")
                {
                    k.SetValue(e.Name, value, RegistryValueKind.String);
                }
                else
                {
                    throw new NotSupportedException("不支持的注册表类型: " + kind
                        + "（" + e.Hive + "\\" + e.Path + "\\" + e.Name + "）");
                }
                return useKind;
            }
        }

        static byte[] HexToBytes(string hex)
        {
            hex = hex.Replace(" ", "").Replace("-", "");
            if (hex.Length % 2 != 0) throw new FormatException("BINARY 十六进制长度为奇数: " + hex);
            byte[] b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        // Applicable depends only on Sys (fixed at startup) + item fields:
        // cache per item; list rebuild/count/pending used to re-derive it
        // for every item several times per refresh.
        static readonly Dictionary<TuneItem, string> ApplicableCache =
            new Dictionary<TuneItem, string>();

        public static bool Applicable(TuneItem t, out string reason)
        {
            lock (ApplicableCache)
            {
                if (ApplicableCache.TryGetValue(t, out reason))
                    return reason.Length == 0;
            }
            reason = "";
            if (t.Os == OsScope.Win10 && Sys.IsWin11) reason = "仅 Windows 10";
            else if (t.Os == OsScope.Win11 && !Sys.IsWin11) reason = "仅 Windows 11";
            else if (t.MinBuild > 0 && Sys.Build < t.MinBuild) reason = "需内部版本 " + t.MinBuild + "+";
            else if (t.MaxBuild > 0 && Sys.Build > t.MaxBuild) reason = "内部版本过高";
            else if (t.DesktopOnly && Sys.MachineKnown && Sys.IsLaptop) reason = "仅台式机";
            // DesktopOnly verdict may change when deferred machine
            // detection lands; don't cache it before then.
            if (!t.DesktopOnly || Sys.MachineKnown)
                lock (ApplicableCache) ApplicableCache[t] = reason;
            return reason.Length == 0;
        }

        // 已优化 / 默认 / 自定义
        // Per-entry classification, then combine:
        //  absent value = system default behavior (counts 默认, or 已优化
        //  when AbsentOptimized / optimized means delete);
        //  Optimized==Default entries are neutral unless set to something
        //  else (e.g. EnableLUA=1 alongside ConsentPromptBehaviorAdmin);
        //  explicit opposite boolean with no recorded default = 默认
        //  (policy value 0 when optimized is 1, and vice versa);
        //  multi-value: EVERY entry must be at its optimized state
        //  (neutral Optimized==Default entries at that value or absent)
        //  to read 已优化; partial (incl. former DetectAny / half-rule)
        //  is 自定义, read failure is 未知. Verify was already strict;
        //  display now matches it instead of假已优化 on a subset.
        public static string State(TuneItem t)
        {
            // Items with a probe use it even when they have registry
            // entries: the probe knows absent-value defaults and
            // alternate locations (e.g. guest-auth policy key) that
            // per-entry classification cannot express.
            if (!string.IsNullOrEmpty(t.StateProbe))
            {
                string probed = CmdState.State(t);
                if (probed != null) return probed;
                // 探针读不到 != 一次性/默认：显示未知，Verify 也会失败，
                // 不再回退逐条注册表判定（语义不同，会假已优化）。
                return "未知";
            }
            else if (t.Entries.Count == 0) return "可执行";
            int opt = 0, def = 0, other = 0, unknown = 0, neutralOpt = 0;
            foreach (RegEntry e in t.Entries)
            {
                // OnlyIfKeyExists 条目键不存在 = 本机无此驱动/服务，
                // 中性不计（既不算已优化也不挡默认判定）。
                if (e.OnlyIfKeyExists)
                {
                    try { if (!KeyExists(e)) continue; }
                    catch { unknown++; continue; }
                }
                string cur = null;
                try { cur = Read(e); }
                catch { unknown++; continue; }
                bool sameOptDef = e.Optimized != null && e.Default != null
                    && Eq(e.Optimized, e.Default, e.Kind);
                if (cur == null)
                {
                    if (e.CleanupOnly) { /* residue absent: neutral */ }
                    else if (e.Optimized == null && e.Default != null) opt++;
                    else if (e.AbsentOptimized) opt++;
                    else def++; // 缺失未必=优化值，不算到位
                    continue;
                }
                if (Eq(cur, e.Optimized, e.Kind))
                {
                    if (sameOptDef) neutralOpt++; else opt++;
                    continue;
                }
                if (e.Default != null && Eq(cur, e.Default, e.Kind)) { def++; continue; }
                if (e.Default == null && IsOppositeBool(cur, e.Optimized)) { def++; continue; }
                other++;
            }
            if (unknown > 0) return "未知"; // 读失败不猜状态
            if (other == 0 && def == 0 && opt + neutralOpt > 0) return "已优化";
            // 中性条目不挡默认判定（还原后优化=默认的条目仍在位）
            if (opt == 0 && other == 0) return "默认";
            return "自定义";
        }
        static bool IsOppositeBool(string cur, string optimized)
        {
            long c, o;
            if (!long.TryParse((cur ?? "").Trim(), out c)) return false;
            if (!long.TryParse((optimized ?? "").Trim(), out o)) return false;
            return (o == 1 && c == 0) || (o == 0 && c == 1);
        }
        static bool Eq(string a, string b, string kind)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            string k = (kind ?? "").ToUpperInvariant();
            if (k == "DWORD")
            {
                long x, y;
                if (long.TryParse(a, out x) && long.TryParse(b, out y)) return (uint)x == (uint)y;
                return false;
            }
            if (k == "QWORD")
            {
                ulong x, y;
                if (ulong.TryParse(a, out x) && ulong.TryParse(b, out y)) return x == y;
                return false;
            }
            if (k == "BINARY")
            {
                // 按字节比：00 != 00000000，旧数值比较会误判已优化。
                string na = a.Replace(" ", "").Replace("-", "").ToUpperInvariant();
                string nb = b.Replace(" ", "").Replace("-", "").ToUpperInvariant();
                return na.Length == nb.Length
                    && string.Equals(na, nb, StringComparison.Ordinal);
            }
            // 纯数字 STRING（MinAnimate "0" 等可能被写成 DWORD/带填充）
            // 按数值比；其余 STRING 大小写敏感（hh:mm:ss != HH:mm:ss）。
            long nx, ny;
            if (long.TryParse(a.Trim(), out nx) && long.TryParse(b.Trim(), out ny)
                && IsNumericText(a) && IsNumericText(b)) return nx == ny;
            if (k == "STRING" || k == "EXPAND_SZ")
                return string.Equals(a, b, StringComparison.Ordinal);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        static bool IsNumericText(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0) return false;
            int i = (s[0] == '-' || s[0] == '+') ? 1 : 0;
            if (i >= s.Length) return false;
            for (; i < s.Length; i++) if (!char.IsDigit(s[i])) return false;
            return true;
        }
        public static bool EqPublic(string a, string b, string kind) { return Eq(a, b, kind); }
    }

    public class BackupRecord
    {
        public string ItemId, ItemName, Hive, Path, Name, Kind, Original; // Original null = absent
    }

    public static class Backup
    {
        static string Esc(string s)
        {
            if (s == null) return "<absent>";
            // Escape '<' too, so a literal "<absent>" value encodes as
            // "\<absent>" and never collides with the absent sentinel.
            return s.Replace("\\", "\\\\").Replace("<", "\\<")
                    .Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
        }
        static string Unesc(string s)
        {
            if (s == "<absent>") return null;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    if (n == 't') sb.Append('\t');
                    else if (n == 'r') sb.Append('\r');
                    else if (n == 'n') sb.Append('\n');
                    else sb.Append(n);
                }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }

        public static List<BackupRecord> Capture(List<TuneItem> items)
        {
            List<BackupRecord> recs = new List<BackupRecord>();
            foreach (TuneItem t in items)
                foreach (RegEntry e in t.Entries)
                {
                    BackupRecord r = new BackupRecord();
                    r.ItemId = t.Id; r.ItemName = t.Name; r.Hive = e.Hive; r.Path = e.Path;
                    r.Name = e.Name; r.Kind = e.Kind;
                    try
                    {
                        string value, actualKind;
                        if (Reg.TryReadTyped(e, out value, out actualKind))
                        {
                            r.Original = value;
                            r.Kind = actualKind; // restore original type, not catalog type
                        }
                        else r.Original = null; // genuinely absent
                    }
                    catch (Exception ex)
                    {
                        // Never treat a read failure as "absent": rollback would
                        // delete a value that actually existed. Abort the apply.
                        Logger.Log("备份读取失败，已中止 " + t.Name + " " + e.Hive + "\\" + e.Path + "\\" + e.Name + " : " + ex.Message);
                        throw new Exception("备份读取注册表失败，已中止应用：「" + t.Name + "」"
                            + e.Hive + "\\" + e.Path + "\\" + e.Name + "：" + ex.Message, ex);
                    }
                    recs.Add(r);
                }
            return recs;
        }

        public static void Save(List<BackupRecord> recs, string file, string note)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# WinTune backup " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + note);
            foreach (BackupRecord r in recs)
                sb.AppendLine(string.Join("\t", new string[] {
                    Esc(r.ItemId), Esc(r.ItemName), Esc(r.Hive), Esc(r.Path), Esc(r.Name), Esc(r.Kind), Esc(r.Original) }));
            // Atomic write: temp file in same directory + replace, so a crash
            // or power loss never leaves a half-written backup/journal.
            string dir = Path.GetDirectoryName(Path.GetFullPath(file));
            Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir, Path.GetFileName(file) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
                using (FileStream fs = new FileStream(tmp, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true); // 真落盘，断电不半写
                }
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        public static List<BackupRecord> Load(string file)
        {
            List<BackupRecord> recs = new List<BackupRecord>();
            foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
            {
                if (line.StartsWith("#") || line.Trim().Length == 0) continue;
                string[] p = line.Split('\t');
                if (p.Length != 7)
                    throw new InvalidDataException("备份/事务日志损坏（字段数 "
                        + p.Length + "，应为 7）: " + line);
                BackupRecord r = new BackupRecord();
                r.ItemId = Unesc(p[0]); r.ItemName = Unesc(p[1]); r.Hive = Unesc(p[2]);
                r.Path = Unesc(p[3]); r.Name = Unesc(p[4]); r.Kind = Unesc(p[5]); r.Original = Unesc(p[6]);
                recs.Add(r);
            }
            return recs;
        }

        // returns number of failures
        public static int Restore(List<BackupRecord> recs)
        {
            int fail = 0;
            foreach (BackupRecord r in recs)
            {
                try
                {
                    RegEntry e = new RegEntry(r.Hive, r.Path, r.Name, r.Kind, null, null);
                    // Original null = was absent, delete; otherwise restore
                    // with the recorded original registry type.
                    Reg.WriteTyped(e, r.Original, r.Kind);
                    // 回读确认：策略即时改写/权限问题不能报成功。
                    string nowValue, nowKind;
                    bool exists = Reg.TryReadTyped(e, out nowValue, out nowKind);
                    if (r.Original == null)
                    {
                        if (exists) throw new Exception("回读仍存在（应已删除）");
                    }
                    else if (!exists
                        || !string.Equals(nowValue, r.Original, StringComparison.Ordinal)
                        || !string.Equals(nowKind, r.Kind, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("回读不一致（当前 "
                            + (exists ? nowValue + "/" + nowKind : "<不存在>")
                            + "，应为 " + r.Original + "/" + r.Kind + "）");
                }
                catch (Exception ex)
                {
                    fail++;
                    Logger.Log("回滚失败 " + r.ItemName + " " + r.Hive + "\\" + r.Path + " : " + ex.Message);
                }
            }
            return fail;
        }

        public static string NewBackupFile(string tag)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + tag;
            string dir = Path.Combine(AppPaths.BackupDir, stamp);
            for (int i = 2; Directory.Exists(dir); i++)
                dir = Path.Combine(AppPaths.BackupDir, stamp + "-" + i);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "backup.txt");
        }
    }

    public static class Profile
    {
        public static void Save(string file, string name, List<string> ids)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            string escName = (name ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
            sb.AppendLine("  \"name\": \"" + escName + "\",");
            sb.AppendLine("  \"tool\": \"WinTune\", \"version\": 1,");
            sb.Append("  \"items\": [");
            for (int i = 0; i < ids.Count; i++)
                sb.Append((i > 0 ? ", " : "") + "\""
                    + (ids[i] ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")
                    + "\"");
            sb.AppendLine("]");
            sb.AppendLine("}");
            // 原子写：崩溃/断电不留半截配置文件
            string dir = Path.GetDirectoryName(Path.GetFullPath(file));
            Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir,
                Path.GetFileName(file) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
        public static List<string> Load(string file)
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            List<string> ids = new List<string>();
            int start = text.IndexOf("\"items\"");
            if (start < 0) return ids;
            int lb = text.IndexOf('[', start);
            if (lb < 0) return ids;
            int rb = text.IndexOf(']', lb);
            if (rb < 0) return ids;
            string inner = text.Substring(lb + 1, rb - lb - 1);
            foreach (string part in inner.Split(','))
            {
                string id = part.Trim().Trim('"');
                if (id.Length > 0) ids.Add(id);
            }
            return ids;
        }
    }

    public static class Hardware
    {
        static List<Dictionary<string, object>> Query(string wql)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(wql))
                {
                    foreach (ManagementObject mo in q.Get())
                    {
                        Dictionary<string, object> d = new Dictionary<string, object>();
                        foreach (PropertyData p in mo.Properties) d[p.Name] = p.Value;
                        rows.Add(d);
                    }
                }
            }
            catch { }
            return rows;
        }
        static string S(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null) return Convert.ToString(v).Trim();
            return "";
        }
        static long L(Dictionary<string, object> d, string key)
        {
            object v; long n;
            if (d.TryGetValue(key, out v) && v != null && long.TryParse(Convert.ToString(v), out n)) return n;
            return 0;
        }
        public static string GB(long bytes)
        {
            if (bytes <= 0) return "-";
            double g = bytes / 1073741824.0;
            return g >= 100 ? g.ToString("0") + " GB" : g.ToString("0.0") + " GB";
        }
        static string WmiDate(string s)
        {
            try { return ManagementDateTimeConverter.ToDateTime(s).ToString("yyyy-MM-dd"); }
            catch { return s; }
        }

        // returns label/value pairs for the home page
        public static List<string[]> Collect(SysInfo sys)
        {
            List<string[]> rows = new List<string[]>();
            Action<string, string> add = delegate(string k, string v)
            { if (!string.IsNullOrEmpty(v)) rows.Add(new string[] { k, v }); };

            add("操作系统", sys.Summary);
            add("计算机名 / 用户", Environment.MachineName + " / " + Environment.UserName);
            foreach (Dictionary<string, object> d in Query("SELECT Manufacturer, Model, TotalPhysicalMemory FROM Win32_ComputerSystem"))
            {
                string m = (S(d, "Manufacturer") + " " + S(d, "Model")).Trim();
                if (m.Length > 0 && m.IndexOf("To Be Filled", StringComparison.OrdinalIgnoreCase) < 0)
                    add("整机型号", m);
            }
            foreach (Dictionary<string, object> d in Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor"))
            {
                string v = S(d, "Name");
                long cores = L(d, "NumberOfCores"), threads = L(d, "NumberOfLogicalProcessors"), mhz = L(d, "MaxClockSpeed");
                List<string> cpuParts = new List<string>();
                if (cores > 0) cpuParts.Add(cores + " 核");
                if (threads > 0) cpuParts.Add(threads + " 线程");
                if (mhz > 0) cpuParts.Add((mhz / 1000.0).ToString("0.00") + " GHz");
                if (cpuParts.Count > 0)
                    v += "（" + string.Join(" / ", cpuParts.ToArray()) + "）";
                add("处理器 CPU", v);
            }
            long memTotal = 0; int memCount = 0; long memSpeed = 0;
            foreach (Dictionary<string, object> d in Query("SELECT Capacity, Speed FROM Win32_PhysicalMemory"))
            {
                memTotal += L(d, "Capacity"); memCount++;
                if (L(d, "Speed") > 0) memSpeed = L(d, "Speed");
            }
            if (memTotal > 0)
                add("内存 RAM", GB(memTotal) + "（" + memCount + " 条" + (memSpeed > 0 ? "，" + memSpeed + " MT/s" : "") + "）");
            foreach (Dictionary<string, object> d in Query("SELECT Name, AdapterRAM, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate, DriverVersion FROM Win32_VideoController"))
            {
                string v = S(d, "Name");
                long ram = L(d, "AdapterRAM");
                if (ram > 0) v += "（显存 " + GB(ram) + (ram >= 4293918720L ? "，实际可能更大" : "") + "）";
                add("显卡 GPU", v);
                long w = L(d, "CurrentHorizontalResolution"), h = L(d, "CurrentVerticalResolution"), hz = L(d, "CurrentRefreshRate");
                if (w > 0 && h > 0)
                    add("显示器", w + " × " + h + (hz > 0 ? " @ " + hz + " Hz" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
            {
                string m = (S(d, "Manufacturer") + " " + S(d, "Product")).Trim();
                if (m.Length > 0) add("主板", m);
            }
            foreach (Dictionary<string, object> d in Query("SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"))
            {
                string bios = S(d, "SMBIOSBIOSVersion"), biosDate = WmiDate(S(d, "ReleaseDate"));
                if (bios.Length > 0) add("BIOS", bios + (biosDate.Length > 0 ? "（" + biosDate + "）" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT Model, Size, InterfaceType FROM Win32_DiskDrive"))
            {
                string model = S(d, "Model"); if (model.Length == 0) continue;
                List<string> dp = new List<string>();
                if (L(d, "Size") > 0) dp.Add(GB(L(d, "Size")));
                if (S(d, "InterfaceType").Length > 0) dp.Add(S(d, "InterfaceType"));
                add("硬盘", model + (dp.Count > 0 ? "（" + string.Join("，", dp.ToArray()) + "）" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT DeviceID, Size, FreeSpace, FileSystem FROM Win32_LogicalDisk WHERE DriveType=3"))
            {
                if (S(d, "DeviceID").Length == 0 || L(d, "Size") <= 0) continue;
                add("分区 " + S(d, "DeviceID"), "共 " + GB(L(d, "Size")) + "，可用 " + GB(L(d, "FreeSpace"))
                    + (S(d, "FileSystem").Length > 0 ? "（" + S(d, "FileSystem") + "）" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT Description, IPAddress, MACAddress FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled=TRUE"))
            {
                string ip = "";
                object v;
                if (d.TryGetValue("IPAddress", out v) && v is string[])
                {
                    foreach (string a in (string[])v)
                        if (a.IndexOf(':') < 0) { ip = a; break; }
                }
                add("网卡", S(d, "Description") + (ip.Length > 0 ? "（" + ip + "）" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery"))
            {
                long pct = L(d, "EstimatedChargeRemaining");
                if (pct > 0) add("电池", pct + "%" + (L(d, "BatteryStatus") == 2 ? "（充电中/已接电源）" : ""));
            }
            foreach (Dictionary<string, object> d in Query("SELECT InstallDate, LastBootUpTime FROM Win32_OperatingSystem"))
            {
                add("系统安装日期", WmiDate(S(d, "InstallDate")));
                try
                {
                    DateTime boot = ManagementDateTimeConverter.ToDateTime(S(d, "LastBootUpTime"));
                    TimeSpan up = DateTime.Now - boot;
                    add("本次开机", boot.ToString("yyyy-MM-dd HH:mm") + "（已运行 "
                        + (up.Days > 0 ? up.Days + " 天 " : "") + up.Hours + " 小时 " + up.Minutes + " 分）");
                }
                catch { }
            }
            return rows;
        }
    }

    public static class Runner
    {
        static string Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            // strict UTF-8 first, fall back to GBK (936) for legacy console tools
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch
            {
                try { return Encoding.GetEncoding(936).GetString(bytes); }
                catch { return Encoding.Default.GetString(bytes); }
            }
        }
        static byte[] ReadAll(System.IO.Stream s)
        {
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        // runs via cmd.exe /c with UTF-8 console, returns exit code
        public static int Run(string command, out string output) { return Run(command, out output, 120); }
        public static bool IsDism(string command)
        {
            // 只认命令开头就是 dism：PS 脚本字符串里出现 & dism 字面量
            // 不能把普通命令误判 DISM（3010 跳过回读/超时不强杀）。
            return System.Text.RegularExpressions.Regex.IsMatch(command ?? "",
                @"^\s*dism(\.exe)?\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        // cmd /c 整条命令行有 8191 字符上限（组织清理脚本已超，
        // 实测报「命令行太长」两项全失败）。超长 PowerShell -Command
        // 在执行时落临时 .ps1 改走 -File，命令行只剩短路径；
        // 脚本内容与退出码不变，执行完删临时文件。
        static string PrepareCommand(string command, out string tempScript)
        {
            tempScript = null;
            if (command == null || command.Length <= 7500) return command;
            System.Text.RegularExpressions.Match m =
                System.Text.RegularExpressions.Regex.Match(command,
                    @"^\s*powershell(?:\.exe)?(?:\s+(?<flags>.*?))?\s+-Command\s+""(?<script>.*)""\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase
                    | System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success)
            {
                // 超 cmd 上限又拆不了：原样执行只会报「命令行太长」
                // 甚至截断后误执行，fail-closed 直接报错不执行。
                if (command.Length > 8000)
                    throw new InvalidOperationException(
                        "命令过长（" + command.Length + " 字符）且无法改走临时脚本，已中止未执行");
                return command;
            }
            string flags = m.Groups["flags"].Value.Trim();
            string script = m.Groups["script"].Value;
            if (script.Trim().Length == 0) return command;
            // 参数只接受普通开关，避免把复合命令误拆
            if (!System.Text.RegularExpressions.Regex.IsMatch(flags,
                    @"^[A-Za-z0-9 _\.\-]*$")) return command;
            if (flags.IndexOf("-File", StringComparison.OrdinalIgnoreCase) >= 0
                || flags.IndexOf("-EncodedCommand",
                    StringComparison.OrdinalIgnoreCase) >= 0) return command;
            try
            {
                string file = Path.Combine(Path.GetTempPath(),
                    "WinTune-ps-" + Guid.NewGuid().ToString("N").Substring(0, 12)
                    + ".ps1");
                // UTF8 带 BOM：PowerShell 5.1 才能正确读中文
                File.WriteAllText(file, script, new UTF8Encoding(true));
                tempScript = file;
                Logger.Log("命令过长（" + command.Length
                    + " 字符），改走临时脚本 " + file);
                return "powershell.exe "
                    + (flags.Length > 0 ? flags + " " : "")
                    + "-File \"" + file + "\"";
            }
            catch (Exception ex)
            {
                // 写不出临时脚本还按原长命令执行必被 cmd 截断/拒绝，
                // 清理类命令截断更危险：中止未执行，如实报错。
                throw new InvalidOperationException(
                    "命令过长改走临时脚本失败，已中止未执行: " + ex.Message);
            }
        }

        public static int Run(string command, out string output, int timeoutSec)
        {
            output = "";
            string tempScript;
            string prepared = PrepareCommand(command, out tempScript);
            try
            {
                return RunCore(prepared, out output, timeoutSec);
            }
            finally
            {
                if (tempScript != null)
                {
                    try { File.Delete(tempScript); } catch { }
                }
            }
        }

        static int RunCore(string command, out string output, int timeoutSec)
        {
            output = "";
            // DISM 服务组件存储耗时长且中途强杀可能损坏组件存储：
            // 超时下限加大到 30 分钟，仍超时也不强杀，等它自然结束。
            bool dism = IsDism(command);
            if (dism && timeoutSec < 1800) timeoutSec = 1800;
            if (dism && timeoutSec > 3600) timeoutSec = 3600; // 上限 1 小时，防无限等待
            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c chcp 65001 >nul & " + command;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi))
                {
                    byte[] outBytes = null, errBytes = null;
                    System.Threading.Thread t1 = new System.Threading.Thread((System.Threading.ThreadStart)delegate
                    { try { outBytes = ReadAll(proc.StandardOutput.BaseStream); } catch { } });
                    System.Threading.Thread t2 = new System.Threading.Thread((System.Threading.ThreadStart)delegate
                    { try { errBytes = ReadAll(proc.StandardError.BaseStream); } catch { } });
                    t1.IsBackground = true; t2.IsBackground = true;
                    t1.Start(); t2.Start();
                    if (!proc.WaitForExit(timeoutSec * 1000))
                    {
                        if (dism)
                        {
                            Logger.Log("DISM 超过 " + timeoutSec
                                + " 秒未结束，不强杀，继续等待 [" + command + "]");
                            if (!proc.WaitForExit(1800 * 1000))
                            {
                                t1.Join(2000); t2.Join(2000);
                                output = "DISM 超时（已等待上限，未强杀，进程可能仍在后台运行）";
                                Logger.Log("DISM 等待超时上限 [" + command + "]");
                                return -1;
                            }
                        }
                        else
                        {
                        KillTree(proc);
                        t1.Join(2000); t2.Join(2000);
                        string partial = (Decode(outBytes) + Decode(errBytes)).Trim();
                        output = "命令超时（已终止进程树）" + (partial.Length > 0 ? "\n" + partial : "");
                        Logger.Log("命令超时 [" + command + "]");
                        return -1;
                        }
                    }
                    if (!t1.Join(3000) || !t2.Join(3000))
                        Logger.Log("命令输出读取线程未及时结束，使用已读部分 [" + command + "]");
                    output = (Decode(outBytes) + Decode(errBytes)).Trim();
                    int code = proc.ExitCode;
                    // sc start on an already-running service: exit 1056 /
                    // "[SC] StartService FAILED 1056" is success, but only
                    // for sc start commands and that exact failure line --
                    // a bare "1056" anywhere in output proves nothing.
                    if (code != 0 && IsScStart(command)
                        && (code == 1056 || System.Text.RegularExpressions.Regex.IsMatch(output,
                            @"\[SC\]\s*StartService\s+(FAILED|失败)\s+1056\b")))
                        code = 0;
                    // sc stop on an already-stopped service: exit 1062 is
                    // likewise success (the goal state already holds);
                    // other stop failures (dependency/access) must surface
                    // instead of the old blanket "& exit /b 0".
                    if (code != 0 && IsScStop(command)
                        && (code == 1062 || System.Text.RegularExpressions.Regex.IsMatch(output,
                            @"\[SC\]\s*ControlService\s+(FAILED|失败)\s+1062\b")))
                        code = 0;
                    Logger.Log("命令 [" + command + "] 退出码 " + code);
                    return code;
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return -1;
            }
        }
        static bool IsScStart(string command)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(command ?? "",
                @"^\s*sc(\.exe)?\s+start\s+[^&|;]+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        static bool IsScStop(string command)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(command ?? "",
                @"^\s*sc(\.exe)?\s+stop\s+[^&|;]+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // Kill cmd.exe and everything it spawned (dism/powershell children
        // would otherwise keep running after a timeout).
        static void KillTree(System.Diagnostics.Process proc)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = "taskkill.exe";
                psi.Arguments = "/PID " + proc.Id + " /T /F";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (System.Diagnostics.Process tk = System.Diagnostics.Process.Start(psi))
                    tk.WaitForExit(5000);
            }
            catch { }
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { proc.WaitForExit(3000); } catch { }
        }

        public static string Capture(string command)
        {
            string output;
            Run(command, out output);
            return output;
        }
    }

    public static class LanDiagnose
    {
        public static string Collect()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 局域网共享诊断 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
            sb.AppendLine();
            string profileOut = Runner.Capture("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Get-NetConnectionProfile | Format-List Name,InterfaceAlias,NetworkCategory,IPv4Connectivity\"");
            sb.AppendLine("[网络配置文件]（应为 Private 专用）");
            sb.AppendLine(profileOut);
            sb.AppendLine();
            sb.AppendLine("[本机 IP]");
            sb.AppendLine(Runner.Capture("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Get-NetIPAddress -AddressFamily IPv4 | Where-Object {$_.IPAddress -notlike '169.254*'} | Format-Table InterfaceAlias,IPAddress,PrefixLength -AutoSize\""));
            sb.AppendLine();
            sb.AppendLine("[工作组]");
            sb.AppendLine(Runner.Capture("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"(Get-CimInstance Win32_ComputerSystem).Workgroup\""));
            sb.AppendLine();
            sb.AppendLine("[共享服务状态]");
            List<string> stopped = new List<string>();
            string[] svcs = new string[] { "FDResPub", "fdPHost", "SSDPSRV", "upnphost", "LanmanServer", "LanmanWorkstation", "NlaSvc", "netprofm", "Dnscache", "Spooler" };
            foreach (string s in svcs)
            {
                string o = Runner.Capture("sc.exe query " + s);
                string state = "未找到";
                foreach (string line in o.Split('\n'))
                    if (line.IndexOf("STATE") >= 0) state = line.Trim();
                string cfg = Runner.Capture("sc.exe qc " + s);
                string start = "";
                foreach (string line in cfg.Split('\n'))
                    if (line.IndexOf("START_TYPE") >= 0) start = line.Trim();
                if (state.IndexOf("RUNNING") < 0) stopped.Add(s);
                sb.AppendLine(s + "  " + state + "  " + start);
            }
            sb.AppendLine();
            string smbOut = Runner.Capture("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Get-SmbServerConfiguration | Format-List EnableSMB1Protocol,EnableSMB2Protocol\"");
            sb.AppendLine("[SMB 协议]");
            sb.AppendLine(smbOut);
            sb.AppendLine();
            string shareOut = Runner.Capture("net.exe share");
            sb.AppendLine("[本机共享列表]");
            sb.AppendLine(shareOut);
            sb.AppendLine();
            sb.AppendLine("[防火墙规则组]（网络发现 / 文件和打印机共享）");
            sb.AppendLine(Runner.Capture("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Get-NetFirewallRule | Where-Object {$_.DisplayGroup -match '发现|共享|Discovery|Sharing'} | Group-Object DisplayGroup,Enabled,Profile | Format-Table Count,Name -AutoSize\""));
            // conclusion at end
            sb.AppendLine();
            sb.AppendLine("=== 诊断结论 ===");
            int pubCount = 0, privCount = 0;
            foreach (string pl in profileOut.Split('\n'))
            {
                if (pl.IndexOf("NetworkCategory") < 0) continue;
                if (pl.IndexOf("Public") >= 0) pubCount++;
                else if (pl.IndexOf("Private") >= 0) privCount++;
            }
            if (pubCount > 0 && privCount == 0)
                sb.AppendLine("✗ 当前网络是【公用】：发现与共享会被关闭，这是最常见原因。点「一键修复」改为专用网络。");
            else if (privCount > 0 && pubCount == 0)
                sb.AppendLine("✓ 当前网络是【专用】，正常。");
            else if (pubCount > 0)
                sb.AppendLine("△ 网络类别混合（专用 " + privCount + " 个、公用 " + pubCount + " 个，含虚拟网卡/VPN 时正常）：共享走的那张网卡须为专用。");
            else
                sb.AppendLine("△ 网络类别读不到（未知），见上方配置文件输出。");
            if (stopped.Count > 0)
                sb.AppendLine("△ 未运行的共享服务：" + string.Join(", ", stopped.ToArray()) + "（一键修复会设为自动并启动）");
            else
                sb.AppendLine("✓ 共享服务全部运行中。");
            if (smbOut.IndexOf("EnableSMB1Protocol : True") >= 0)
                sb.AppendLine("△ SMB1 已启用：老设备需要时保留，否则建议关闭（安全风险）。");
            foreach (string line in shareOut.Split('\n'))
            {
                string s = line.Trim();
                if (s.Length > 4 && s[1] == ' ' && s.IndexOf(":\\") > 0 && s.IndexOf("$") < 0)
                    sb.AppendLine("△ 整盘共享：" + s + "（切专用网络后局域网可访问，确认共享权限）");
            }
            return sb.ToString();
        }

        public static string TestTarget(string host)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("目标：" + host);
            try
            {
                using (System.Net.NetworkInformation.Ping ping = new System.Net.NetworkInformation.Ping())
                {
                    System.Net.NetworkInformation.PingReply r = ping.Send(host, 2000);
                    sb.AppendLine("Ping：" + r.Status + (r.Status == System.Net.NetworkInformation.IPStatus.Success
                        ? "（" + r.RoundtripTime + " ms）" : ""));
                }
            }
            catch (Exception ex) { sb.AppendLine("Ping 失败：" + ex.Message); }
            int[] ports = new int[] { 445, 139 };
            foreach (int port in ports)
            {
                bool open = false;
                try
                {
                    using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect(host, port, null, null);
                        open = ar.AsyncWaitHandle.WaitOne(2000) && c.Connected;
                        if (open) c.EndConnect(ar);
                    }
                }
                catch { }
                sb.AppendLine("端口 " + port + "（SMB）：" + (open ? "通" : "不通"));
            }
            sb.AppendLine();
            sb.AppendLine("445 通 = 对方共享服务正常，连不上多半是权限/凭据问题；");
            sb.AppendLine("445 不通 = 对方未开共享、防火墙拦截或不在同一网段。");
            return sb.ToString();
        }
    }

    public static class NetStatus
    {
        public static string Collect()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 网络状态 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
            sb.AppendLine();
            sb.AppendLine("[网卡 / IP / DNS / 网关]");
            sb.AppendLine(Runner.Capture("ipconfig.exe /all"));
            sb.AppendLine("[TCP 全局参数（自动调优/拥塞控制/ECN/RSS/RSC 当前值）]");
            sb.AppendLine(Runner.Capture("netsh.exe interface tcp show global"));
            sb.AppendLine("[补充 TCP 参数]");
            sb.AppendLine(Runner.Capture("netsh.exe interface tcp show supplemental"));
            sb.AppendLine("[系统代理]");
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    if (k != null)
                    {
                        sb.AppendLine("ProxyEnable=" + k.GetValue("ProxyEnable"));
                        sb.AppendLine("ProxyServer=" + k.GetValue("ProxyServer"));
                        sb.AppendLine("AutoConfigURL=" + k.GetValue("AutoConfigURL"));
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("读取代理失败: " + ex.Message); }
            sb.AppendLine(Runner.Capture("netsh.exe winhttp show proxy"));
            sb.AppendLine("[路由表]");
            sb.AppendLine(Runner.Capture("route.exe print -4"));
            sb.AppendLine("[ARP 缓存]");
            sb.AppendLine(Runner.Capture("arp.exe -a"));
            return sb.ToString();
        }
    }

    // ===== 网络诊断 / 网速测试（网络优化页按钮，后台采集）=====
    // 内网：网关延迟、DNS 服务器、局域网已知设备连通（ARP 表内主机，
    // 不做网段扫描）；外网：公网延迟/丢包、DNS 解析、出口 IP；
    // 测速：外网可选地区节点（Cloudflare 就近 / LibreSpeed 公开节点）
    // + 单线/多线；内网填对端 IP、对端开 WinTune 服务端测 TCP 吞吐。
    // 全部结果进日志；无网络时明确提示离线，不假装测出数值。
    public static class NetDiag
    {
        static string Now()
        { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }

        // ping count 次，返回 "平均 X ms，丢包 Y%"；全丢返回 null
        static string PingStat(string host, int count, out double avgMs, out int lossPct)
        {
            avgMs = -1; lossPct = 100;
            long total = 0; int ok = 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    using (Ping ping = new Ping())
                    {
                        PingReply r = ping.Send(host, 1000);
                        if (r != null && r.Status == IPStatus.Success)
                        { ok++; total += r.RoundtripTime; }
                    }
                }
                catch { }
            }
            lossPct = (count - ok) * 100 / count;
            if (ok == 0) return null;
            avgMs = (double)total / ok;
            return "平均 " + avgMs.ToString("0") + " ms，丢包 " + lossPct + "%";
        }

        static List<string> Gateways()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (GatewayIPAddressInformation g in
                        ni.GetIPProperties().GatewayAddresses)
                    {
                        string ip = g.Address.ToString();
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork
                            && ip != "0.0.0.0" && !list.Contains(ip))
                            list.Add(ip);
                    }
                }
            }
            catch { }
            return list;
        }

        static List<string> DnsServers()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (IPAddress dns in ni.GetIPProperties().DnsAddresses)
                    {
                        string ip = dns.ToString();
                        if (!list.Contains(ip)) list.Add(ip);
                    }
                }
            }
            catch { }
            return list;
        }

        // DNS 解析计时（可能命中系统缓存，已注明）；失败/超时返回 null
        static string DnsResolve(string host, out long ms)
        {
            ms = -1;
            try
            {
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                IAsyncResult ar = Dns.BeginGetHostEntry(host, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) return null;
                IPHostEntry entry = Dns.EndGetHostEntry(ar);
                sw.Stop();
                ms = sw.ElapsedMilliseconds;
                if (entry.AddressList.Length == 0) return null;
                return entry.AddressList[0].ToString();
            }
            catch { return null; }
        }

        public static string LanDiagnose()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 内网诊断 " + Now() + " ===");
            sb.AppendLine();
            List<string> gateways = Gateways();
            if (gateways.Count == 0)
                sb.AppendLine("✗ 未检测到默认网关：网线/Wi-Fi 可能未连接，或网卡被禁用。");
            foreach (string gw in gateways)
            {
                double avg; int loss;
                string stat = PingStat(gw, 4, out avg, out loss);
                sb.AppendLine(stat == null
                    ? "✗ 网关 " + gw + " 不通（4 次全丢包）：检查网线/路由器，或网关禁 ping。"
                    : (loss > 0 ? "△" : "✓") + " 网关 " + gw + "：" + stat
                        + (avg > 10 ? "（内网延迟偏高，Wi-Fi 信号或路由器负载问题）" : ""));
            }
            List<string> dns = DnsServers();
            sb.AppendLine();
            sb.AppendLine("[DNS 服务器] " + (dns.Count == 0 ? "未配置" : string.Join("、", dns.ToArray())));
            foreach (string d in dns)
            {
                double avg; int loss;
                string stat = PingStat(d, 2, out avg, out loss);
                sb.AppendLine(stat == null
                    ? "△ DNS " + d + " ping 不通（可能禁 ping，不代表解析不可用）"
                    : "✓ DNS " + d + "：" + stat);
            }
            long dnsMs;
            string resolved = DnsResolve("www.baidu.com", out dnsMs);
            sb.AppendLine(resolved == null
                ? "✗ DNS 解析 www.baidu.com 失败/超时：DNS 服务器不可用或无外网。"
                : "✓ DNS 解析 www.baidu.com -> " + resolved + "，耗时 " + dnsMs
                    + " ms（可能命中系统缓存）");
            sb.AppendLine();
            sb.AppendLine("[局域网设备连通]（ARP 表已知主机，最多测 8 台，不扫网段）");
            List<string> neighbors = ArpNeighbors(gateways);
            if (neighbors.Count == 0)
                sb.AppendLine("△ ARP 表为空：先访问一次局域网设备再测，或本机刚开机。");
            int reachable = 0;
            foreach (string host in neighbors)
            {
                double avg; int loss;
                string stat = PingStat(host, 2, out avg, out loss);
                if (stat != null) reachable++;
                sb.AppendLine(stat == null
                    ? "△ " + host + " 不通（可能已关机/休眠或禁 ping）"
                    : "✓ " + host + "：" + stat);
            }
            if (neighbors.Count > 0)
                sb.AppendLine("已知设备 " + neighbors.Count + " 台，连通 " + reachable + " 台。");
            string text = sb.ToString();
            Logger.Log("内网诊断完成\n" + text);
            return text;
        }

        static List<string> ArpNeighbors(List<string> exclude)
        {
            List<string> list = new List<string>();
            try
            {
                string output = Runner.Capture("arp.exe -a");
                foreach (string raw in output.Split('\n'))
                {
                    string line = raw.Trim();
                    string[] parts = line.Split(new char[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    IPAddress ip;
                    if (!IPAddress.TryParse(parts[0], out ip)) continue;
                    if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                    string s = ip.ToString();
                    if (s.EndsWith(".255") || s.StartsWith("224.") || s.StartsWith("239."))
                        continue;
                    if (exclude.Contains(s) || list.Contains(s)) continue;
                    list.Add(s);
                    if (list.Count >= 8) break;
                }
            }
            catch { }
            return list;
        }

        public static string WanDiagnose()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 外网诊断 " + Now() + " ===");
            sb.AppendLine();
            string[] targets = new string[] { "223.5.5.5", "114.114.114.114", "8.8.8.8" };
            string[] names = new string[] { "阿里 DNS", "114 DNS", "Google DNS" };
            // 三个目标并行 ping，总耗时约等于单个目标
            string[] results = new string[targets.Length];
            int[] left = new int[] { targets.Length };
            using (System.Threading.ManualResetEvent done =
                new System.Threading.ManualResetEvent(false))
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    int idx = i;
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        double avg; int loss;
                        string stat = PingStat(targets[idx], 4, out avg, out loss);
                        results[idx] = stat == null
                            ? "✗ " + names[idx] + " " + targets[idx] + " 不通（4 次全丢包）"
                            : (loss > 0 ? "△" : "✓") + " " + names[idx] + " "
                                + targets[idx] + "：" + stat;
                        if (System.Threading.Interlocked.Decrement(ref left[0]) == 0)
                            done.Set();
                    });
                }
                done.WaitOne(15000);
            }
            bool anyUp = false;
            foreach (string r in results)
            {
                if (r == null) continue;
                if (r.StartsWith("✓") || r.StartsWith("△")) anyUp = true;
                sb.AppendLine(r);
            }
            sb.AppendLine();
            long ms1, ms2;
            string r1 = DnsResolve("www.baidu.com", out ms1);
            sb.AppendLine(r1 == null
                ? "✗ DNS 解析 www.baidu.com 失败/超时"
                : "✓ DNS 解析 www.baidu.com -> " + r1 + "，耗时 " + ms1 + " ms（可能命中缓存）");
            string r2 = DnsResolve("www.google.com", out ms2);
            sb.AppendLine(r2 == null
                ? "△ DNS 解析 www.google.com 失败/超时（国内网络常见，不代表断网）"
                : "✓ DNS 解析 www.google.com -> " + r2 + "，耗时 " + ms2 + " ms（可能命中缓存）");
            sb.AppendLine();
            string exitIp = ExitIp();
            sb.AppendLine(exitIp == null
                ? "✗ 出口 IP 获取失败：无外网，或测速/查询接口被拦截。"
                : "✓ 出口 IP：" + exitIp + "（经系统代理时为代理出口）");
            if (!anyUp && exitIp == null)
                sb.AppendLine("\n结论：外网不通。先看内网诊断网关是否通，再查路由器/宽带。");
            string text = sb.ToString();
            Logger.Log("外网诊断完成\n" + text);
            return text;
        }

        static string HttpGetText(string url, int timeoutMs)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = SpeedUserAgent;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader reader = new StreamReader(resp.GetResponseStream()))
                    return reader.ReadToEnd().Trim();
            }
            catch { return null; }
        }

        static string ExitIp()
        {
            string ip = HttpGetText("https://api.ipify.org", 5000);
            if (string.IsNullOrEmpty(ip))
                ip = HttpGetText("https://ifconfig.me/ip", 5000);
            IPAddress parsed;
            return ip != null && IPAddress.TryParse(ip, out parsed) ? ip : null;
        }

        // ===== 外网测速节点（地区可选，下载/上传都支持）=====
        // 节点来源（2026-12-30 核对）：Cloudflare 公开测速接口（anycast
        // 就近）；国内为高校公开 LibreSpeed 测速站（同济/上海大学/南航，
        // 下载 garbage.php、上传 empty.php，逐个实测下载与上传端点
        // 均返回 200 才收录）；国外为 LibreSpeed.org 公开后端列表
        // （librespeed.org/backend-servers/servers.json）中的志愿节点。
        // 高校/志愿节点带宽与可用性会变化（教育网出口、晚高峰拥塞），
        // 测不通时换节点或用自动就近。Ookla/Fast/speedtest.cn 节点
        // 条款不允许第三方客户端，未接入；中科大/南大测速站有 PoW
        // 反爬、广工/东大/CERNET 从外网实测不通，均未收录。
        public class SpeedNode
        {
            public string Name, DownloadUrl, UploadUrl;
            public SpeedNode(string name, string down, string up)
            { Name = name; DownloadUrl = down; UploadUrl = up; }
            public override string ToString() { return Name; }
            public string Host
            {
                get
                {
                    try { return new Uri(DownloadUrl).Host; }
                    catch { return ""; }
                }
            }
        }

        public static readonly SpeedNode[] SpeedNodes = new SpeedNode[]
        {
            new SpeedNode("自动就近（Cloudflare）",
                "https://speed.cloudflare.com/__down?bytes=250000000",
                "https://speed.cloudflare.com/__up"),
            new SpeedNode("中国 · 上海（同济大学）",
                "https://dev.tongji.edu.cn/speedtest/backend/garbage.php?ckSize=250",
                "https://dev.tongji.edu.cn/speedtest/backend/empty.php"),
            new SpeedNode("中国 · 上海（上海大学）",
                "https://speedtest4.cc.shu.edu.cn/backend/garbage.php?ckSize=250",
                "https://speedtest4.cc.shu.edu.cn/backend/empty.php"),
            new SpeedNode("中国 · 南京（南京航空航天大学）",
                "https://speed.nuaa.edu.cn/backend/garbage.php?ckSize=250",
                "https://speed.nuaa.edu.cn/backend/empty.php"),
            new SpeedNode("日本 · 东京（LibreSpeed）",
                "https://librespeed.a573.net/backend/garbage.php?ckSize=250",
                "https://librespeed.a573.net/backend/empty.php"),
            new SpeedNode("美国 · 洛杉矶（LibreSpeed）",
                "https://la.speedtest.clouvider.net/backend/garbage.php?ckSize=250",
                "https://la.speedtest.clouvider.net/backend/empty.php"),
            new SpeedNode("美国 · 纽约（LibreSpeed）",
                "https://nyc.speedtest.clouvider.net/backend/garbage.php?ckSize=250",
                "https://nyc.speedtest.clouvider.net/backend/empty.php"),
            new SpeedNode("美国 · 芝加哥（LibreSpeed）",
                "https://chispeed.sharktech.net/backend/garbage.php?ckSize=250",
                "https://chispeed.sharktech.net/backend/empty.php"),
            new SpeedNode("德国 · 法兰克福（LibreSpeed）",
                "https://fra.speedtest.clouvider.net/backend/garbage.php?ckSize=250",
                "https://fra.speedtest.clouvider.net/backend/empty.php"),
            new SpeedNode("荷兰 · 阿姆斯特丹（LibreSpeed）",
                "https://ams.speedtest.clouvider.net/backend/garbage.php?ckSize=250",
                "https://ams.speedtest.clouvider.net/backend/empty.php"),
            new SpeedNode("英国 · 伦敦（LibreSpeed）",
                "https://lon.speedtest.clouvider.net/backend/garbage.php?ckSize=250",
                "https://lon.speedtest.clouvider.net/backend/empty.php"),
        };

        // 外网测速：可选节点（地区）+ 单线/多线（1/4/8 线程）。
        // 每方向限时 10 秒采样（跳过首秒爬升），另设总流量上限，
        // 千兆宽带一次约耗几百 MB 流量。
        public static string SpeedTest(int nodeIndex, int threads)
        {
            if (nodeIndex < 0 || nodeIndex >= SpeedNodes.Length) nodeIndex = 0;
            threads = ClampThreads(threads);
            SpeedNode node = SpeedNodes[nodeIndex];
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 外网测速 " + Now() + " ===");
            // 预检所选节点：Cloudflare 等端点会 403 拒绝非浏览器客户端，
            // 直接测只会报下载失败。预检不过自动换可用节点并注明，
            // 顺序：所选 → 国内高校 → 其余节点，最多试 6 个。
            string probeErr;
            if (!ProbeSpeedNode(node, out probeErr))
            {
                sb.AppendLine("△ 所选节点 " + node.Name + " 预检失败（"
                    + probeErr + "），自动换节点…");
                SpeedNode fallback = null;
                int tried = 0;
                for (int pass = 0; pass < 2 && fallback == null; pass++)
                {
                    for (int i = 0; i < SpeedNodes.Length && tried < 6; i++)
                    {
                        if (i == nodeIndex) continue;
                        bool domestic = SpeedNodes[i].Name.StartsWith("中国");
                        if ((pass == 0) != domestic) continue;
                        tried++;
                        string err;
                        if (ProbeSpeedNode(SpeedNodes[i], out err))
                        { fallback = SpeedNodes[i]; break; }
                        sb.AppendLine("△ 节点 " + SpeedNodes[i].Name
                            + " 预检失败（" + err + "）");
                    }
                }
                if (fallback != null)
                {
                    node = fallback;
                    sb.AppendLine("✓ 已切换到可用节点：" + node.Name
                        + "（结果代表该节点线路，非原选地区）");
                }
                else
                    sb.AppendLine("✗ 预检的节点都不可用，仍按所选节点测一次；"
                        + "若失败请换地区或先跑外网诊断。");
            }
            sb.AppendLine("节点：" + node.Name + "（" + node.Host + "）");
            sb.AppendLine("方式：" + (threads == 1 ? "单线（1 线程）"
                : "多线（" + threads + " 线程）")
                + "；每方向限时 10 秒，跳过首秒爬升后采样。");
            sb.AppendLine("结果受节点距离/节点带宽/代理影响；与宽带标称对比请选自动就近、关代理、插网线。");
            sb.AppendLine();
            string latency = TcpLatency(node.Host, 443);
            sb.AppendLine(latency == null
                ? "△ 节点 TCP 连接延迟测不到（443 不通或被拦截）"
                : "✓ 节点 TCP 连接延迟：" + latency);
            double downMbps, upMbps;
            string downDetail, upDetail;
            string downErr = MultiDownload(node.DownloadUrl, threads,
                out downMbps, out downDetail);
            sb.AppendLine(downErr != null
                ? "✗ 下载测速失败：" + downErr
                : "✓ 下载速度：" + downMbps.ToString("0.0") + " Mbps（约 "
                    + (downMbps / 8).ToString("0.0") + " MB/s）" + downDetail);
            string upErr = MultiUpload(node.UploadUrl, threads,
                out upMbps, out upDetail);
            sb.AppendLine(upErr != null
                ? "✗ 上传测速失败：" + upErr
                : "✓ 上传速度：" + upMbps.ToString("0.0") + " Mbps（约 "
                    + (upMbps / 8).ToString("0.0") + " MB/s）" + upDetail);
            if (downErr != null && upErr != null)
                sb.AppendLine("\n下载上传都失败：当前可能离线，或该节点不可用/被代理拦截。换节点或先跑外网诊断。");
            string text = sb.ToString();
            Logger.Log("外网测速完成\n" + text);
            return text;
        }

        // 节点预检：小流量下载+上传各一次，403/404/超时即判不可用。
        static bool ProbeSpeedNode(SpeedNode node, out string error)
        {
            error = null;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            try
            {
                string u = node.DownloadUrl
                    + (node.DownloadUrl.Contains("?") ? "&" : "?")
                    + "r=" + Guid.NewGuid().ToString("N");
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(u);
                req.Timeout = 6000;
                req.ReadWriteTimeout = 6000;
                req.UserAgent = SpeedUserAgent;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream stream = resp.GetResponseStream())
                {
                    byte[] buf = new byte[65536];
                    int total = 0, n;
                    while (total < 262144
                        && (n = stream.Read(buf, 0, buf.Length)) > 0)
                        total += n;
                    if (total < 65536)
                    { error = "下载数据太少（" + total + " 字节）"; return false; }
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse r = ex.Response as HttpWebResponse;
                error = r != null
                    ? "下载 HTTP " + (int)r.StatusCode + " " + r.StatusDescription
                    : "下载 " + ex.Message;
                return false;
            }
            catch (Exception ex) { error = "下载 " + ex.Message; return false; }
            try
            {
                byte[] payload = new byte[65536];
                new Random(7).NextBytes(payload);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(node.UploadUrl);
                req.Method = "POST";
                req.Timeout = 6000;
                req.ReadWriteTimeout = 6000;
                req.UserAgent = SpeedUserAgent;
                req.ContentLength = payload.Length;
                using (Stream stream = req.GetRequestStream())
                    stream.Write(payload, 0, payload.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { }
            }
            catch (WebException ex)
            {
                HttpWebResponse r = ex.Response as HttpWebResponse;
                error = r != null
                    ? "上传 HTTP " + (int)r.StatusCode + " " + r.StatusDescription
                    : "上传 " + ex.Message;
                return false;
            }
            catch (Exception ex) { error = "上传 " + ex.Message; return false; }
            return true;
        }

        const string SpeedUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/126.0 Safari/537.36 WinTune";

        static int ClampThreads(int threads)
        {
            if (threads <= 1) return 1;
            if (threads <= 4) return 4;
            return 8;
        }

        // TCP 连接计时（3 次取平均），失败返回 null。
        static string TcpLatency(string host, int port)
        {
            if (string.IsNullOrEmpty(host)) return null;
            long total = 0; int ok = 0;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    System.Diagnostics.Stopwatch sw =
                        System.Diagnostics.Stopwatch.StartNew();
                    using (TcpClient client = new TcpClient())
                    {
                        IAsyncResult ar = client.BeginConnect(host, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(3000)) continue;
                        client.EndConnect(ar);
                    }
                    sw.Stop();
                    ok++; total += sw.ElapsedMilliseconds;
                }
                catch { }
            }
            if (ok == 0) return null;
            return "平均 " + (total / ok) + " ms（" + ok + "/3 次连通）";
        }

        class TransferCounter
        {
            public long Bytes;
            public int Errors;
            public string FirstError;
            public void AddError(string message)
            {
                System.Threading.Interlocked.Increment(ref Errors);
                lock (this) { if (FirstError == null) FirstError = message; }
            }
        }

        // 并行传输采样：workers 在 deadline 前持续传输，主线程在第 1 秒
        // 记基线，速率 = (总量-基线)/(总时长-1)，避开 TCP 爬升段；
        // 传输提前结束（流量上限）且总时长不足 2 秒时用全程平均。
        static string RunTransfer(int threads, int seconds,
            Action<TransferCounter, DateTime> worker,
            out double mbps, out string detail)
        {
            mbps = 0; detail = "";
            TransferCounter counter = new TransferCounter();
            DateTime deadline = DateTime.Now.AddSeconds(seconds);
            System.Threading.Thread[] pool = new System.Threading.Thread[threads];
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < threads; i++)
            {
                pool[i] = new System.Threading.Thread((System.Threading.ThreadStart)delegate
                {
                    try { worker(counter, deadline); }
                    catch (Exception ex) { counter.AddError(ex.Message); }
                });
                pool[i].IsBackground = true;
                pool[i].Start();
            }
            long baseBytes = 0; double baseSec = 0;
            while (sw.Elapsed.TotalSeconds < 1)
            {
                bool alive0 = false;
                foreach (System.Threading.Thread t in pool)
                    if (t.IsAlive) alive0 = true;
                if (!alive0) break;
                System.Threading.Thread.Sleep(20);
            }
            bool anyAlive = false;
            foreach (System.Threading.Thread t in pool)
                if (t.IsAlive) anyAlive = true;
            if (anyAlive)
            {
                baseBytes = System.Threading.Interlocked.Read(ref counter.Bytes);
                baseSec = sw.Elapsed.TotalSeconds;
            }
            DateTime joinDeadline = DateTime.Now.AddSeconds(seconds + 20);
            foreach (System.Threading.Thread t in pool)
            {
                int remain = (int)(joinDeadline - DateTime.Now).TotalMilliseconds;
                if (remain <= 0 || !t.Join(remain))
                    counter.AddError("传输线程超时未结束，结果可能不完整");
            }
            sw.Stop();
            long total = System.Threading.Interlocked.Read(ref counter.Bytes);
            double elapsed = sw.Elapsed.TotalSeconds;
            if (total < 100000)
                return counter.FirstError != null ? counter.FirstError
                    : "数据量太小，无法测速（连接可能被中断）";
            if (baseSec > 0 && elapsed > baseSec + 1 && total > baseBytes)
                mbps = (total - baseBytes) * 8.0 / (elapsed - baseSec) / 1000000.0;
            else
                mbps = total * 8.0 / Math.Max(0.2, elapsed) / 1000000.0;
            detail = "，传输 " + (total / 1048576.0).ToString("0") + " MB，用时 "
                + elapsed.ToString("0.0") + " 秒"
                + (counter.Errors > 0 ? "，失败流 " + counter.Errors + " 条" : "");
            return null;
        }

        static string MultiDownload(string url, int threads,
            out double mbps, out string detail)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < threads + 2)
                ServicePointManager.DefaultConnectionLimit = threads + 2;
            long cap = 500L * 1024 * 1024;
            return RunTransfer(threads, 10, delegate(TransferCounter counter, DateTime deadline)
            {
                byte[] buf = new byte[65536];
                while (DateTime.Now < deadline
                    && System.Threading.Interlocked.Read(ref counter.Bytes) < cap)
                {
                    string u = url + (url.Contains("?") ? "&" : "?")
                        + "r=" + Guid.NewGuid().ToString("N");
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(u);
                    req.Timeout = 10000;
                    req.ReadWriteTimeout = 15000;
                    req.UserAgent = SpeedUserAgent;
                    req.CachePolicy = new System.Net.Cache.RequestCachePolicy(
                        System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                    try
                    {
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        using (Stream stream = resp.GetResponseStream())
                        {
                            int n;
                            while (DateTime.Now < deadline
                                && (n = stream.Read(buf, 0, buf.Length)) > 0)
                            {
                                System.Threading.Interlocked.Add(ref counter.Bytes, n);
                                if (System.Threading.Interlocked.Read(ref counter.Bytes) >= cap)
                                    break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (DateTime.Now < deadline) counter.AddError(ex.Message);
                        break;
                    }
                }
            }, out mbps, out detail);
        }

        static string MultiUpload(string url, int threads,
            out double mbps, out string detail)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < threads + 2)
                ServicePointManager.DefaultConnectionLimit = threads + 2;
            long cap = 250L * 1024 * 1024;
            byte[] payload = new byte[256 * 1024];
            new Random(12345).NextBytes(payload); // 不可压缩，避免中间压缩虚高
            return RunTransfer(threads, 10, delegate(TransferCounter counter, DateTime deadline)
            {
                while (DateTime.Now < deadline
                    && System.Threading.Interlocked.Read(ref counter.Bytes) < cap)
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.Timeout = 10000;
                    req.ReadWriteTimeout = 15000;
                    req.UserAgent = SpeedUserAgent;
                    req.AllowWriteStreamBuffering = false;
                    // 每请求固定 8MB（LibreSpeed empty.php 对定长 POST
                    // 兼容最好），发完再发下一请求，直到限时/上限。
                    long perRequest = 8L * 1024 * 1024;
                    req.ContentLength = perRequest;
                    try
                    {
                        using (Stream stream = req.GetRequestStream())
                        {
                            long sent = 0;
                            while (sent < perRequest && DateTime.Now < deadline
                                && System.Threading.Interlocked.Read(ref counter.Bytes) < cap)
                            {
                                int chunk = (int)Math.Min(payload.Length, perRequest - sent);
                                stream.Write(payload, 0, chunk);
                                sent += chunk;
                                System.Threading.Interlocked.Add(ref counter.Bytes, chunk);
                            }
                            if (sent < perRequest)
                            {
                                // 限时/上限到了：中止未发完的请求，不等它发完
                                req.Abort();
                                break;
                            }
                        }
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { }
                    }
                    catch (Exception ex)
                    {
                        if (DateTime.Now < deadline
                            && System.Threading.Interlocked.Read(ref counter.Bytes) < cap)
                            counter.AddError(ex.Message);
                        break;
                    }
                }
            }, out mbps, out detail);
        }

        // ===== 内网测速 =====
        // 真吞吐需要对端配合：另一台电脑打开 WinTune 网速测试页点
        // 「开启内网测速服务端」（TCP 5202），本机填它的 IP 测下载/上传
        // （iperf 式 TCP 流）。没填目标或对端没开服务端时不编造吞吐，
        // 只给网卡协商速率、网关延迟与局域网设备连通。
        public const int LanServerPort = 5202;

        public static string LanSpeedTest(string target, int threads)
        {
            threads = ClampThreads(threads);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== 内网测速 " + Now() + " ===");
            sb.AppendLine();
            sb.AppendLine("[本机网卡]");
            bool anyNic = false;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string ip = null;
                    foreach (UnicastIPAddressInformation ua in
                        ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        { ip = ua.Address.ToString(); break; }
                    }
                    if (ip == null) continue;
                    anyNic = true;
                    string speed = ni.Speed <= 0 ? "协商速率未知"
                        : ni.Speed >= 1000000000
                            ? "协商 " + (ni.Speed / 1000000000.0).ToString("0.#") + " Gbps"
                            : "协商 " + (ni.Speed / 1000000) + " Mbps";
                    sb.AppendLine("✓ " + ni.Name + "（" + ni.NetworkInterfaceType
                        + "）IP " + ip + "，" + speed
                        + "（协商速率是链路上限，实际吞吐略低）");
                }
            }
            catch { }
            if (!anyNic) sb.AppendLine("✗ 未检测到已连接的网卡（网线/Wi-Fi 未连接或网卡被禁用）。");
            List<string> gateways = Gateways();
            sb.AppendLine();
            if (gateways.Count == 0)
                sb.AppendLine("✗ 未检测到默认网关。");
            foreach (string gw in gateways)
            {
                double avg; int loss;
                string stat = PingStat(gw, 4, out avg, out loss);
                sb.AppendLine(stat == null
                    ? "✗ 网关 " + gw + " 不通（4 次全丢包）"
                    : (loss > 0 ? "△" : "✓") + " 网关 " + gw + "：" + stat);
            }

            string host; int port;
            ParseLanTarget(target, out host, out port);
            sb.AppendLine();
            if (host == null)
            {
                sb.AppendLine("[局域网设备连通]（ARP 表已知主机，最多测 8 台）");
                List<string> neighbors = ArpNeighbors(gateways);
                if (neighbors.Count == 0)
                    sb.AppendLine("△ ARP 表为空：先访问一次局域网设备再测。");
                foreach (string h in neighbors)
                {
                    double avg; int loss;
                    string stat = PingStat(h, 2, out avg, out loss);
                    sb.AppendLine(stat == null
                        ? "△ " + h + " 不通（可能关机/休眠或禁 ping）"
                        : "✓ " + h + "：" + stat);
                }
                sb.AppendLine();
                sb.AppendLine("未填内网目标，未测吞吐：内网吞吐需要对端配合，路由器/网关本身不提供测速服务。");
                sb.AppendLine("测法：另一台电脑打开 WinTune「网速测试」页点「开启内网测速服务端」，");
                sb.AppendLine("本机在「内网目标」填它的 IP（如 192.168.1.10）再点「内网测速」。");
                string text0 = sb.ToString();
                Logger.Log("内网测速（未填目标）\n" + text0);
                return text0;
            }

            sb.AppendLine("[目标 " + host + ":" + port + "]");
            double tAvg; int tLoss;
            string tStat = PingStat(host, 4, out tAvg, out tLoss);
            sb.AppendLine(tStat == null
                ? "△ 目标 ping 不通（可能禁 ping，继续试 TCP）"
                : "✓ 目标 ping：" + tStat);
            if (!TcpConnectOk(host, port, 3000))
            {
                sb.AppendLine("✗ 目标 " + port + " 端口连不上：对端未开启 WinTune 内网测速服务端，");
                sb.AppendLine("或 IP 填错、防火墙拦截（服务端首次开启时要在 Windows 防火墙提示里允许）。");
                if (port != 5201 && TcpConnectOk(host, 5201, 2000))
                    sb.AppendLine("△ 检测到对端 5201 端口开放（疑似 iperf3 服务端），本工具协议与 iperf3 不兼容，请改用 WinTune 服务端。");
                sb.AppendLine("对端操作：打开 WinTune「网速测试」页 →「开启内网测速服务端」→ 本机再测。");
                string text1 = sb.ToString();
                Logger.Log("内网测速（目标未开服务端）\n" + text1);
                return text1;
            }
            sb.AppendLine("✓ 已连上对端测速服务端，方式："
                + (threads == 1 ? "单线（1 线程）" : "多线（" + threads + " 线程）")
                + "，每方向限时 8 秒。");
            double downMbps, upMbps;
            string downDetail, upDetail;
            string downErr = LanTransfer(host, port, (byte)'D', threads,
                out downMbps, out downDetail);
            sb.AppendLine(downErr != null
                ? "✗ 内网下载测速失败：" + downErr
                : "✓ 内网下载（对端 → 本机）：" + downMbps.ToString("0.0")
                    + " Mbps（约 " + (downMbps / 8).ToString("0.0") + " MB/s）" + downDetail);
            string upErr = LanTransfer(host, port, (byte)'U', threads,
                out upMbps, out upDetail);
            sb.AppendLine(upErr != null
                ? "✗ 内网上传测速失败：" + upErr
                : "✓ 内网上传（本机 → 对端）：" + upMbps.ToString("0.0")
                    + " Mbps（约 " + (upMbps / 8).ToString("0.0") + " MB/s）" + upDetail);
            sb.AppendLine();
            sb.AppendLine("对比网卡协商速率：千兆有线实际约 900+ Mbps，Wi-Fi 受信号/频宽影响大；");
            sb.AppendLine("明显低于协商速率先查网线规格、交换机端口、Wi-Fi 信号与对端网卡。");
            string text = sb.ToString();
            Logger.Log("内网测速完成\n" + text);
            return text;
        }

        static void ParseLanTarget(string target, out string host, out int port)
        {
            host = null; port = LanServerPort;
            if (string.IsNullOrEmpty(target)) return;
            string t = target.Trim();
            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                t = t.Substring(7);
            if (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                t = t.Substring(8);
            int slash = t.IndexOf('/');
            if (slash >= 0) t = t.Substring(0, slash);
            int colon = t.LastIndexOf(':');
            if (colon > 0)
            {
                int p;
                if (int.TryParse(t.Substring(colon + 1), out p) && p > 0 && p < 65536)
                {
                    port = p;
                    t = t.Substring(0, colon);
                }
            }
            t = t.Trim();
            if (t.Length == 0) return;
            foreach (char c in t)
            {
                if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))
                    return; // 含非法字符按未填处理，不拼进任何命令
            }
            host = t;
        }

        static bool TcpConnectOk(string host, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    client.EndConnect(ar);
                    return client.Connected;
                }
            }
            catch { return false; }
        }

        // 与 WinTune 内网测速服务端之间的 TCP 流：首字节 'D' 对端发、
        // 本机收（下载）；'U' 本机发、对端收（上传）。
        static string LanTransfer(string host, int port, byte mode, int threads,
            out double mbps, out string detail)
        {
            byte[] payload = new byte[256 * 1024];
            new Random(54321).NextBytes(payload);
            return RunTransfer(threads, 8,
                delegate(TransferCounter counter, DateTime deadline)
            {
                using (TcpClient client = new TcpClient())
                {
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 1024 * 1024;
                    client.SendBufferSize = 1024 * 1024;
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000))
                        throw new Exception("连接目标超时");
                    client.EndConnect(ar);
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 15000;
                        stream.WriteTimeout = 15000;
                        stream.WriteByte(mode);
                        if (mode == (byte)'D')
                        {
                            byte[] buf = new byte[256 * 1024];
                            int n;
                            while (DateTime.Now < deadline
                                && (n = stream.Read(buf, 0, buf.Length)) > 0)
                                System.Threading.Interlocked.Add(ref counter.Bytes, n);
                        }
                        else
                        {
                            while (DateTime.Now < deadline)
                            {
                                stream.Write(payload, 0, payload.Length);
                                System.Threading.Interlocked.Add(
                                    ref counter.Bytes, payload.Length);
                            }
                            try { client.Client.Shutdown(SocketShutdown.Send); }
                            catch { }
                        }
                    }
                }
            }, out mbps, out detail);
        }
    }

    // 内网测速服务端：供局域网另一台 WinTune 测吞吐。
    // 无鉴权（与 iperf3 服务端同类），只应在测速时开启，30 分钟自动关；
    // 单连接最长 20 秒、最多 16 条并发，防被占满。
    public static class LanSpeedServer
    {
        static TcpListener listener;
        static System.Threading.Thread acceptThread;
        static System.Threading.Timer autoStop;
        static int clients;
        static readonly object Gate = new object();
        static readonly List<TcpClient> Active = new List<TcpClient>();
        public static string LastClient = "";

        public static bool IsRunning { get { return listener != null; } }

        public static string StatusText()
        {
            if (!IsRunning) return "内网测速服务端未开启";
            return "内网测速服务端运行中（端口 " + NetDiag.LanServerPort
                + "，30 分钟自动关）"
                + (LastClient.Length > 0 ? "，最近连接：" + LastClient : "");
        }

        public static string Start()
        {
            lock (Gate)
            {
                if (IsRunning) return StatusText();
                TcpListener l = new TcpListener(IPAddress.Any, NetDiag.LanServerPort);
                try { l.Start(); }
                catch (Exception ex)
                {
                    return "开启失败：" + ex.Message
                        + "（端口可能被占用，或防火墙拦截）";
                }
                listener = l;
                acceptThread = new System.Threading.Thread(AcceptLoop);
                acceptThread.IsBackground = true;
                acceptThread.Start();
                // 自动关只关自己这一代 listener，不误杀手动重开的新服务
                TcpListener mine = l;
                autoStop = new System.Threading.Timer(delegate
                {
                    lock (Gate) { if (listener == mine) StopLocked(); }
                }, null, 30 * 60 * 1000, System.Threading.Timeout.Infinite);
                Logger.Log("内网测速服务端已开启，端口 " + NetDiag.LanServerPort);
                return StatusText() + "。另一台电脑填本机 IP 测速；首次开启请在防火墙提示里允许。";
            }
        }

        public static string Stop()
        {
            lock (Gate) { StopLocked(); }
            return StatusText();
        }
        static void StopLocked()
        {
            TcpListener l = listener;
            listener = null;
            if (autoStop != null) { autoStop.Dispose(); autoStop = null; }
            if (l != null)
            {
                try { l.Stop(); } catch { }
                // 断现有连接：只停 listener 时 D 模式还会继续发满 20 秒
                TcpClient[] act;
                lock (Active) { act = Active.ToArray(); Active.Clear(); }
                foreach (TcpClient c in act) try { c.Close(); } catch { }
                Logger.Log("内网测速服务端已关闭");
            }
        }

        static void AcceptLoop()
        {
            TcpListener l = listener;
            while (l != null && listener == l)
            {
                TcpClient client;
                try { client = l.AcceptTcpClient(); }
                catch { break; }
                if (System.Threading.Interlocked.Increment(ref clients) > 16)
                {
                    System.Threading.Interlocked.Decrement(ref clients);
                    try { client.Close(); } catch { }
                    continue;
                }
                lock (Active) Active.Add(client);
                TcpClient accepted = client; // 闭包捕获副本，防下一轮 Accept 覆盖
                System.Threading.Thread t = new System.Threading.Thread(
                    (System.Threading.ThreadStart)delegate { Handle(accepted); });
                t.IsBackground = true;
                t.Start();
            }
        }

        static void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveBufferSize = 1024 * 1024;
                client.SendBufferSize = 1024 * 1024;
                string remote = "";
                try { remote = client.Client.RemoteEndPoint.ToString(); }
                catch { }
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    stream.WriteTimeout = 15000;
                    int mode = stream.ReadByte();
                    DateTime deadline = DateTime.Now.AddSeconds(20);
                    long bytes = 0;
                    if (mode == 'D')
                    {
                        byte[] payload = new byte[256 * 1024];
                        new Random(999).NextBytes(payload);
                        while (DateTime.Now < deadline)
                        {
                            stream.Write(payload, 0, payload.Length);
                            bytes += payload.Length;
                        }
                    }
                    else if (mode == 'U')
                    {
                        stream.ReadTimeout = 15000;
                        byte[] buf = new byte[256 * 1024];
                        int n;
                        while (DateTime.Now < deadline
                            && (n = stream.Read(buf, 0, buf.Length)) > 0)
                            bytes += n;
                    }
                    else return;
                    LastClient = remote + "（" + (mode == 'D' ? "下载" : "上传")
                        + " " + (bytes / 1048576) + " MB）";
                }
            }
            catch { }
            finally
            {
                lock (Active) Active.Remove(client);
                System.Threading.Interlocked.Decrement(ref clients);
                try { client.Close(); } catch { }
            }
        }
    }

    // ===== 状态型命令项检测 =====
    // 纯命令项若有可读的当前状态（netsh show / 注册表 / WMI / 服务），
    // TuneItem.StateProbe 指向这里的探测键，状态显示已优化/默认/自定义，
    // 应用后回读验证。无探测键的为一次性动作（清理/重启服务/清除凭据
    // 等），保留「勾选执行（一次性）」，不伪装已优化。
    // netsh/WMI/PowerShell 探测带短缓存：列表重建与计数会反复问状态，
    // 不能每次都起进程；应用命令后 Invalidate 强制回读最新值。
    public static class CmdState
    {
        static readonly object Gate = new object();
        static readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
        static readonly Dictionary<string, DateTime> CacheAt = new Dictionary<string, DateTime>();
        static readonly Dictionary<string, object> KeyLocks = new Dictionary<string, object>();
        static int generation = 0;

        public static void Invalidate()
        {
            lock (Gate) { Cache.Clear(); CacheAt.Clear(); generation++; }
            OrgPolicy.InvalidateCache();
        }

        // 按 key 加锁：同 key 并发只抓一次（防重复起进程/WMI），
        // 不同 key 并行抓（旧实现全程持全局锁，共享页的 PowerShell/
        // 防火墙 COM/WMI 服务表被迫串行，打开页面要等全部探完）。
        static string Cached(string key, int ttlSec, Func<string> fetch)
        {
            object keyLock;
            lock (Gate)
            {
                string v; DateTime at;
                if (Cache.TryGetValue(key, out v) && CacheAt.TryGetValue(key, out at)
                    && (DateTime.Now - at).TotalSeconds < ttlSec)
                    return v;
                if (!KeyLocks.TryGetValue(key, out keyLock))
                {
                    keyLock = new object();
                    KeyLocks[key] = keyLock;
                }
            }
            lock (keyLock)
            {
                lock (Gate)
                {
                    string v; DateTime at;
                    if (Cache.TryGetValue(key, out v) && CacheAt.TryGetValue(key, out at)
                        && (DateTime.Now - at).TotalSeconds < ttlSec)
                        return v;
                }
                int gen;
                lock (Gate) gen = generation;
                string fresh = null;
                try { fresh = fetch(); } catch { fresh = null; }
                lock (Gate)
                {
                    // 抓取期间发生过 Invalidate（应用改了系统状态）：
                    // 这份结果可能是旧值，不写回缓存毒害后续回读。
                    // 服务 pending 快照不缓存：终态一到下次探测即读新值，
                    // 不被 30 秒缓存钉在过渡状态。
                    if (gen == generation
                        && !(fresh != null && fresh.IndexOf("Pending") >= 0))
                    {
                        Cache[key] = fresh;
                        // 探测失败（null）只缓存约 5 秒防连环起进程，
                        // 不按完整 TTL 钉住未知（服务刚恢复/权限变化后
                        // 半分钟内回读仍报未知、Verify 假失败）。
                        CacheAt[key] = fresh == null && ttlSec > 5
                            ? DateTime.Now.AddSeconds(-(ttlSec - 5))
                            : DateTime.Now;
                    }
                }
                return fresh;
            }
        }

        // 慢探测 = 起进程（netsh/PowerShell/manage-bde 等）/ WMI /
        // 防火墙 COM 全表枚举 / 组织策略递归计数。列表页先显示、
        // 后台并行探这类项；纯注册表探测（Nagle/DNS/来宾/匿名等）
        // 毫秒级，仍同步显示。
        public static bool IsSlow(TuneItem t)
        {
            if (t == null || string.IsNullOrEmpty(t.StateProbe)) return false;
            string kind = t.StateProbe.Split(':')[0];
            switch (kind)
            {
                case "net_autotuning": case "net_ecn": case "net_rss":
                case "net_rsc_off": case "net_congestion": case "net_ipv6_off":
                case "feature": case "firewall": case "fwgroup":
                case "guest_off": case "guest_on": case "lockout": case "bitlocker_decrypt":
                case "defrag_schedule_off": case "trim_on":
                case "lan_profile_private": case "svc_auto": case "svc_stop": case "svc_opt":
                case "restore_point_off": case "homegroup_off": case "troubleshoot_svc_off":
                case "org_policy": case "org_edge": case "org_mdm":
                case "mp_pua": case "mp_cloud": case "mp_rtp_off":
                case "qos_off": case "llmnr_fw": case "edge_pref":
                    return true;
                default:
                    return false;
            }
        }

        // 探测源键：同源项共用一次抓取（服务全表/防火墙规则表/
        // netsh 全局）。入队层按源合并，一个源只占一个探测名额，
        // 不再 9 个服务项占满信号量、7 个在缓存锁上干等。
        public static string ProbeSourceKey(TuneItem t)
        {
            if (t == null || string.IsNullOrEmpty(t.StateProbe))
                return "reg:" + (t == null ? "" : t.Id);
            string kind = t.StateProbe.Split(':')[0];
            switch (kind)
            {
                case "svc_auto": case "svc_stop": case "svc_opt":
                case "homegroup_off": case "troubleshoot_svc_off":
                    return "services";
                case "fwgroup": case "llmnr_fw":
                    return "fwgroups";
                case "firewall":
                    return "fw-allprofiles";
                case "net_autotuning": case "net_ecn": case "net_rss":
                case "net_rsc_off": case "net_congestion":
                    return "netsh-global";
                case "guest_off": case "guest_on":
                    return "guest";
                case "mp_pua": case "mp_cloud": case "mp_rtp_off":
                    return "defender-pref";
                default:
                    return t.StateProbe;
            }
        }

        static string RunOut(string command, int timeoutSec)
        {
            string output;
            Runner.Run(command, out output, timeoutSec);
            return output ?? "";
        }

        // 已优化 / 默认 / 自定义；null = 无探测或探测失败（回退勾选执行）
        public static string State(TuneItem t)
        {
            if (t == null || string.IsNullOrEmpty(t.StateProbe)) return null;
            try { return ProbeState(t.StateProbe); }
            catch { return null; }
        }

        // 当前原始值说明（详情页/验证明细用），null = 读不到
        public static string Detail(TuneItem t)
        {
            if (t == null || string.IsNullOrEmpty(t.StateProbe)) return null;
            try { return ProbeDetail(t.StateProbe); }
            catch { return null; }
        }

        static string ProbeState(string probe)
        {
            string[] p = probe.Split(':');
            switch (p[0])
            {
                case "net_autotuning":
                    return MapValue(NetshGlobalValue(new string[] {
                        "Receive Window Auto-Tuning Level", "接收窗口自动调谐级别", "接收窗口自动调整级别" }),
                        "normal", "disabled");
                case "net_ecn":
                    return MapValue(NetshGlobalValue(new string[] { "ECN Capability", "ECN 功能" }),
                        "enabled", "disabled,default");
                case "net_rss":
                    return MapValue(NetshGlobalValue(new string[] {
                        "Receive-Side Scaling State", "接收端缩放状态" }),
                        "enabled", "disabled");
                case "net_rsc_off":
                    return MapValue(NetshGlobalValue(new string[] {
                        "Receive Segment Coalescing State", "接收段合并状态" }),
                        "disabled", "enabled");
                case "net_congestion":
                    return MapValue(CongestionProvider(), p[1], "default,newreno,ctcp,cubic");
                case "net_nagle": return NagleState();
                case "net_netbios_off": return NetbiosState();
                case "net_ipv6_off": return Ipv6OffState();
                case "dns": return DnsState(p[1]);
                case "proxy_off":
                    {
                        string v = Reg.Read(new RegEntry("HKCU",
                            @"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                            "ProxyEnable", "DWORD", "0", "1"));
                        if (v == null || v == "0") return "已优化";
                        if (v == "1") return "默认";
                        return "自定义";
                    }
                case "feature": return FeatureState(p[1], p[2] == "on");
                case "firewall": return FirewallState(p[1] == "on");
                case "fwgroup": return FwGroupState(p[1]);
                case "guest_off": return GuestState(false);
                case "guest_on": return GuestState(true);
                case "lockout": return LockoutState();
                case "bitlocker_decrypt": return BitlockerState();
                case "boot_autochk_off":
                    {
                        string v = Reg.Read(new RegEntry("HKLM",
                            @"SYSTEM\CurrentControlSet\Control\Session Manager",
                            "BootExecute", "MULTI_SZ", "", null)) ?? "";
                        if (v.IndexOf("/k:", StringComparison.OrdinalIgnoreCase) >= 0) return "已优化";
                        if (v.IndexOf("autocheck autochk *", StringComparison.OrdinalIgnoreCase) >= 0) return "默认";
                        return "自定义";
                    }
                case "restore_point_off": return RestorePointState();
                case "homegroup_off":
                    return ServicesStartState(new string[] { "HomeGroupListener", "HomeGroupProvider" }, 4);
                case "troubleshoot_svc_off":
                    return ServicesStartState(new string[] {
                        "DPS", "WdiServiceHost", "WdiSystemHost" }, 4);
                case "reserved_storage_off":
                    {
                        string v = Reg.Read(new RegEntry("HKLM",
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\ReserveManager",
                            "ShippedWithReserves", "DWORD", "0", "1"));
                        if (v == "0") return "已优化";
                        if (v == null || v == "1") return "默认";
                        return "自定义";
                    }
                case "onedrive_removed": return OneDriveState();
                case "hibernate_off":
                    {
                        string v = Reg.Read(new RegEntry("HKLM",
                            @"SYSTEM\CurrentControlSet\Control\Power",
                            "HibernateEnabled", "DWORD", "0", "1"));
                        if (v == "0") return "已优化";
                        if (v == null || v == "1") return "默认";
                        return "自定义";
                    }
                case "defrag_schedule_off": return DefragScheduleState();
                case "trim_on": return TrimState();
                case "lan_profile_private": return LanProfileState();
                case "svc_auto": return SvcAutoState(p[1]);
                case "svc_stop": return SvcStopState(p[1]);
                case "svc_opt": return SvcOptState(p[1], int.Parse(p[2]), int.Parse(p[3]));
                case "smb2_on":
                    {
                        string v = Reg.Read(new RegEntry("HKLM",
                            @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters",
                            "SMB2", "DWORD", "1", null));
                        if (v == null || v == "1") return "已优化";
                        if (v == "0") return "默认";
                        return "自定义";
                    }
                case "lan_guest_auth": return GuestAuthState();
                case "smb_signing_on": return SmbSigningState();
                case "lan_anonymous": return AnonymousState();
                case "lan_blank_password": return BlankPasswordState();
                case "find_my_device": return FindMyDeviceState();
                case "shellstate_confirm": return ShellStateConfirmState();
                case "recall_off": return RecallState();
                case "mp_pua": return PsTokenState("mp_pua", MpProbeScript("pua"));
                case "mp_cloud": return PsTokenState("mp_cloud", MpProbeScript("cloud"));
                case "mp_rtp_off": return PsTokenState("mp_rtp_off", MpProbeScript("rtp"));
                case "qos_off": return PsTokenState("qos_off", QosProbeScript());
                case "llmnr_fw": return PsTokenState("llmnr_fw", LlmnrProbeScript());
                case "edge_pref": return PsTokenState("edge_pref:" + p[1], EdgeProbeScript(p[1]));
                // 残留读失败 = -1 未知（null -> 显示未知/Verify 失败），
                // 绝不因读不到就报已清理干净。
                case "org_policy": return OrgState("policy");
                case "org_edge": return OrgState("edge");
                case "org_mdm": return OrgState("mdm");
            }
            return null;
        }

        // 查找我的设备：普通配置键 LocationSyncEnabled 是设置
        // 开关本身（0=关、1/不存在=开）；策略值 AllowFindMyDevice
        // 只要存在（旧版 WinTune 写的 0）设置页就提示组织管理，
        // 残留未清一律自定义，勾选优化删策略值并保持关闭。
        static string FindMyDeviceState()
        {
            string policy = RegVal(@"SOFTWARE\Policies\Microsoft\FindMyDevice",
                "AllowFindMyDevice");
            if (policy != null) return "自定义";
            string v = RegVal(@"SOFTWARE\Microsoft\MdmCommon\SettingValues",
                "LocationSyncEnabled");
            if (v == "0") return "已优化";
            if (v == null || v == "1") return "默认";
            return "自定义";
        }

        // PowerShell 探针统一输出 STATE=opt|def|custom，读不到返回 null（未知）。
        static string PsTokenState(string key, string script)
        {
            string output = Cached(key, 30, delegate
            { return RunOut("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"" + script + "\"", 30); });
            if (string.IsNullOrEmpty(output)) return null;
            // 按行锚定且只认唯一 STATE 行：PS 报错回显脚本行时
            // 脚本字面量 'STATE=opt' 不能被误判已优化。
            System.Text.RegularExpressions.MatchCollection ms =
                System.Text.RegularExpressions.Regex.Matches(output,
                    @"(?m)^STATE=(opt|def|custom|unknown)\s*$");
            if (ms.Count != 1) return null;
            string v = ms[0].Groups[1].Value;
            if (v == "opt") return "已优化";
            if (v == "def") return "默认";
            if (v == "custom") return "自定义";
            return null;
        }
        static string MpProbeScript(string kind)
        {
            string check;
            if (kind == "pua")
                check = "$ok=($p.PUAProtection -eq 1); $def=($p.PUAProtection -eq 0); "
                    + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender' -Name PUAProtection -ErrorAction SilentlyContinue; ";
            else if (kind == "cloud")
                check = "$ok=($p.MAPSReporting -eq 2 -and $p.SubmitSamplesConsent -eq 1); $def=($p.MAPSReporting -eq 0); "
                    + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SpynetReporting -ErrorAction SilentlyContinue; "
                    + "if(-not $pol){$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Spynet' -Name SubmitSamplesConsent -ErrorAction SilentlyContinue}; ";
            else
                check = "$ok=[bool]$p.DisableRealtimeMonitoring; $def=-not $ok; "
                    + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender' -Name DisableAntiSpyware -ErrorAction SilentlyContinue; "
                    + "if(-not $pol){$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Real-Time Protection' -Name DisableRealtimeMonitoring -ErrorAction SilentlyContinue}; ";
            return "try{ $p=Get-MpPreference -ErrorAction Stop; " + check
                + "if($pol){'STATE=custom'}elseif($ok){'STATE=opt'}elseif($def){'STATE=def'}else{'STATE=custom'} }catch{'STATE=unknown'}";
        }
        static string QosProbeScript()
        {
            return "try{ $a=@(Get-NetAdapter -ErrorAction Stop); if($a.Count -eq 0){'STATE=unknown'; return}; "
                + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\Psched' -Name NonBestEffortLimit -ErrorAction SilentlyContinue; "
                + "$set=0; foreach($x in $a){ $v=(Get-ItemProperty -LiteralPath ('HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Psched\\Parameters\\Adapters\\'+$x.InterfaceGuid) -Name NonBestEffortLimit -ErrorAction SilentlyContinue).NonBestEffortLimit; if($v -eq 0){$set++} }; "
                + "if($pol){'STATE=custom'}elseif($set -eq $a.Count){'STATE=opt'}elseif($set -eq 0){'STATE=def'}else{'STATE=custom'} }catch{'STATE=unknown'}";
        }
        static string LlmnrProbeScript()
        {
            return "try{ $r=@(Get-NetFirewallRule -DisplayName 'WinTune Block LLMNR*' -ErrorAction SilentlyContinue | Where-Object {$_.Enabled -eq 'True'}); "
                + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\DNSClient' -Name EnableMulticast -ErrorAction SilentlyContinue; "
                + "if($pol){'STATE=custom'}elseif($r.Count -ge 2){'STATE=opt'}elseif($r.Count -eq 0){'STATE=def'}else{'STATE=custom'} }catch{'STATE=unknown'}";
        }
        static string EdgeProbeScript(string kind)
        {
            string obj, name, polName;
            if (kind == "sidebar") { obj = "browser"; name = "show_hub_apps_tower"; polName = "HubsSidebarEnabled"; }
            else if (kind == "boost") { obj = "startup_boost"; name = "enabled"; polName = "StartupBoostEnabled"; }
            else { obj = "background_mode"; name = "enabled"; polName = "BackgroundModeEnabled"; }
            string profiles = kind == "background"
                ? "@(Join-Path $ud 'Local State')"
                : "@(Get-ChildItem -LiteralPath $ud -Directory -ErrorAction SilentlyContinue | Where-Object {$_.Name -eq 'Default' -or $_.Name -like 'Profile*'} | ForEach-Object { Join-Path $_.FullName 'Preferences' } | Where-Object { Test-Path -LiteralPath $_ })";
            string sid = Reg.Sys != null && !string.IsNullOrEmpty(Reg.Sys.UserSid)
                ? Reg.Sys.UserSid : "";
            return "try{ $sid='" + sid + "'; "
                + "if(-not $sid){$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value}; "
                + "$prof=(Get-ItemProperty -LiteralPath (\"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\\"+$sid) -ErrorAction Stop).ProfileImagePath; "
                + "$ud=Join-Path $prof 'AppData\\Local\\Microsoft\\Edge\\User Data'; "
                + "$files=" + profiles + "; if($files.Count -eq 0){'STATE=unknown'; return}; "
                + "$pol=Get-ItemProperty -LiteralPath 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge' -Name " + polName + " -ErrorAction SilentlyContinue; "
                + "$off=0; $on=0; foreach($f in $files){ $j=Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json; "
                + "$v=$null; if($j." + obj + "){ $v=$j." + obj + "." + name + " }; "
                + "if($v -eq $false){$off++}else{$on++} }; "
                + "if($pol){'STATE=custom'}elseif($off -eq $files.Count){'STATE=opt'}elseif($off -eq 0){'STATE=def'}else{'STATE=custom'} }catch{'STATE=unknown'}";
        }
        // 删除确认：ShellState 二进制第 5 字节 0x04 位，置位=不确认。
        static string ShellStateConfirmState()
        {
            string pol = Reg.Read(new RegEntry("HKCU",
                @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                "ConfirmFileDelete", "DWORD", "1", "0"));
            if (pol != null) return "自定义";
            string hex = Reg.Read(new RegEntry("HKCU",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer",
                "ShellState", "BINARY", "", null));
            if (string.IsNullOrEmpty(hex)) return "默认"; // 无值=系统默认不确认
            if (hex.Length < 10) return "自定义"; // 值被截断/损坏，不猜默认
            int b;
            if (!int.TryParse(hex.Substring(8, 2),
                System.Globalization.NumberStyles.HexNumber, null, out b))
                return "自定义";
            return (b & 0x04) == 0 ? "已优化" : "默认";
        }
        static string RecallState()
        {
            string pol = RegVal(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI",
                "DisableAIDataAnalysis");
            if (pol != null) return "自定义";
            return FeatureState("Recall", false);
        }
        static string OrgState(string kind)
        {
            int n = OrgPolicy.ResidualCount(kind);
            if (n < 0) return null;
            return n == 0 ? "已优化" : "默认";
        }
        static string OrgDetail(string label, string kind, string unit)
        {
            int n = OrgPolicy.ResidualCount(kind);
            return n < 0 ? label + "读取失败，未知（不算已清理）"
                : label + n + " " + unit;
        }
        static string ProbeDetail(string probe)
        {
            string[] p = probe.Split(':');
            switch (p[0])
            {
                case "net_autotuning": return "autotuninglevel = " + Show(NetshGlobalValue(new string[] {
                    "Receive Window Auto-Tuning Level", "接收窗口自动调谐级别", "接收窗口自动调整级别" }));
                case "net_ecn": return "ecncapability = " + Show(NetshGlobalValue(new string[] { "ECN Capability", "ECN 功能" }));
                case "net_rss": return "rss = " + Show(NetshGlobalValue(new string[] {
                    "Receive-Side Scaling State", "接收端缩放状态" }));
                case "net_rsc_off": return "rsc = " + Show(NetshGlobalValue(new string[] {
                    "Receive Segment Coalescing State", "接收段合并状态" }));
                case "net_congestion": return "congestionprovider (internet) = " + Show(CongestionProvider());
                case "net_ipv6_off": return Ipv6OffDetail();
                case "feature": return p[1] + " 功能状态 = " + Show(FeatureInstallState(p[1]));
                case "fwgroup": return "规则组已启用 " + Show(FwGroupCounts(p[1])) + " 条";
                case "lan_guest_auth": return "AllowInsecureGuestAuth 策略残留=" + Show(RegVal(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth")) + "，Parameters=" + Show(RegVal(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth")) + "，RequireSecuritySignature=" + Show(RegVal(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature")) + "（不存在按版本默认：24H2+ 专业版默认阻止来宾、全部版本默认要求 SMB 签名，来宾不支持签名）";
                case "smb_signing_on": return "RequireSecuritySignature=" + Show(RegVal(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature")) + "（不存在时 24H2+ 默认要求签名，旧版本默认不要求）";
                case "lan_anonymous": return "RestrictAnonymous=" + Show(RegVal(LSA, "restrictanonymous")) + "，RestrictAnonymousSAM=" + Show(RegVal(LSA, "restrictanonymoussam")) + "，EveryoneIncludesAnonymous=" + Show(RegVal(LSA, "everyoneincludesanonymous")) + "（不存在=0/1/0）";
                case "lan_blank_password": return "LimitBlankPasswordUse=" + Show(RegVal(LSA, "LimitBlankPasswordUse")) + "，ForceGuest=" + Show(RegVal(LSA, "ForceGuest")) + "（不存在=1/0）";
                case "find_my_device": return "LocationSyncEnabled=" + Show(RegVal(@"SOFTWARE\Microsoft\MdmCommon\SettingValues", "LocationSyncEnabled")) + "（不存在=1 开启），AllowFindMyDevice 策略残留=" + Show(RegVal(@"SOFTWARE\Policies\Microsoft\FindMyDevice", "AllowFindMyDevice")) + "（存在即触发组织管理提示，优化时删除）";
                case "org_policy": return OrgDetail("残留组策略值/文件 ", "policy", "个（空骨架键不计，含 Registry.pol 等文件）");
                case "org_edge": return OrgDetail("残留 Edge 策略值 ", "edge", "个（空骨架键不计）");
                case "org_mdm": return OrgDetail("残留 MDM 登记/策略/任务 ", "mdm", "处（系统骨架/默认值不计）");
                case "restore_point_off": return RestorePointDetail();
                case "homegroup_off": return "家庭组服务状态 = " + Show(ServicesStartState(
                    new string[] { "HomeGroupListener", "HomeGroupProvider" }, 4))
                    + "（服务缺失/pending 为未知，不算已禁用）";
                default:
                    string s = ProbeState(probe);
                    return s == null ? null : "当前状态 = " + s;
            }
        }
        static string Show(string v) { return string.IsNullOrEmpty(v) ? "（读不到）" : v; }

        // value == optimized -> 已优化；value in defaults -> 默认；
        // 其它已知值 -> 自定义；读不到 -> null
        static string MapValue(string value, string optimized, string defaults)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (value == optimized) return "已优化";
            foreach (string d in defaults.Split(','))
                if (value == d) return "默认";
            return "自定义";
        }

        // ---- netsh ----
        static string NetshGlobal()
        {
            return Cached("netsh-global", 30, delegate
            { return RunOut("netsh.exe interface tcp show global", 15); });
        }
        static string NetshGlobalValue(string[] labels)
        {
            return ParseLabel(NetshGlobal(), labels);
        }
        static string CongestionProvider()
        {
            string output = Cached("netsh-supplemental", 30, delegate
            { return RunOut("netsh.exe interface tcp show supplemental", 15); });
            if (string.IsNullOrEmpty(output)) return null;
            string template = "", provider = null, only = null;
            foreach (string raw in output.Split('\n'))
            {
                string label, value;
                if (!SplitLabel(raw, out label, out value)) continue;
                if (label == "template" || label == "模板") template = value;
                else if (label == "congestion control provider" || label == "拥塞控制提供程序")
                {
                    only = value;
                    if (template == "internet") provider = value;
                }
            }
            return provider ?? only;
        }
        static string ParseLabel(string output, string[] labels)
        {
            if (string.IsNullOrEmpty(output)) return null;
            foreach (string raw in output.Split('\n'))
            {
                string label, value;
                if (!SplitLabel(raw, out label, out value)) continue;
                foreach (string want in labels)
                    if (string.Equals(label, want, StringComparison.OrdinalIgnoreCase))
                        return NormalizeValue(value);
            }
            return null;
        }
        static bool SplitLabel(string line, out string label, out string value)
        {
            label = null; value = null;
            int i = line.IndexOf(':');
            int j = line.IndexOf('：');
            if (i < 0 || (j >= 0 && j < i)) i = j;
            if (i <= 0) return false;
            label = line.Substring(0, i).Trim().ToLowerInvariant();
            value = NormalizeValue(line.Substring(i + 1));
            return label.Length > 0 && value.Length > 0;
        }
        static string NormalizeValue(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v == "已启用" || v == "启用" || v == "开启" || v == "yes" || v == "是" || v == "on" || v == "开") return "enabled";
            if (v == "已禁用" || v == "禁用" || v == "关闭" || v == "no" || v == "否" || v == "off" || v == "关") return "disabled";
            return v.Replace(" ", "");
        }

        // ---- 网卡注册表（Nagle / NetBIOS / DNS）----
        static List<RegistryKey> TcpipInterfaces(bool activeOnly)
        {
            List<RegistryKey> list = new List<RegistryKey>();
            List<RegistryKey> all = new List<RegistryKey>();
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32))
            using (RegistryKey root = baseKey.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", false))
            {
                if (root == null) return list;
                foreach (string name in root.GetSubKeyNames())
                {
                    RegistryKey k = root.OpenSubKey(name, false);
                    if (k == null) continue;
                    all.Add(k);
                    if (HasIp(k)) list.Add(k);
                }
            }
            if (activeOnly && list.Count > 0)
            {
                foreach (RegistryKey k in all) if (!list.Contains(k)) k.Close();
                return list;
            }
            return all;
        }
        static bool HasIp(RegistryKey k)
        {
            try
            {
                object ip = k.GetValue("IPAddress");
                string[] arr = ip as string[];
                if (arr != null)
                    foreach (string s in arr)
                        if (!string.IsNullOrEmpty(s) && s != "0.0.0.0") return true;
                string dhcp = Convert.ToString(k.GetValue("DhcpIPAddress"));
                return !string.IsNullOrEmpty(dhcp) && dhcp != "0.0.0.0";
            }
            catch { return false; }
        }
        static int? DwordOf(RegistryKey k, string name)
        {
            object v = k.GetValue(name);
            if (v == null) return null;
            try { return Convert.ToInt32(v); } catch { return null; }
        }

        static string NagleState()
        {
            List<RegistryKey> ifs = TcpipInterfaces(true);
            try
            {
                if (ifs.Count == 0) return null;
                int opt = 0, untouched = 0, other = 0;
                foreach (RegistryKey k in ifs)
                {
                    int? ack = DwordOf(k, "TcpAckFrequency");
                    int? delay = DwordOf(k, "TCPNoDelay");
                    if (ack == 1 && delay == 1) opt++;
                    else if (ack == null && delay == null) untouched++;
                    else other++;
                }
                if (opt > 0 && other == 0 && untouched == 0) return "已优化";
                if (opt == 0 && other == 0) return "默认";
                return "自定义";
            }
            finally { foreach (RegistryKey k in ifs) k.Close(); }
        }

        static string NetbiosState()
        {
            // 只数活动网卡（与命令 IPEnabled 口径一致）：残留/已禁用
            // 接口的 NetbiosOptions 缺失曾恒判自定义、Verify 恒失败。
            HashSet<string> active = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
            List<RegistryKey> ifs = TcpipInterfaces(true);
            try
            {
                foreach (RegistryKey k in ifs)
                {
                    string n = k.Name;
                    int i = n.LastIndexOf('\\');
                    if (i >= 0) active.Add(n.Substring(i + 1));
                }
            }
            finally { foreach (RegistryKey k in ifs) k.Close(); }
            int disabled = 0, dhcp = 0, enabled = 0, other = 0, total = 0;
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32))
            using (RegistryKey root = baseKey.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\NetBT\Parameters\Interfaces", false))
            {
                if (root == null) return null;
                foreach (string name in root.GetSubKeyNames())
                {
                    if (active.Count > 0)
                    {
                        bool isActive = false;
                        foreach (string guid in active)
                            if (name.IndexOf(guid, StringComparison.OrdinalIgnoreCase) >= 0)
                            { isActive = true; break; }
                        if (!isActive) continue;
                    }
                    using (RegistryKey k = root.OpenSubKey(name, false))
                    {
                        if (k == null) continue;
                        int? v = DwordOf(k, "NetbiosOptions");
                        total++;
                        if (v == 2) disabled++;
                        else if (v == 1) enabled++;
                        else if (v == null || v == 0) dhcp++;
                        else other++; // 非 0/1/2/缺失 = 未知值，自定义
                    }
                }
            }
            if (total == 0) return null;
            if (other > 0) return "自定义";
            if (disabled == total) return "已优化";
            if (disabled == 0 && enabled == 0) return "默认";
            if (disabled == 0) return "默认"; // 全部显式启用：未优化
            return "自定义";
        }

        // 禁用 IPv6 双回读：DisabledComponents 与全部网卡 ms_tcpip6
        // 绑定必须同时到位才算已优化/默认，只改一半（注册表 255 但
        // 网卡仍勾着、或网卡取消但注册表已删）= 自定义，勾选应用/
        // 还原会把另一半补齐。绑定读不到（PowerShell 失败/无绑定）
        // 同样报自定义并在详情说明，不回退只看注册表假报已优化。
        // 返回 "enabled,total" 或 "ERR:原因"。
        static string Ipv6BindingCounts()
        {
            return Cached("ipv6-binding", 30, delegate
            {
                string output;
                int code = Runner.Run(
                    "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                    + "try{ $b=@(Get-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6 -ErrorAction Stop); "
                    + "$on=@($b | Where-Object { $_.Enabled }).Count; "
                    + "Write-Output ($on.ToString()+','+$b.Count.ToString()) }"
                    + "catch{ Write-Output ('ERR:'+$_.Exception.Message); exit 1 }\"",
                    out output, 30);
                output = (output ?? "").Trim();
                if (code != 0 && !output.StartsWith("ERR:"))
                    return "ERR:PowerShell 退出码 " + code + " " + output;
                return output.Length == 0 ? "ERR:无输出" : output;
            });
        }
        static string Ipv6OffState()
        {
            string v = RegVal(@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters",
                "DisabledComponents");
            int n;
            bool regOpt = v != null && int.TryParse(v.Trim(), out n) && n == 255;
            bool regDef = v == null
                || (int.TryParse(v.Trim(), out n) && n == 0);
            string counts = Ipv6BindingCounts();
            int on, total;
            if (!ParseIpv6Counts(counts, out on, out total)) return "自定义";
            if (regOpt && on == 0) return "已优化"; // total=0 无网卡绑定时以注册表为准
            if (regDef && on == total) return "默认";
            return "自定义";
        }
        static bool ParseIpv6Counts(string counts, out int on, out int total)
        {
            on = 0; total = 0;
            if (string.IsNullOrEmpty(counts) || counts.StartsWith("ERR:")) return false;
            string[] p = counts.Split(',');
            return p.Length == 2 && int.TryParse(p[0].Trim(), out on)
                && int.TryParse(p[1].Trim(), out total);
        }
        static string Ipv6OffDetail()
        {
            string v = RegVal(@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters",
                "DisabledComponents");
            string counts = Ipv6BindingCounts();
            int on, total;
            string bind = ParseIpv6Counts(counts, out on, out total)
                ? "网卡 IPv6 绑定已勾选 " + on + "/" + total + " 块"
                : "网卡 IPv6 绑定读不到（" + counts + "）";
            return "DisabledComponents=" + (v ?? "不存在")
                + "（255=禁用、不存在/0=默认），" + bind
                + "；两边同时到位才算已优化/默认，只改一半为自定义";
        }

        static string DnsState(string preset)
        {
            if (preset != "ali" && preset != "114") return null;
            string[] target = preset == "ali"
                ? new string[] { "223.5.5.5", "223.6.6.6" }
                : new string[] { "114.114.114.114", "114.114.115.115" };
            string[] otherPreset = preset == "ali"
                ? new string[] { "114.114.114.114", "114.114.115.115" }
                : new string[] { "223.5.5.5", "223.6.6.6" };
            List<RegistryKey> ifs = TcpipInterfaces(true);
            try
            {
                if (ifs.Count == 0) return null;
                int statik = 0, matchTarget = 0, matchOther = 0;
                foreach (RegistryKey k in ifs)
                {
                    string ns = Convert.ToString(k.GetValue("NameServer"));
                    if (string.IsNullOrEmpty(ns) || ns.Trim().Length == 0) continue;
                    statik++;
                    string[] parts = ns.Split(new char[] { ',', ' ', ';' },
                        StringSplitOptions.RemoveEmptyEntries);
                    if (SameSet(parts, target)) matchTarget++;
                    else if (SameSet(parts, otherPreset)) matchOther++;
                }
                if (statik == 0) return "默认"; // 自动获取
                // 必须全部活动网卡都命中才算已优化：旧逻辑只看设了
                // 静态 DNS 的网卡，一块命中、其余自动获取也报已优化。
                if (matchTarget == ifs.Count) return "已优化";
                if (matchOther == ifs.Count) return "默认"; // 另一预设
                return "自定义";
            }
            finally { foreach (RegistryKey k in ifs) k.Close(); }
        }
        // 多重集比较：重复元素须逐个配对（223.5.5.5,223.5.5.5
        // 不等于 223.5.5.5,223.6.6.6，旧集合比较会误判命中）。
        static bool SameSet(string[] a, string[] b)
        {
            if (a.Length != b.Length) return false;
            List<string> rest = new List<string>();
            foreach (string y in b) rest.Add(y.Trim());
            foreach (string x in a)
            {
                int i = rest.IndexOf(x.Trim());
                if (i < 0) return false;
                rest.RemoveAt(i);
            }
            return rest.Count == 0;
        }

        // ---- Windows 可选功能（WMI，缓存）----
        static string FeatureInstallState(string feature)
        {
            return Cached("feature:" + feature, 60, delegate
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='" + feature + "'"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        int state = Convert.ToInt32(mo["InstallState"]);
                        // 1=Enabled 2=Disabled 3=Absent；4=Unknown/pending
                        // 等一律未知，不能当 absent 假报已关闭。
                        if (state == 1) return "enabled";
                        if (state == 2) return "disabled";
                        if (state == 3) return "absent";
                        return null;
                    }
                }
                return null;
            });
        }
        static string FeatureState(string feature, bool wantOn)
        {
            string s = FeatureInstallState(feature);
            if (s == null) return null;
            if (wantOn) return s == "enabled" ? "已优化" : "默认";
            // 关闭类：已禁用或功能不存在都算已优化
            return s == "enabled" ? "默认" : "已优化";
        }

        // ---- 防火墙 ----
        static string FirewallState(bool wantOn)
        {
            string output = Cached("fw-allprofiles", 30, delegate
            { return RunOut("netsh.exe advfirewall show allprofiles state", 15); });
            if (string.IsNullOrEmpty(output)) return null;
            int on = 0, off = 0, unknown = 0;
            foreach (string raw in output.Split('\n'))
            {
                // advfirewall show 输出是「State   ON」空格分隔、无冒号
                System.Text.RegularExpressions.Match m =
                    System.Text.RegularExpressions.Regex.Match(raw.Trim(),
                        @"^(State|状态)\s*[:：]?\s+(\S+)$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string value = NormalizeValue(m.Groups[2].Value);
                if (value == "enabled") on++;
                else if (value == "disabled") off++;
                else unknown++;
            }
            // 三个配置文件必须全部读到：跳过/解析不了任一 = 未知，
            // 不能只凭读到的那一个报全部开启/关闭。
            if (unknown > 0 || on + off != 3) return null;
            bool allOn = off == 0, allOff = on == 0;
            if (wantOn) return allOn ? "已优化" : (allOff ? "默认" : "自定义");
            return allOff ? "已优化" : (allOn ? "默认" : "自定义");
        }
        // netsh show rule 不接受 group= 参数（只有 set rule 支持），
        // 旧探测恒返回空、回退「勾选执行（一次性）」。改走防火墙
        // COM 接口 HNetCfg.FwPolicy2：按 Grouping 资源串匹配规则组，
        // 数 Enabled。全部启用=已优化，部分=自定义，未启用=默认。
        static string FwGroupCounts(string group)
        {
            // 两组共用一趟全表枚举（旧实现每组各枚举全部规则一遍，
            // 反射逐条读 Grouping，是共享页最慢的探测之一）。
            // 缓存值格式："发现yes/total|共享yes/total"，无规则为 0/0。
            string both = Cached("fwgroups", 30, delegate
            {
                int discYes = 0, discNo = 0, shareYes = 0, shareNo = 0;
                bool readFailed = false;
                Type policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (policyType == null) return null;
                object policy = Activator.CreateInstance(policyType);
                try
                {
                    object rules = policyType.InvokeMember("Rules",
                        System.Reflection.BindingFlags.GetProperty, null, policy, null);
                    System.Collections.IEnumerable list = rules as System.Collections.IEnumerable;
                    if (list == null) return null;
                    foreach (object rule in list)
                    {
                        try
                        {
                            Type rt = rule.GetType();
                            string grouping = Convert.ToString(rt.InvokeMember("Grouping",
                                System.Reflection.BindingFlags.GetProperty, null, rule, null));
                            bool isDisc = string.Equals(grouping, "@FirewallAPI.dll,-32752",
                                StringComparison.OrdinalIgnoreCase);
                            bool isShare = !isDisc && string.Equals(grouping,
                                "@FirewallAPI.dll,-28502", StringComparison.OrdinalIgnoreCase);
                            if (!isDisc && !isShare) continue;
                            bool enabled = Convert.ToBoolean(rt.InvokeMember("Enabled",
                                System.Reflection.BindingFlags.GetProperty, null, rule, null));
                            if (isDisc) { if (enabled) discYes++; else discNo++; }
                            else { if (enabled) shareYes++; else shareNo++; }
                        }
                        catch { readFailed = true; } // 跳过一条可能正是目标组规则
                        finally
                        {
                            if (rule != null && System.Runtime.InteropServices.Marshal.IsComObject(rule))
                                System.Runtime.InteropServices.Marshal.ReleaseComObject(rule);
                        }
                    }
                }
                finally
                {
                    if (System.Runtime.InteropServices.Marshal.IsComObject(policy))
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(policy);
                }
                if (readFailed) return null; // 未知，不凭残缺计数判状态
                return discYes + "/" + (discYes + discNo)
                    + "|" + shareYes + "/" + (shareYes + shareNo);
            });
            if (string.IsNullOrEmpty(both)) return null;
            string[] parts = both.Split('|');
            string counts = group == "discovery" ? parts[0] : parts[1];
            return counts == "0/0" ? null : counts;
        }
        static string FwGroupState(string group)
        {
            string counts = FwGroupCounts(group);
            if (string.IsNullOrEmpty(counts)) return null;
            string[] p = counts.Split('/');
            int yes = int.Parse(p[0]), total = int.Parse(p[1]);
            if (yes == total) return "已优化";
            if (yes == 0) return "默认";
            return "自定义";
        }

        // ---- 账户 / 策略命令 ----
        const string LSA = @"SYSTEM\CurrentControlSet\Control\Lsa";
        internal static string RegVal(string path, string name)
        {
            return Reg.Read(new RegEntry("HKLM", path, name, "DWORD", null, null));
        }
        // Effective DWORD: absent -> absentDefault; unparsable -> null.
        static int? EffVal(string path, string name, int absentDefault)
        {
            string v = RegVal(path, name);
            if (v == null) return absentDefault;
            int n;
            return int.TryParse(v.Trim(), out n) ? (int?)n : null;
        }

        // Win11 24H2 = build 26100: Pro joins Enterprise/Education in
        // blocking insecure guest logons by default, and SMB client
        // signing is required by default on every edition. Guest
        // sessions cannot sign, so signing alone blocks guest access
        // even when AllowInsecureGuestAuth=1.
        static bool Is24H2OrLater()
        {
            return Reg.Sys != null && Reg.Sys.Build >= 26100;
        }
        // true = signing required (explicit 1, or absent on 24H2+);
        // false = not required (explicit 0, or absent before 24H2);
        // null = unparsable value.
        static bool? SmbSigningRequired()
        {
            string v = RegVal(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters",
                "RequireSecuritySignature");
            if (v == null) return Is24H2OrLater();
            int n;
            if (!int.TryParse(v.Trim(), out n)) return null;
            if (n == 1) return true;
            if (n == 0) return false;
            return null;
        }
        static string SmbSigningState()
        {
            bool? required = SmbSigningRequired();
            if (required == null) return "自定义";
            return required.Value ? "已优化" : "默认";
        }

        // Insecure guest logons: ordinary Parameters key; any policy
        // residue = 自定义 (applying deletes it, no org-managed prompt).
        // Both absent: Home allows by default; Enterprise/Education/
        // Pro-for-Workstations block; Pro blocks since 24H2.
        // Optimized only when guest is allowed AND signing is not
        // required; guest allowed but signing required = 自定义
        // (checking + applying clears the signing requirement).
        static string GuestAuthState()
        {
            string pol = RegVal(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth");
            string par = RegVal(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth");
            if (pol != null) return "自定义";
            string v = par;
            bool guestAllowed;
            if (v != null)
            {
                int n;
                if (!int.TryParse(v.Trim(), out n)) return "自定义";
                if (n == 1) guestAllowed = true;
                else if (n == 0) guestAllowed = false;
                else return "自定义";
            }
            else
            {
                string ed = (Reg.Sys != null ? Reg.Sys.Edition : "") ?? "";
                bool blockedByDefault = ed.IndexOf("Enterprise", StringComparison.OrdinalIgnoreCase) >= 0
                    || ed.IndexOf("Education", StringComparison.OrdinalIgnoreCase) >= 0
                    || ed.IndexOf("ProfessionalWorkstation", StringComparison.OrdinalIgnoreCase) >= 0
                    || ed.IndexOf("Server", StringComparison.OrdinalIgnoreCase) >= 0
                    || (Is24H2OrLater()
                        && ed.IndexOf("Professional", StringComparison.OrdinalIgnoreCase) >= 0);
                guestAllowed = !blockedByDefault;
            }
            bool? signing = SmbSigningRequired();
            if (signing == null) return "自定义";
            if (guestAllowed && !signing.Value) return "已优化";
            if (guestAllowed && signing.Value) return "自定义";
            return "默认";
        }

        // Anonymous access, effective values (absent = 0/1/0):
        // shares enumerable (RestrictAnonymous=0) plus SAM enumeration
        // allowed or Everyone applying to anonymous = relaxed in
        // practice (secpol often sets only one of the two).
        static string AnonymousState()
        {
            int? ra = EffVal(LSA, "restrictanonymous", 0);
            int? sam = EffVal(LSA, "restrictanonymoussam", 1);
            int? ev = EffVal(LSA, "everyoneincludesanonymous", 0);
            if (ra == null || sam == null || ev == null) return "自定义";
            if (ra == 0 && (sam == 0 || ev == 1)) return "已优化";
            if (ra == 0 && sam == 1 && ev == 0) return "默认"; // system defaults
            if (ra >= 1 && sam >= 1 && ev == 0) return "默认"; // fully restricted
            return "自定义";
        }

        // Blank-password network logon: LimitBlankPasswordUse=0
        // allows it; absent = 1 (blocked). Guest sharing model
        // (ForceGuest=1) never uses the account for network logon,
        // so with the value absent shares already work.
        static string BlankPasswordState()
        {
            string v = RegVal(LSA, "LimitBlankPasswordUse");
            if (v != null)
            {
                int n;
                if (!int.TryParse(v.Trim(), out n)) return "自定义";
                if (n == 0) return "已优化";
                if (n == 1) return "默认";
                return "自定义";
            }
            int? fg = EffVal(LSA, "ForceGuest", 0);
            if (fg == null) return "自定义";
            return fg == 1 ? "已优化" : "默认";
        }

        static string GuestState(bool wantEnabled)
        {
            string v = Cached("guest", 30, delegate
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT SID,Disabled FROM Win32_UserAccount WHERE LocalAccount=true"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        string sid = Convert.ToString(mo["SID"]);
                        if (sid.EndsWith("-501"))
                            return Convert.ToBoolean(mo["Disabled"]) ? "disabled" : "enabled";
                    }
                }
                return null;
            });
            if (v == null) return null;
            bool enabled = v == "enabled";
            return enabled == wantEnabled ? "已优化" : "默认";
        }
        static string LockoutState()
        {
            string output = Cached("net-accounts", 30, delegate
            { return RunOut("net.exe accounts", 15); });
            if (string.IsNullOrEmpty(output)) return null;
            string threshold = ParseLabel(output, new string[] { "Lockout threshold", "锁定阈值" });
            string duration = ParseLabel(output, new string[] { "Lockout duration (minutes)", "锁定持续时间 (分钟)", "锁定持续时间（分钟）" });
            if (threshold == null) return null;
            if (threshold == "5" && duration == "15") return "已优化";
            if (threshold == "never" || threshold == "从不" || threshold == "0") return "默认";
            return "自定义";
        }
        static string BitlockerState()
        {
            string drive = Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrEmpty(drive)) drive = "C:\\";
            string output = Cached("bitlocker", 30, delegate
            { return RunOut("manage-bde.exe -status " + drive.TrimEnd('\\'), 20); });
            if (string.IsNullOrEmpty(output)) return null;
            string lower = output.ToLowerInvariant();
            if (lower.IndexOf("fully decrypted") >= 0 || output.IndexOf("完全解密") >= 0) return "已优化";
            if (lower.IndexOf("decryption in progress") >= 0 || output.IndexOf("解密进行中") >= 0) return "自定义";
            if (lower.IndexOf("fully encrypted") >= 0 || output.IndexOf("完全加密") >= 0
                || lower.IndexOf("encryption in progress") >= 0 || output.IndexOf("加密进行中") >= 0)
                return "默认";
            return null;
        }
        // 与命令统一口径：命令 = Disable-ComputerRestore + 写
        // DisableSR=1 + vssadmin 删除全部卷影副本；探针须同时满足
        // DisableSR=1（策略键优先于 CurrentVersion 键）且卷影副本
        // 为 0。只看 DisableSR 会在还原点仍存在时假报已优化；
        // 卷影副本读不到 = 未知（null），不猜。
        static string RestorePointDisableSr()
        {
            string policy = Reg.Read(new RegEntry("HKLM",
                @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore",
                "DisableSR", "DWORD", "1", "0"));
            if (policy != null) return policy;
            return Reg.Read(new RegEntry("HKLM",
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore",
                "DisableSR", "DWORD", "1", "0"));
        }
        static int ShadowCopyCount()
        {
            string raw = Cached("shadow-copies", 30, delegate
            {
                int count = 0;
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT ID FROM Win32_ShadowCopy"))
                {
                    foreach (ManagementObject mo in searcher.Get()) count++;
                }
                return count.ToString();
            });
            int n;
            return raw != null && int.TryParse(raw, out n) ? n : -1;
        }
        static string RestorePointState()
        {
            // 策略键 DisableSR 只要存在就触发组织管理提示，命令会删它
            // 改写普通键：残留未清一律自定义，不能因策略值=1 就报
            // 已优化跳过清理（与其它 DelPol 项同口径）。
            string policy = Reg.Read(new RegEntry("HKLM",
                @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore",
                "DisableSR", "DWORD", "1", "0"));
            if (policy != null) return "自定义";
            string v = RestorePointDisableSr();
            if (v != null && v != "0" && v != "1") return "自定义";
            if (v != "1") return "默认";
            int shadows = ShadowCopyCount();
            if (shadows < 0) return null;
            return shadows == 0 ? "已优化" : "自定义"; // 已关保护但还原点还在
        }
        static string RestorePointDetail()
        {
            int shadows = ShadowCopyCount();
            return "DisableSR=" + Show(RestorePointDisableSr())
                + "，卷影副本=" + (shadows < 0 ? "读不到（未知）" : shadows + " 个")
                + "（两者同时到位才算已优化，与清理命令同口径）";
        }
        // 桌面用户配置文件目录（提权账户与桌面用户不同时，
        // LocalApplicationData 是提权账户的，查它会误判未安装）。
        internal static string DesktopProfilePath()
        {
            try
            {
                string sid = Reg.Sys != null ? Reg.Sys.UserSid : null;
                if (!string.IsNullOrEmpty(sid))
                {
                    string prof = Reg.Read(new RegEntry("HKLM",
                        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid,
                        "ProfileImagePath", "STRING", null, null));
                    if (!string.IsNullOrEmpty(prof))
                        return Environment.ExpandEnvironmentVariables(prof);
                }
            }
            catch { }
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        static string OneDriveState()
        {
            string policy = Reg.Read(new RegEntry("HKLM",
                @"SOFTWARE\Policies\Microsoft\Windows\OneDrive",
                "DisableFileSyncNGSC", "DWORD", "1", "0"));
            string exe1 = Path.Combine(DesktopProfilePath(),
                @"AppData\Local\Microsoft\OneDrive\OneDrive.exe");
            string exe2 = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles), @"Microsoft OneDrive\OneDrive.exe");
            bool installed = File.Exists(exe1) || File.Exists(exe2);
            // 优化命令删除 DisableFileSyncNGSC 策略键、不写策略：
            // 已优化 = 未安装且无策略残留（旧探针要求 policy==1，
            // 卸载成功后恒自定义、回读必失败）。
            // 策略残留（不论 0/1）存在即自定义，勾选优化会删它；
            // 旧逻辑 policy=0 且未安装报已优化，残留永远清不掉。
            if (policy != null) return "自定义";
            return installed ? "默认" : "已优化";
        }
        static string DefragScheduleState()
        {
            string output = Cached("defrag-task", 30, delegate
            {
                return RunOut("schtasks.exe /query /tn \"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\" /fo LIST", 15);
            });
            if (string.IsNullOrEmpty(output)) return null;
            string status = ParseLabel(output, new string[] { "Status", "状态" });
            if (status == null) return null;
            if (status == "disabled") return "已优化";
            if (status == "ready" || status == "就绪" || status == "running" || status == "正在运行")
                return "默认";
            return "自定义";
        }
        static string TrimState()
        {
            string output = Cached("trim", 30, delegate
            { return RunOut("fsutil.exe behavior query DisableDeleteNotify", 15); });
            if (string.IsNullOrEmpty(output)) return null;
            // NTFS DisableDeleteNotify = 0 (Disabled) 表示 TRIM 开启
            System.Text.RegularExpressions.Match m =
                System.Text.RegularExpressions.Regex.Match(output, @"=\s*([01])\b");
            if (!m.Success) return null;
            return m.Groups[1].Value == "0" ? "已优化" : "默认";
        }
        static string LanProfileState()
        {
            // 缓存值 = 已连接网络类别列表，如 "Private,Public"。
            // 优先走 Network List Manager COM（不起进程）；旧实现每次
            // 冷探测起 PowerShell 跑 Get-NetConnectionProfile，光进程
            // 启动+模块加载就要数秒。COM 读不到时回退 PowerShell。
            string output = Cached("lan-profile", 30, delegate
            {
                string com = LanCategoriesCom();
                if (!string.IsNullOrEmpty(com)) return com;
                return RunOut("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command " +
                    "\"Get-NetConnectionProfile | ForEach-Object { $_.NetworkCategory }\"", 20);
            });
            if (string.IsNullOrEmpty(output)) return null;
            int priv = 0, pub = 0;
            foreach (string raw in output.Split(new char[] { '\n', ',' }))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line == "Private" || line == "DomainAuthenticated") priv++;
                else if (line == "Public") pub++;
                else return null; // 有一行读不懂/报错输出：未知，不跳过
            }
            if (priv == 0 && pub == 0) return null;
            if (pub == 0) return "已优化";
            if (priv == 0) return "默认";
            return "自定义";
        }
        // INetworkListManager.GetNetworks(NLM_ENUM_NETWORK_CONNECTED=1)
        // 只列已连接网络（与 Get-NetConnectionProfile 同口径，注册表
        // NetworkList 里有历史残留配置不能直接数）。GetCategory:
        // 0=Public 1=Private 2=DomainAuthenticated。
        static string LanCategoriesCom()
        {
            try
            {
                Type nlmType = Type.GetTypeFromCLSID(
                    new Guid("{DCB00C01-570F-4A9B-8D69-199FDBA5723B}"));
                if (nlmType == null) return null;
                object nlm = Activator.CreateInstance(nlmType);
                try
                {
                    object networks = nlmType.InvokeMember("GetNetworks",
                        System.Reflection.BindingFlags.InvokeMethod, null, nlm,
                        new object[] { 1 });
                    System.Collections.IEnumerable list =
                        networks as System.Collections.IEnumerable;
                    if (list == null) return null;
                    List<string> cats = new List<string>();
                    bool readFailed = false;
                    foreach (object net in list)
                    {
                        try
                        {
                            int cat = Convert.ToInt32(net.GetType().InvokeMember(
                                "GetCategory",
                                System.Reflection.BindingFlags.InvokeMethod, null, net, null));
                            if (cat < 0 || cat > 2) readFailed = true;
                            else cats.Add(cat == 0 ? "Public"
                                : (cat == 1 ? "Private" : "DomainAuthenticated"));
                        }
                        catch { readFailed = true; } // 跳过一块网卡会假报全专用
                        finally
                        {
                            if (net != null && System.Runtime.InteropServices.Marshal.IsComObject(net))
                                System.Runtime.InteropServices.Marshal.ReleaseComObject(net);
                        }
                    }
                    // 任一网络类别读不到：返回 null 走 PowerShell 回退，
                    // 回退也读不到则整体未知，不凭残缺列表判状态。
                    return (readFailed || cats.Count == 0)
                        ? null : string.Join(",", cats.ToArray());
                }
                finally
                {
                    if (System.Runtime.InteropServices.Marshal.IsComObject(nlm))
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(nlm);
                }
            }
            catch { return null; }
        }

        // ---- 服务（SCM 全表缓存）----
        // name -> "StartMode|State"，如 "Auto|Running" / "Manual|Stopped"
        // 运行状态走 ServiceController.GetServices（直连 SCM），启动类型
        // 读注册表 Start 值（2=Auto 3=Manual 4=Disabled，延迟自动也是 2，
        // 与 Win32_Service.StartMode 口径一致）。旧实现 WMI Win32_Service
        // 全表查询 notoriously 慢（秒级），是共享页卡顿主因之一。
        static Dictionary<string, string> Services()
        {
            string raw = Cached("services", 30, delegate
            {
                try
                {
                    StringBuilder sb = new StringBuilder();
                    // Services 根键只开一次：原每服务一次完整 Reg.Read
                    // （开基键+子键+枚举），数百服务数百次注册表打开。
                    using (RegistryKey svcRoot = Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Services", false))
                    foreach (ServiceController sc in ServiceController.GetServices())
                    {
                        using (sc)
                        {
                            string startMode = "Unknown";
                            string start = null;
                            try
                            {
                                using (RegistryKey sk = svcRoot == null ? null
                                    : svcRoot.OpenSubKey(sc.ServiceName, false))
                                    if (sk != null)
                                        start = Convert.ToString(sk.GetValue("Start"));
                            }
                            catch { }
                            if (start == "2") startMode = "Auto";
                            else if (start == "3") startMode = "Manual";
                            else if (start == "4") startMode = "Disabled";
                            else if (start == "0" || start == "1") startMode = "Boot";
                            // Start 读不到保持 Unknown，不猜 Manual
                            // （猜错会把自动服务报默认、还原自动跳过）
                            string state = sc.Status == ServiceControllerStatus.Running
                                ? "Running"
                                : (sc.Status == ServiceControllerStatus.Stopped
                                    ? "Stopped" : sc.Status.ToString());
                            sb.Append(sc.ServiceName).Append('|')
                              .Append(startMode).Append('|')
                              .Append(state).Append('\n');
                        }
                    }
                    if (sb.Length > 0) return sb.ToString();
                }
                catch { }
                // SCM 读不到时回退 WMI 全表
                StringBuilder wmi = new StringBuilder();
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT Name,StartMode,State FROM Win32_Service"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                        wmi.Append(Convert.ToString(mo["Name"])).Append('|')
                          .Append(Convert.ToString(mo["StartMode"])).Append('|')
                          .Append(Convert.ToString(mo["State"])).Append('\n');
                }
                return wmi.ToString();
            });
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(raw)) return map;
            foreach (string line in raw.Split('\n'))
            {
                string[] parts = line.Trim().Split('|');
                if (parts.Length == 3) map[parts[0]] = parts[1] + "|" + parts[2];
            }
            return map;
        }
        static bool IsPendingStatus(string status)
        {
            return status != null && status.EndsWith("Pending");
        }
        // 服务 pending 轮询终态：sc start/stop 返回时服务可能还在
        // StartPending/StopPending，立即判状态会假失败/假成功。
        // 对该服务单独轮询最长 30 秒；仍 pending 返回带 Pending 的
        // 快照，调用方映射为未知（null），不猜终态。服务不存在
        // 同样返回 null（缺失不算已禁用/已停止）。
        static string ServiceStatePolled(string svc)
        {
            string v;
            if (!Services().TryGetValue(svc, out v)) return null;
            string[] p = v.Split('|');
            if (p.Length < 2) return null;
            if (!IsPendingStatus(p[1])) return v;
            DateTime deadline = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < deadline)
            {
                try
                {
                    using (ServiceController sc = new ServiceController(svc))
                    {
                        sc.Refresh();
                        string status = sc.Status.ToString();
                        if (!IsPendingStatus(status)) return p[0] + "|" + status;
                    }
                }
                catch { return null; }
                System.Threading.Thread.Sleep(500);
            }
            return v;
        }
        static string SvcAutoState(string svc)
        {
            string v = ServiceStatePolled(svc);
            if (v == null || IsPendingStatus(v.Split('|')[1])) return null;
            if (v.StartsWith("Unknown|")) return null; // 启动类型读不到=未知
            if (v == "Auto|Running") return "已优化";
            if (v.StartsWith("Auto|")) return "自定义"; // 自动但未运行
            return "默认";
        }
        static string SvcStopState(string svc)
        {
            string v = ServiceStatePolled(svc);
            if (v == null || IsPendingStatus(v.Split('|')[1])) return null;
            return v.EndsWith("|Stopped") ? "已优化" : "默认";
        }
        // 服务优化项双回读：启动类型 + 运行状态。旧版无探针、Verify
        // 只看注册表 Start，sc stop 失败（依赖/挂起）被 exit /b 0
        // 吞掉也报已优化。已优化 = 启动类型到位且已停止（优化命令
        // 含 stop）；默认 = 启动类型为默认值（自动默认还须正在
        // 运行，还原命令含 start；手动默认运行/停止都算默认）。
        static string SvcOptState(string svc, int optStart, int defStart)
        {
            string v = ServiceStatePolled(svc);
            if (v == null) return null;
            string[] p = v.Split('|');
            if (p.Length < 2 || IsPendingStatus(p[1])) return null;
            if (p[0] == "Unknown") return null; // 启动类型读不到=未知
            string optMode = optStart == 2 ? "Auto" : (optStart == 4 ? "Disabled" : "Manual");
            string defMode = defStart == 2 ? "Auto" : (defStart == 4 ? "Disabled" : "Manual");
            bool running = p[1] == "Running";
            bool stopped = p[1] == "Stopped";
            if (p[0] == optMode && (optStart == 2 ? running : stopped)) return "已优化";
            if (p[0] == defMode && (defStart != 2 || running)) return "默认";
            return "自定义";
        }
        static string ServicesStartState(string[] svcs, int wantStart)
        {
            int match = 0;
            foreach (string svc in svcs)
            {
                // 家庭组探针：服务缺失不算已禁用（功能被移除/读不到
                // 都是未知），Start 值缺失也不算禁用（默认手动）。
                string state = ServiceStatePolled(svc);
                if (state == null || IsPendingStatus(state.Split('|')[1]))
                    return null;
                string v = Reg.Read(new RegEntry("HKLM",
                    @"SYSTEM\CurrentControlSet\Services\" + svc, "Start", "DWORD",
                    wantStart.ToString(), null));
                if (v == null) continue; // 存在但无 Start：未禁用
                if (v != wantStart.ToString()) continue;
                // 启动类型到位但服务还在运行不算已关闭（旧探针只看
                // Start，stop 失败也报已优化）。
                if (wantStart == 4 && !state.EndsWith("|Stopped")) continue;
                match++;
            }
            if (match == svcs.Length) return "已优化";
            if (match == 0) return "默认";
            return "自定义";
        }
    }

    // ===== Core 服务层：UI 不直接执行系统修改，统一经此 =====
    public static class TuneService
    {
        // 执行前统一检查：系统版本/权限/策略接管/依赖，返回问题清单（空=通过）
        public static List<string> Precheck(TuneItem t)
        {
            List<string> issues = new List<string>();
            string reason;
            if (!Reg.Applicable(t, out reason)) issues.Add("不适用：" + reason);
            bool needsAdmin = false;
            foreach (RegEntry e in t.Entries) if (e.Hive == "HKLM") needsAdmin = true;
            if (!string.IsNullOrEmpty(t.Command)) needsAdmin = true;
            if (needsAdmin && Reg.Sys != null && !Reg.Sys.IsAdmin)
                issues.Add("需要管理员权限，当前非管理员可能失败");
            foreach (RegEntry e in t.Entries)
            {
                if (!e.CleanupOnly
                    && e.Path.IndexOf("Policies", StringComparison.OrdinalIgnoreCase) >= 0
                    && e.Path.IndexOf(@"CurrentVersion\Policies\System", StringComparison.OrdinalIgnoreCase) < 0
                    && e.Path.IndexOf(@"CurrentVersion\Policies\DataCollection", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    issues.Add("含策略键，若设备被组织策略接管可能被覆盖");
                    break;
                }
            }
            if (t.Irreversible) issues.Add("不可逆操作：无可靠恢复方式，执行后不能回滚");
            return issues;
        }

        // DISM 3010 = 成功待重启：功能状态要重启后才变，Verify 跳过
        // 回读（否则探针读到旧状态判失败并跑逆命令回滚刚装的功能）。
        static readonly HashSet<string> DismRebootItems = new HashSet<string>();

        // 命令状态快照：Apply 前抓命令项当前状态，Rollback 据此恢复。
        // 能精确恢复的抓精确值（服务启动类型+运行状态、DNS 逐网卡
        // 静态/自动、网络类别逐接口、防火墙逐配置文件、netsh 全局值、
        // Guest/锁定策略、家庭组双服务）；其余靠逆命令 + 探针状态
        // 与快照比对，恢复不到位计失败，不假报回滚成功。快照仅在
        // 本进程内存（不进备份文件，避免污染注册表备份格式），
        // 跨进程的 journal 回滚仍只有注册表部分。
        class CmdSnapshot
        {
            public string ProbeState;      // null = 探针未知/无探针
            public string ExactRestore;    // 精确恢复命令，null = 无
            public string InverseCommand;  // 逆命令，null = 无
            public bool HasCommand;
        }
        static readonly Dictionary<string, CmdSnapshot> Snapshots =
            new Dictionary<string, CmdSnapshot>();

        static string CaptureOut(string command)
        {
            string output;
            int code = Runner.Run(command, out output, 60);
            return code == 0 ? (output ?? "") : null;
        }
        static string PsCmd(string script)
        {
            return "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                + script + "\"";
        }
        // 服务精确快照：启动类型（含延迟自动）+ 运行状态，恢复时
        // sc config 后按原状态启/停并等终态回读。任一读不到返回 null。
        static string ServiceRestoreCommand(string[] names)
        {
            List<string> specs = new List<string>();
            foreach (string name in names)
            {
                string start = Reg.Read(new RegEntry("HKLM",
                    @"SYSTEM\CurrentControlSet\Services\" + name, "Start",
                    "DWORD", null, null));
                string delayed = Reg.Read(new RegEntry("HKLM",
                    @"SYSTEM\CurrentControlSet\Services\" + name, "DelayedAutoStart",
                    "DWORD", null, null));
                string mode;
                if (start == "2") mode = delayed == "1" ? "delayed-auto" : "auto";
                else if (start == "3") mode = "demand";
                else if (start == "4") mode = "disabled";
                else if (start == "0") mode = "boot";
                else if (start == "1") mode = "system";
                else return null;
                string status;
                try
                {
                    using (ServiceController sc = new ServiceController(name))
                    {
                        sc.Refresh();
                        if (sc.Status == ServiceControllerStatus.StartPending)
                            sc.WaitForStatus(ServiceControllerStatus.Running,
                                TimeSpan.FromSeconds(30));
                        else if (sc.Status == ServiceControllerStatus.StopPending)
                            sc.WaitForStatus(ServiceControllerStatus.Stopped,
                                TimeSpan.FromSeconds(30));
                        sc.Refresh();
                        status = sc.Status.ToString();
                    }
                }
                catch { return null; }
                if (status != "Running" && status != "Stopped") return null;
                specs.Add("@('" + name + "','" + mode + "','" + status + "')");
            }
            return PsCmd("$fail=@(); foreach($x in @("
                + string.Join(",", specs.ToArray()) + ")){ "
                + "& sc.exe config $x[0] start= $x[1] | Out-Null; "
                + "if($LASTEXITCODE -ne 0){ $fail+=($x[0]+' 改启动类型退出码 '+$LASTEXITCODE) }; "
                + "try{ $s=Get-Service -Name $x[0] -ErrorAction Stop; "
                + "if($x[2] -eq 'Running' -and $s.Status -ne 'Running'){ Start-Service -Name $x[0] -ErrorAction Stop }; "
                + "if($x[2] -eq 'Stopped' -and $s.Status -ne 'Stopped'){ Stop-Service -Name $x[0] -Force -ErrorAction Stop }; "
                + "$s.WaitForStatus($x[2],[TimeSpan]::FromSeconds(30)); $s.Refresh(); "
                + "if($s.Status -ne $x[2]){ $fail+=($x[0]+' 回读状态 '+$s.Status+' 应为 '+$x[2]) } } "
                + "catch{ $fail+=($x[0]+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('服务快照恢复失败: '+($fail -join '; ')); exit 1 }; exit 0");
        }
        static string DnsRestoreCommand()
        {
            string dump = CaptureOut(PsCmd(
                "Get-DnsClient | Where-Object {$_.InterfaceAlias -notmatch 'Loopback'} "
                + "| ForEach-Object { $guid=(Get-NetAdapter -InterfaceIndex $_.InterfaceIndex "
                + "-ErrorAction SilentlyContinue).InterfaceGuid; $ns=''; "
                + "if($guid){ $k='HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\'+$guid; "
                + "$ns=(Get-ItemProperty -LiteralPath $k -Name NameServer -ErrorAction SilentlyContinue).NameServer } else { $ns='ERR' }; "
                + "Write-Output ($_.InterfaceIndex.ToString()+'|'+$ns) }"));
            if (string.IsNullOrEmpty(dump)) return null;
            List<string> specs = new List<string>();
            foreach (string line in dump.Split('\n'))
            {
                string[] parts = line.Trim().Split(new char[] { '|' }, 2);
                int idx;
                if (parts.Length != 2 || !int.TryParse(parts[0].Trim(), out idx))
                    return null;
                string ns = parts[1].Trim();
                if (ns == "ERR") return null; // 网卡 GUID 读不到，不猜自动获取
                // NameServer 只接受 IP 列表字符，异常内容不拼进 PS
                // （旧实现删引号后照拼，值被改过会恢复成另一个 DNS）。
                foreach (char ch in ns)
                    if (!(char.IsDigit(ch) || ch == '.' || ch == ','
                        || ch == ':' || ch == ' ' || ch == ';'
                        || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                        return null;
                specs.Add("@(" + idx + ",'" + ns + "')");
            }
            if (specs.Count == 0) return null;
            return PsCmd("$fail=@(); foreach($x in @("
                + string.Join(",", specs.ToArray()) + ")){ try{ "
                + "if($x[1]){ Set-DnsClientServerAddress -InterfaceIndex $x[0] "
                + "-ServerAddresses ($x[1].Split(',')) -ErrorAction Stop } "
                + "else{ Set-DnsClientServerAddress -InterfaceIndex $x[0] "
                + "-ResetServerAddresses -ErrorAction Stop } } "
                + "catch{ $fail+=('接口 '+$x[0]+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('DNS 快照恢复失败: '+($fail -join '; ')); exit 1 }; exit 0");
        }
        static string LanProfileRestoreCommand()
        {
            string dump = CaptureOut(PsCmd(
                "Get-NetConnectionProfile | ForEach-Object { "
                + "Write-Output ($_.InterfaceIndex.ToString()+'|'+$_.NetworkCategory) }"));
            if (string.IsNullOrEmpty(dump)) return null;
            List<string> specs = new List<string>();
            foreach (string line in dump.Split('\n'))
            {
                string[] parts = line.Trim().Split('|');
                int idx;
                if (parts.Length != 2 || !int.TryParse(parts[0].Trim(), out idx))
                    return null;
                string cat = parts[1].Trim();
                // 域配置文件类别不可手动设置，快照恢复跳过该接口
                if (cat == "DomainAuthenticated") continue;
                if (cat != "Private" && cat != "Public") return null;
                specs.Add("@(" + idx + ",'" + cat + "')");
            }
            if (specs.Count == 0) return null;
            return PsCmd("$fail=@(); foreach($x in @("
                + string.Join(",", specs.ToArray()) + ")){ try{ "
                + "Set-NetConnectionProfile -InterfaceIndex $x[0] "
                + "-NetworkCategory $x[1] -ErrorAction Stop } "
                + "catch{ $fail+=('接口 '+$x[0]+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('网络类别快照恢复失败: '+($fail -join '; ')); exit 1 }; exit 0");
        }
        static string FirewallRestoreCommand()
        {
            string dump = CaptureOut(PsCmd(
                "Get-NetFirewallProfile | ForEach-Object { "
                + "Write-Output ($_.Name+'|'+$_.Enabled) }"));
            if (string.IsNullOrEmpty(dump)) return null;
            List<string> specs = new List<string>();
            foreach (string line in dump.Split('\n'))
            {
                string[] parts = line.Trim().Split('|');
                if (parts.Length != 2) return null;
                string name = parts[0].Trim(), enabled = parts[1].Trim();
                if (name != "Domain" && name != "Private" && name != "Public")
                    return null;
                if (enabled != "True" && enabled != "False") return null;
                specs.Add("@('" + name + "','" + enabled + "')");
            }
            if (specs.Count != 3) return null;
            return PsCmd("$fail=@(); foreach($x in @("
                + string.Join(",", specs.ToArray()) + ")){ try{ "
                + "Set-NetFirewallProfile -Profile $x[0] -Enabled $x[1] -ErrorAction Stop } "
                + "catch{ $fail+=($x[0]+': '+$_.Exception.Message) } }; "
                + "if($fail.Count -gt 0){ Write-Output ('防火墙快照恢复失败: '+($fail -join '; ')); exit 1 }; exit 0");
        }
        static string NetshValue(string output, string[] labels)
        {
            if (string.IsNullOrEmpty(output)) return null;
            foreach (string raw in output.Split('\n'))
            {
                int i = raw.IndexOf(':');
                int j = raw.IndexOf('：');
                if (i < 0 || (j >= 0 && j < i)) i = j;
                if (i <= 0) continue;
                string label = raw.Substring(0, i).Trim();
                foreach (string want in labels)
                    if (string.Equals(label, want, StringComparison.OrdinalIgnoreCase))
                    {
                        string v = raw.Substring(i + 1).Trim().ToLowerInvariant();
                        if (v == "已启用" || v == "启用") return "enabled";
                        if (v == "已禁用" || v == "禁用") return "disabled";
                        return v.Replace(" ", "");
                    }
            }
            return null;
        }
        static string NetshRestoreCommand(string probe)
        {
            string kind = probe.Split(':')[0];
            if (kind == "net_congestion")
            {
                // 只取 internet 模板的提供程序（输出含多个模板，
                // 取第一个会把 datacenter 的值写到 internet 上）
                string output = CaptureOut("netsh.exe interface tcp show supplemental");
                string provider = null, template = "";
                foreach (string raw in (output ?? "").Split('\n'))
                {
                    string label = NetshValue(raw, new string[] { "Template", "模板" });
                    if (label != null) template = label;
                    string prov = NetshValue(raw, new string[] {
                        "Congestion Control Provider", "拥塞控制提供程序" });
                    if (prov != null && template == "internet") provider = prov;
                }
                if (string.IsNullOrEmpty(provider)) return null;
                return "netsh.exe interface tcp set supplemental "
                    + "template=internet congestionprovider=" + provider;
            }
            string global = CaptureOut("netsh.exe interface tcp show global");
            string value = null, setting = null;
            if (kind == "net_autotuning")
            {
                setting = "autotuninglevel";
                value = NetshValue(global, new string[] {
                    "Receive Window Auto-Tuning Level", "接收窗口自动调谐级别",
                    "接收窗口自动调整级别" });
            }
            else if (kind == "net_ecn")
            {
                setting = "ecncapability";
                value = NetshValue(global, new string[] { "ECN Capability", "ECN 功能" });
            }
            else if (kind == "net_rss")
            {
                setting = "rss";
                value = NetshValue(global, new string[] {
                    "Receive-Side Scaling State", "接收端缩放状态" });
            }
            else if (kind == "net_rsc_off")
            {
                setting = "rsc";
                value = NetshValue(global, new string[] {
                    "Receive Segment Coalescing State", "接收段合并状态" });
            }
            if (setting == null || string.IsNullOrEmpty(value)) return null;
            return "netsh.exe interface tcp set global " + setting + "=" + value;
        }
        static string LockoutRestoreCommand()
        {
            string output = CaptureOut("net.exe accounts");
            string threshold = NetshValue(output, new string[] {
                "Lockout threshold", "锁定阈值" });
            string duration = NetshValue(output, new string[] {
                "Lockout duration (minutes)", "锁定持续时间 (分钟)",
                "锁定持续时间（分钟）" });
            string window = NetshValue(output, new string[] {
                "Lockout observation window (minutes)", "锁定观察窗口 (分钟)",
                "锁定观察窗口（分钟）" });
            int t, d, w;
            if (threshold == "never" || threshold == "从不") threshold = "0";
            if (!int.TryParse(threshold, out t)
                || !int.TryParse(duration, out d)
                || !int.TryParse(window, out w)) return null;
            return "net.exe accounts /lockoutthreshold:" + t
                + " /lockoutduration:" + d + " /lockoutwindow:" + w;
        }
        static CmdSnapshot CaptureSnapshot(TuneItem t, bool restoreToDefault)
        {
            string cmd = restoreToDefault ? t.CommandRestore : t.Command;
            string inverse = restoreToDefault ? t.Command : t.CommandRestore;
            if (string.IsNullOrEmpty(cmd)) return null;
            CmdSnapshot snap = new CmdSnapshot();
            snap.HasCommand = true;
            snap.InverseCommand = string.Equals(cmd, inverse,
                StringComparison.OrdinalIgnoreCase) ? null : inverse;
            try { snap.ProbeState = CmdState.State(t); } catch { }
            string probe = t.StateProbe ?? "";
            try
            {
                if (probe.StartsWith("svc_auto:") || probe.StartsWith("svc_stop:")
                    || probe.StartsWith("svc_opt:"))
                    snap.ExactRestore = ServiceRestoreCommand(
                        new string[] { probe.Split(':')[1] });
                else if (probe == "troubleshoot_svc_off")
                    snap.ExactRestore = ServiceRestoreCommand(new string[] {
                        "DPS", "WdiServiceHost", "WdiSystemHost" });
                else if (probe == "homegroup_off")
                    snap.ExactRestore = ServiceRestoreCommand(new string[] {
                        "HomeGroupListener", "HomeGroupProvider" });
                else if (probe.StartsWith("dns:"))
                    snap.ExactRestore = DnsRestoreCommand();
                else if (probe == "lan_profile_private")
                    snap.ExactRestore = LanProfileRestoreCommand();
                else if (probe.StartsWith("firewall:"))
                    snap.ExactRestore = FirewallRestoreCommand();
                else if (probe.StartsWith("net_autotuning") || probe.StartsWith("net_ecn")
                    || probe.StartsWith("net_rss") || probe.StartsWith("net_rsc_off")
                    || probe.StartsWith("net_congestion"))
                    snap.ExactRestore = NetshRestoreCommand(probe);
                else if (probe == "guest_off" || probe == "guest_on")
                    snap.ExactRestore = snap.ProbeState == "默认"
                        ? (probe == "guest_off" ? "net.exe user guest /active:yes"
                            : "net.exe user guest /active:no")
                        : (snap.ProbeState == "已优化"
                            ? (probe == "guest_off" ? "net.exe user guest /active:no"
                                : "net.exe user guest /active:yes") : null);
                else if (probe == "lockout")
                    snap.ExactRestore = LockoutRestoreCommand();
            }
            catch { snap.ExactRestore = null; }
            return snap;
        }

        static void RunCmd(TuneItem t, string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return;
            string output;
            int code = Runner.Run(cmd, out output, t.CommandTimeout > 0 ? t.CommandTimeout : 120);
            CmdState.Invalidate();
            if (!string.IsNullOrEmpty(output))
                Logger.Log("命令输出 [" + t.Name + "] " + output.Replace("\r", " ").Replace("\n", " | "));
            if (code == 3010 && Runner.IsDism(cmd))
            {
                DismRebootItems.Add(t.Id);
                Logger.Log("DISM 成功，需重启生效 [" + t.Name + "]");
                return;
            }
            if (code != 0) throw new Exception("命令退出码 " + code + " " + output);
        }

        public static void Apply(TuneItem t, bool restoreToDefault)
        {
            // 清理组织管理：执行前按当前已优化状态重新生成命令，
            // 已优化项自己写的策略值自动跳过保留（目录构建期的
            // 命令只是占位，候选表那时还没就绪）。
            if (!restoreToDefault && t.Id == "org_clean_policy")
                t.Command = OrgPolicy.PolicyCleanCommand(true);
            else if (!restoreToDefault && t.Id == "org_clean_edge_policy")
                t.Command = OrgPolicy.EdgeCleanCommand(true);
            DismRebootItems.Remove(t.Id);
            CmdSnapshot snap = CaptureSnapshot(t, restoreToDefault);
            if (snap != null) Snapshots[t.Id] = snap;
            else Snapshots.Remove(t.Id);
            if (t.Id == "net_ipv6_off")
            {
                // DisabledComponents=255 在当前启动周期已把 IPv6 栈
                // 卸载：此时 Enable-NetAdapterBinding 回读 True 也不
                // 持久，重启后绑定仍未勾选（xi 实测）。还原必须两
                // 阶段：先删值→重启→再启用绑定。优化反之先解绑再
                // 写 255，绑定取消才持久。
                string before = CmdState.RegVal(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters",
                    "DisabledComponents");
                int bv;
                bool was255 = before != null
                    && int.TryParse(before.Trim(), out bv) && bv == 255;
                if (!restoreToDefault)
                {
                    RunCmd(t, t.Command);
                    foreach (RegEntry e in t.Entries) Reg.Write(e, e.Optimized);
                    CmdState.Invalidate();
                    return;
                }
                foreach (RegEntry e in t.Entries) Reg.Write(e, e.Default);
                RunCmd(t, t.CommandRestore);
                CmdState.Invalidate();
                if (was255)
                    throw new Exception("已删除 DisabledComponents 并尝试勾选网卡 IPv6，"
                        + "但 255 在本次启动周期仍生效、绑定勾选不持久；"
                        + "请重启电脑后再次勾选「禁用 IPv6」点「还原」，"
                        + "第二次启用绑定才会持久保存");
                return;
            }
            foreach (RegEntry e in t.Entries)
                Reg.Write(e, restoreToDefault ? e.Default : e.Optimized);
            RunCmd(t, restoreToDefault ? t.CommandRestore : t.Command);
            // 纯注册表项（无命令）也要失效探针缓存，否则 Verify/
            // 列表可能读到应用前的缓存状态（RunCmd 只在有命令时失效）。
            CmdState.Invalidate();
        }

        public static bool Verify(TuneItem t, bool restoreToDefault, out string detail)
        {
            detail = "";
            if (DismRebootItems.Contains(t.Id))
            {
                detail = "DISM 成功（3010），需重启后生效，跳过回读校验";
                return true;
            }
            if (t.Entries.Count == 0)
            {
                // 状态型命令项回读当前值验证；一次性动作无状态可验。
                // 探针非空却读不到（WMI/COM/netsh 解析失败、服务不
                // 存在）不能当一次性放行：命令失败+探针失败曾双双
                // 被吞报成功。
                string probed = CmdState.State(t);
                if (probed == null)
                {
                    if (string.IsNullOrEmpty(t.StateProbe))
                    { detail = "一次性动作，无回读校验"; return true; }
                    detail = "回读失败（探针 " + t.StateProbe + " 读不到当前状态），无法确认是否生效";
                    return false;
                }
                string raw = CmdState.Detail(t);
                string suffix = raw == null ? "" : "（" + raw + "）";
                if (!restoreToDefault)
                {
                    // 解密/组织清理类：命令成功但状态可能进行中/被系统重建，
                    // 不因回读未达终态判失败（命令自身已逐项验证/报错）。
                    if (t.StateProbe.StartsWith("org_"))
                    {
                        if (probed == "已优化") { detail = "回读校验通过" + suffix; return true; }
                        detail = "回读仍有残留（状态「" + probed + "」）" + suffix
                            + "；可能被系统重建/权限挡住，注销重启后检测复查";
                        return false;
                    }
                    if (t.StateProbe == "bitlocker_decrypt")
                    {
                        if (probed == "已优化" || probed == "自定义")
                        { detail = "回读状态为「" + probed + "」（解密进行中或已完成）" + suffix; return true; }
                        detail = "回读状态为「" + probed + "」，解密未启动" + suffix;
                        return false;
                    }
                    if (probed == "已优化") { detail = "回读校验通过" + suffix; return true; }
                    detail = "回读状态为「" + probed + "」，与预期不符" + suffix;
                    return false;
                }
                // 取消优化：恢复命令与优化命令相同（默认即优化值，如
                // autotuning=normal、RSS=enabled）时状态仍为已优化属正常；
                // 拥塞控制恢复 default 后系统默认可能就是 cubic；
                // DNS 恢复自动后 DHCP 也可能下发同一 DNS。
                bool sameCmd = string.Equals(t.Command, t.CommandRestore,
                    StringComparison.OrdinalIgnoreCase);
                // 共享服务（svc_auto）取消勾选只重申自动启动、不停止
                // 服务，恢复后仍是 Auto|Running=已优化 属预期，旧逻辑
                // 因此必报回读失败并回滚。svc_stop 类「改为手动」取消
                // 后服务可能空闲自停（BITS/wuauserv 等），仍显示已优化
                // 同样属预期。两者以启动类型已恢复为准，不判失败。
                // OneDrive 还原只解除禁止安装策略、不自动装回：
                // 回读「自定义」（策略已删、程序未装）是预期部分
                // 还原，旧逻辑判失败回滚。
                if (t.Id == "sys_remove_onedrive")
                {
                    // 只认禁止策略值确实已删；policy=1 且程序在的
                    // 「自定义」是还原没生效，不能放行。
                    string pol = CmdState.RegVal(
                        @"SOFTWARE\Policies\Microsoft\Windows\OneDrive",
                        "DisableFileSyncNGSC");
                    if (pol == null)
                    { detail = "已解除禁止安装策略（OneDrive 未自动装回，需手动重装）" + suffix; return true; }
                    detail = "禁止安装策略 DisableFileSyncNGSC 仍存在（=" + pol + "），还原未生效" + suffix;
                    return false;
                }
                // 豁免只接受回读为「默认」或「已优化」（上述预期内
                // 状态）；回读「自定义」说明只改了一半/没改到位，
                // 旧逻辑无条件豁免，DNS/拥塞/服务还原失败也报通过。
                if (probed == "默认")
                { detail = "回读校验通过" + suffix; return true; }
                if (probed == "已优化" && t.StateProbe.StartsWith("svc_stop:"))
                {
                    // 服务停着可能是空闲自停，但启动类型必须已恢复
                    // （非禁用），否则还原命令根本没生效。
                    string svcName = t.StateProbe.Split(':')[1];
                    string startVal = CmdState.RegVal(
                        @"SYSTEM\CurrentControlSet\Services\" + svcName, "Start");
                    if (startVal != null && startVal.Trim() == "4")
                    {
                        detail = "服务 " + svcName + " 启动类型仍为禁用（Start=4），还原未生效" + suffix;
                        return false;
                    }
                    detail = "回读校验通过（服务已停但启动类型已恢复）" + suffix;
                    return true;
                }
                if (probed == "已优化" && (sameCmd
                        || t.StateProbe.StartsWith("svc_auto:")
                        || t.StateProbe.StartsWith("net_congestion")
                        || t.StateProbe.StartsWith("dns:")))
                {
                    detail = (t.StateProbe.StartsWith("dns:")
                            || t.StateProbe.StartsWith("net_congestion"))
                        ? "回读为已优化（系统默认/DHCP 与优化值相同，无法区分已还原与未生效）" + suffix
                        : "回读校验通过" + suffix;
                    return true;
                }
                detail = "回读状态为「" + probed + "」，与预期不符" + suffix;
                return false;
            }
            string after = Reg.State(t);
            string expect = restoreToDefault ? "默认" : "已优化";
            // 全部条目都是 OnlyIfKeyExists 且键都不存在（本机无此
            // 驱动/服务）：无可写对象，真空通过，不因状态名假失败。
            if (t.Entries.Count > 0)
            {
                bool allAbsentKey = true;
                foreach (RegEntry e in t.Entries)
                {
                    if (!e.OnlyIfKeyExists) { allAbsentKey = false; break; }
                    try { if (Reg.KeyExists(e)) { allAbsentKey = false; break; } }
                    catch { allAbsentKey = false; break; }
                }
                if (allAbsentKey)
                { detail = "回读校验通过（本机无此驱动/服务键，无需写入）"; return true; }
            }
            // Restoring an AbsentOptimized item deletes the explicit value;
            // absence is both system default and the optimized state.
            if (restoreToDefault && after == "已优化")
            {
                bool allAbsentDefault = true;
                foreach (RegEntry e in t.Entries)
                    if (e.Default != null) allAbsentDefault = false;
                if (allAbsentDefault) { detail = "回读校验通过（已恢复系统默认）"; return true; }
            }
            // sameValue（优化值=默认值）豁免仅限还原方向：还原后状态
            // 读作已优化属预期；优化方向绝不豁免——值没写到位（如
            // ProxyEnable 仍为 1）必须判失败，旧逻辑双向豁免假成功。
            bool sameValue = t.Entries.Count > 0;
            foreach (RegEntry e in t.Entries)
                if (!Reg.EqPublic(e.Optimized, e.Default, e.Kind))
                    sameValue = false;
            if (after != expect && !(restoreToDefault && sameValue))
            {
                // 有探针的项 Reg.State 已走探针（如 IPv6 注册表+网卡
                // 绑定双回读、来宾/SMB 签名有效值），详情带原始值，
                // 失败能看出是哪一半没到位，不只报状态名。
                string raw = CmdState.Detail(t);
                detail = "回读状态为「" + after + "」，与预期不符"
                    + (raw == null ? "" : "（" + raw + "）");
                return false;
            }
            // 逐条严格断言全部到位，12 条只成 6 条不许报成功；
            // sameValue 项同样逐条断言（仅状态名豁免还原方向）。
            // 有探针项以探针为准（探针已含缺失默认/异位键语义），
            // 不重复逐条。
            if (string.IsNullOrEmpty(t.StateProbe))
            {
                foreach (RegEntry e in t.Entries)
                {
                    // 混合项里的中性条目（优化=默认，如 EnableLUA=1）
                    // 缺失即默认行为，不参与严格断言；但整项 sameValue
                    // 时必须断言，否则优化方向无人把关。
                    bool neutral = e.Optimized != null && e.Default != null
                        && Reg.EqPublic(e.Optimized, e.Default, e.Kind);
                    if (neutral && !sameValue) continue;
                    string cur;
                    try { cur = Reg.Read(e); }
                    catch (Exception ex)
                    { detail = "回读失败：" + e.Name + " " + ex.Message; return false; }
                    // OnlyIfKeyExists 且键不存在：本机无此驱动/服务，
                    // 跳过断言（Apply 本就没写它）。
                    if (e.OnlyIfKeyExists)
                    {
                        bool keyThere;
                        try { keyThere = Reg.KeyExists(e); }
                        catch (Exception ex)
                        { detail = "回读失败：" + e.Name + " " + ex.Message; return false; }
                        if (!keyThere) continue;
                    }
                    string want = restoreToDefault ? e.Default : e.Optimized;
                    bool okEntry;
                    // want=null 是删除目标：回读仍存在就是没删掉，
                    // AbsentOptimized 不能豁免（旧逻辑 DelPol 残留
                    // 在严格断言层被放行，只靠状态名兜底）。
                    if (want == null) okEntry = cur == null;
                    else if (cur == null)
                        // 缺失=优化行为只对优化方向成立；还原方向
                        // 缺失不等于默认（除非优化值本身=默认值）。
                        okEntry = e.AbsentOptimized
                            && (!restoreToDefault
                                || Reg.EqPublic(e.Optimized, e.Default, e.Kind));
                    else okEntry = Reg.EqPublic(cur, want, e.Kind)
                        || (restoreToDefault && e.Default == null);
                    // 还原且 Default=null：上面 want==null 已处理；
                    // Default 非空必须精确等于 Default。
                    if (!okEntry)
                    {
                        detail = "回读未到位：" + e.Hive + "\\" + e.Path + "\\" + e.Name
                            + " 当前=" + (cur ?? "<不存在>") + " 应为=" + (want ?? "<不存在>");
                        return false;
                    }
                }
            }
            detail = "回读校验通过";
            return true;
        }

        // 返回失败数：命令快照恢复失败 + 注册表备份恢复失败。
        // 旧实现 void 且吞掉 Backup.Restore 的失败数，调用方无从知晓。
        public static int Rollback(TuneItem t, List<BackupRecord> records)
        {
            int fail = 0;
            CmdSnapshot snap;
            if (Snapshots.TryGetValue(t.Id, out snap) && snap.HasCommand)
            {
                try
                {
                    string restoreCmd = snap.ExactRestore ?? snap.InverseCommand;
                    string current = null;
                    try { current = CmdState.State(t); } catch { }
                    bool alreadyBack = snap.ProbeState != null
                        && current == snap.ProbeState;
                    if (restoreCmd != null && !alreadyBack)
                    {
                        string output;
                        int code = Runner.Run(restoreCmd, out output,
                            t.CommandTimeout > 0 ? t.CommandTimeout : 120);
                        CmdState.Invalidate();
                        bool dismOk = code == 3010 && Runner.IsDism(restoreCmd);
                        if (code != 0 && !dismOk)
                            throw new Exception("快照恢复命令退出码 " + code
                                + " " + output);
                        if (dismOk) DismRebootItems.Add(t.Id);
                    }
                    else if (restoreCmd == null && !alreadyBack)
                    {
                        // 一次性/不可逆命令或确保型命令无精确快照：
                        // 状态已变又无从恢复，如实计失败。
                        throw new Exception(snap.ProbeState == null
                            ? "一次性命令无状态快照可回滚"
                            : "命令状态已由「" + snap.ProbeState + "」变为「"
                                + (current ?? "未知") + "」且无精确快照/逆命令可恢复");
                    }
                }
                catch (Exception ex)
                {
                    fail++;
                    Logger.Log("命令快照回滚失败 " + t.Name + " : " + ex.Message);
                }
            }
            List<BackupRecord> mine = new List<BackupRecord>();
            foreach (BackupRecord r in records) if (r.ItemId == t.Id) mine.Add(r);
            fail += Backup.Restore(mine);
            // 注册表也恢复后再回读与快照比对（混合项探针含注册表状态，
            // 先读会误判；DISM 待重启除外）
            if (snap != null && snap.HasCommand && snap.ProbeState != null
                && !DismRebootItems.Contains(t.Id))
            {
                string after = null;
                try { after = CmdState.State(t); } catch { }
                if (after != snap.ProbeState)
                {
                    fail++;
                    Logger.Log("回滚后状态「" + (after ?? "未知")
                        + "」与快照「" + snap.ProbeState + "」不一致 " + t.Name);
                }
            }
            CmdState.Invalidate();
            if (fail == 0) Snapshots.Remove(t.Id);
            return fail;
        }
    }

    // 退出自动清理残留：只删 WinTune 自己创建的一次性临时物——
    // 超长命令临时 .ps1、组织清理 keep 清单、SYSTEM 兜底脚本/清单/
    // 结果、注册表清理 SYSTEM 服务、组织清理 SYSTEM 计划任务、
    // 原子写 .tmp-* 残片、内网测速服务端监听。
    // 不删用户备份/日志/配置：WinTuneData 下 Backup/Logs/Config
    // 内容、journal.txt（事务回滚）、migrate-state（继续迁移）、
    // install-snapshot、C 盘旧 Policy/GPO 备份目录一律保留。
    public static class ExitCleanup
    {
        static int DeletePattern(string dir, string pattern)
        {
            int n = 0;
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
                foreach (string f in Directory.GetFiles(dir, pattern))
                {
                    try { File.Delete(f); n++; } catch { }
                }
            }
            catch { }
            return n;
        }

        // 残留服务/任务先用注册表/任务文件快速探存在，干净时退出
        // 不跑 sc/schtasks 全量查询拖慢关闭。
        static List<string> ResidualServices()
        {
            List<string> names = new List<string>();
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services", false))
                {
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                            if (sub.StartsWith("WinTuneRegClean-",
                                StringComparison.OrdinalIgnoreCase))
                                names.Add(sub);
                }
            }
            catch { }
            return names;
        }

        static List<string> ResidualTasks()
        {
            List<string> names = new List<string>();
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "Tasks");
                if (Directory.Exists(dir))
                    foreach (string f in Directory.GetFiles(dir,
                        "WinTuneOrgClean-*"))
                        names.Add(Path.GetFileName(f));
            }
            catch { }
            return names;
        }

        public static void Run()
        {
            try
            {
                int files = 0, services = 0, tasks = 0;
                try { LanSpeedServer.Stop(); } catch { }
                string temp = Path.GetTempPath();
                files += DeletePattern(temp, "WinTune-ps-*.ps1");
                files += DeletePattern(temp, "WinTune-keep-*.txt");
                string winTemp = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "Temp");
                files += DeletePattern(winTemp, "WinTuneRegClean-*.ps1");
                files += DeletePattern(winTemp, "WinTuneRegClean-*.ps1.result");
                files += DeletePattern(winTemp, "WinTuneOrgClean-*.ps1");
                files += DeletePattern(winTemp, "WinTuneOrgClean-*.txt");
                files += DeletePattern(winTemp, "WinTuneOrgClean-*.ps1.result");
                // 原子写残片（备份/迁移状态的 .tmp-* 中间文件），
                // 只删残片本身，不动同目录的备份/配置/日志文件。
                if (AppPaths.BackupDir != null)
                    files += DeletePattern(AppPaths.BackupDir, "*.tmp-*");
                if (AppPaths.ConfigDir != null)
                    files += DeletePattern(AppPaths.ConfigDir, "*.tmp-*");
                try
                {
                    string probe = Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, ".wintune_probe");
                    if (File.Exists(probe)) { File.Delete(probe); files++; }
                }
                catch { }
                // 注册表清理 SYSTEM 服务残留（正常流程已 sc delete，
                // 崩溃/强杀时可能留下）：先停再删。
                foreach (string svc in ResidualServices())
                {
                    string output;
                    // 服务名来自注册表子键名，可能含空格/&，加引号
                    // 防拼进 cmd 后被当命令分隔符执行。
                    try { Runner.Run("sc.exe stop \"" + svc + "\"", out output, 5); }
                    catch { }
                    try
                    {
                        if (Runner.Run("sc.exe delete \"" + svc + "\"", out output, 5) == 0)
                            services++;
                    }
                    catch { }
                }
                // 组织清理 SYSTEM 计划任务残留（正常流程已注销）。
                foreach (string task in ResidualTasks())
                {
                    string output;
                    try
                    {
                        if (Runner.Run("schtasks.exe /delete /tn \"" + task
                            + "\" /f", out output, 5) == 0) tasks++;
                    }
                    catch { }
                }
                if (files > 0 || services > 0 || tasks > 0)
                    Logger.Log("退出清理残留：临时文件 " + files
                        + " 个，服务 " + services + " 个，计划任务 "
                        + tasks + " 个（备份/日志/配置未动）");
            }
            catch { }
        }
    }
}
