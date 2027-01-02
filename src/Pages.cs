using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Management;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinTune
{
    public partial class MainForm
    {
        // ---------- 通用布局：按钮整组靠右（间距 12，右边距由调用方给） ----------
        // 放不下时整组等宽缩窄（BitLocker 弹窗最小宽 4 按钮需 636
        // > 内宽 576、驱动卸载 5 按钮需 798 > 内宽 696，曾溢出左缘）：
        // 左界按 24 计，窗口放大后按期望宽恢复。所有按钮靠右不变。
        void RightAlignButtons(int rightEdge, int y, params Button[] buttons)
        {
            RightAlignButtons(24, rightEdge, y, buttons);
        }
        // leftEdge 为按钮组左界（页面 24、磁盘条/卸载栏 12）：最小窗口
        // 按真实可用宽等宽缩窄；隐藏按钮不占位（否则靠右组被顶出左缘）。
        void RightAlignButtons(int leftEdge, int rightEdge, int y, params Button[] buttons)
        {
            List<Control> vis = new List<Control>();
            foreach (Button b in buttons)
                if (b != null && !b.IsDisposed && b.Visible) vis.Add(b);
            FitRightGroup(12, rightEdge - leftEdge, vis.ToArray());
            int x = rightEdge;
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                if (buttons[i] == null || buttons[i].IsDisposed || !buttons[i].Visible) continue;
                x -= buttons[i].Width;
                buttons[i].Location = new Point(x, y);
                x -= 12;
            }
        }

        // ---------- 长任务全局互斥 ----------
        // Pages 与 Program 同为 MainForm 的 partial 类，Program.cs 的
        // 私有字段 applying / 方法 SetApplying 在本文件直接可见，直接复用：
        // SetApplying(true) 禁用导航+整页控件，ShowModule 与主窗
        // FormClosing 都查 applying 切页/关窗拦截，不再另造静态忙计数。
        // 约定：TryBeginLongTask 必须在页面本地 setBusy(true) 之前调用，
        // EndLongTask 必须在本地恢复按钮之后调用——SetApplying 保存的是
        // 调用当刻的 Enabled，顺序反了会把按钮恢复成禁用态。
        // pageLongTaskActive 标记 applying 是本页任务占的，防止某个
        // worker 的 finally 误清 Program「应用」任务的 applying。
        bool pageLongTaskActive = false;
        string pageLongTaskName = null;
        int pageLongTaskGen = 0;
        bool TryBeginLongTask(string name)
        {
            int gen;
            return TryBeginLongTask(name, out gen);
        }
        // gen 令牌：兜底恢复回调凭令牌确认还是自己那次任务，
        // 不误清紧接着启动的下一个任务的锁
        bool TryBeginLongTask(string name, out int gen)
        {
            gen = 0;
            if (applying)
            {
                Logger.Log("长任务互斥：拒绝启动「" + name + "」，已有任务进行中"
                    + (pageLongTaskName != null ? "（" + pageLongTaskName + "）" : "（应用优化）"));
                MessageBox.Show("已有任务进行中"
                    + (pageLongTaskName != null ? "（" + pageLongTaskName + "）" : "")
                    + "，请等它完成后再操作。", "WinTune");
                return false;
            }
            pageLongTaskActive = true;
            pageLongTaskName = name;
            gen = ++pageLongTaskGen;
            SetApplying(true);
            return true;
        }
        // 只在 UI 线程调用（SetApplying 碰控件）；worker 完成回调里
        // 本地按钮恢复后调用，异常路径的 finally 也走这里。
        bool IsCurrentLongTask(int gen)
        {
            return pageLongTaskActive && gen == pageLongTaskGen;
        }
        void EndLongTask()
        {
            if (!pageLongTaskActive) return;
            pageLongTaskActive = false;
            pageLongTaskName = null;
            SetApplying(false);
        }

        // 对话框 worker 运行中拦截关窗，避免回调写已释放控件、长任务锁无人释放
        void GuardDialogClose(Form f, Func<bool> isBusy, Action onBlocked)
        {
            f.FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!isBusy()) return;
                e.Cancel = true;
                if (onBlocked != null) onBlocked();
            };
        }
        // worker 回调投递失败时经主窗释放长任务锁（finally 兜底）
        void EndLongTaskFromWorker()
        {
            try { BeginInvoke((MethodInvoker)delegate { EndLongTask(); }); }
            catch (Exception ex) { Logger.Log("释放长任务锁失败: " + ex.Message); }
        }
        static bool IsReparse(string path)
        {
            uint attr = GetFileAttributesW(ToLongPath(path));
            if (attr != 0xFFFFFFFF) return (attr & 0x400) != 0; // FILE_ATTRIBUTE_REPARSE_POINT
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return false; }
        }

        // ---- 长路径（>260）：更新下载缓存等目录层级深，普通
        // FileInfo/Directory.GetFiles 在 .NET Framework 下逐个抛
        // PathTooLong（实测 539 个文件读不到大小、551 个跳过删不掉、
        // 日志逐文件刷屏）。枚举/大小/删除统一走 Win32 + \\?\
        // 前缀绕过 MAX_PATH；对外仍返回普通路径，显示/相对路径
        // 计算不受前缀影响。UNC 走 \\?\UNC\ 形式。
        static string ToLongPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + path.Substring(2);
            if (path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
                return @"\\?\" + path.Replace('/', '\\');
            return path;
        }
        static string StripLongPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path.Substring(4);
            return path;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFileAttributesW(string lpFileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFileW(string lpFileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool RemoveDirectoryW(string lpPathName);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FileAttributeData
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetFileAttributesExW(string lpFileName, int fInfoLevelId,
            out Win32FileAttributeData lpFileInformation);
        static bool LongExists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return GetFileAttributesW(ToLongPath(path)) != 0xFFFFFFFF;
        }
        static bool LongIsDirectory(string path)
        {
            uint attr = GetFileAttributesW(ToLongPath(path));
            return attr != 0xFFFFFFFF && (attr & 0x10) != 0; // FILE_ATTRIBUTE_DIRECTORY
        }
        // 长路径读大小：失败抛 Win32 错误码供调用方聚合计数
        static long LongFileSize(string path)
        {
            Win32FileAttributeData data;
            if (!GetFileAttributesExW(ToLongPath(path), 0, out data))
                throw new IOException("Win32 错误 " + Marshal.GetLastWin32Error());
            return ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
        }
        // 长路径删文件：先清只读/系统属性再删，删后回读确认；
        // 返回 0=已删（或本不存在），否则 Win32 错误码
        // （5 拒绝访问 / 32 占用 / 33 锁定等，调用方分类跳过/失败）。
        static int DeleteFileLong(string path)
        {
            string lp = ToLongPath(path);
            if (GetFileAttributesW(lp) == 0xFFFFFFFF)
            {
                int e = Marshal.GetLastWin32Error();
                return (e == 2 || e == 3) ? 0 : e; // 不存在算已删
            }
            SetFileAttributesW(lp, 0x80); // FILE_ATTRIBUTE_NORMAL
            if (DeleteFileW(lp)) return LongExists(path) ? -1 : 0;
            int err = Marshal.GetLastWin32Error();
            return LongExists(path) ? err : 0;
        }
        static bool RemoveDirLong(string path)
        {
            return RemoveDirectoryW(ToLongPath(path)) || !LongExists(path);
        }
        // 递归删除但不跟随 junction/符号链接：链接本身只删链接，不删目标。
        // 长路径走 Win32 枚举/删除；任一文件删不掉抛错，调用方计失败，
        // 不把残留报成已删除。根是链接时只删链接本身。
        static void DeleteTreeSafe(string path)
        {
            if (!LongExists(path)) return;
            if (IsReparse(path))
            {
                bool ok = LongIsDirectory(path) ? RemoveDirLong(path)
                    : DeleteFileLong(path) == 0;
                if (!ok || LongExists(path))
                    throw new IOException("链接删除失败：" + path);
                return;
            }
            if (!LongIsDirectory(path))
            {
                int e = DeleteFileLong(path);
                if (e != 0) throw new IOException("文件删除失败 Win32 错误 " + e + "：" + path);
                return;
            }
            List<string> errors = new List<string>();
            List<string> links = new List<string>();
            List<string> files = EnumerateFilesRecursive(path, errors, null, links);
            int failed = 0; string first = null;
            foreach (string f in files)
            {
                int e = DeleteFileLong(f);
                if (e != 0) { failed++; if (first == null) first = f + " Win32 错误 " + e; }
            }
            foreach (string link in links)
            {
                bool ok = LongIsDirectory(link) ? RemoveDirLong(link)
                    : DeleteFileLong(link) == 0;
                if (!ok) { failed++; if (first == null) first = link; }
            }
            // 空目录自深到浅删（Win32 枚举，长路径可用；链接目录已删）
            List<string> dirs = CollectDirsRecursive(path, errors);
            dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
            foreach (string d in dirs) RemoveDirLong(d);
            RemoveDirLong(path);
            if (LongExists(path) || failed > 0 || errors.Count > 0)
                throw new IOException("目录未删干净：" + path
                    + (first != null ? "，例：" + first : "")
                    + (errors.Count > 0 ? "，" + errors[0] : ""));
        }
        // 收集 root 下全部真实子目录（不跟随链接），读不了记 errors。
        static List<string> CollectDirsRecursive(string root, List<string> errors)
        {
            List<string> dirs = new List<string>();
            Stack<string> stack = new Stack<string>();
            stack.Push(StripLongPath(root).TrimEnd('\\'));
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                Win32FindData fd;
                IntPtr h = FindFirstFileW(ToLongPath(dir) + @"\*", out fd);
                if (h == new IntPtr(-1))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 2 && err != 3 && errors != null)
                        errors.Add("无法读取目录 " + dir + "：Win32 错误 " + err);
                    continue;
                }
                try
                {
                    do
                    {
                        string name = fd.cFileName;
                        if (name == "." || name == ".." || string.IsNullOrEmpty(name)) continue;
                        if ((fd.dwFileAttributes & 0x10) == 0) continue;
                        if ((fd.dwFileAttributes & 0x400) != 0) continue;
                        string sub = dir + "\\" + name;
                        dirs.Add(sub);
                        stack.Push(sub);
                    } while (FindNextFileW(h, out fd));
                }
                finally { FindClose(h); }
            }
            return dirs;
        }
        // 名称段安全：拒路径分隔符、..、引号等注入字符
        static bool SafeNameSegment(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s == "." || s == "..") return false;
            foreach (char c in s)
                if (c == '\\' || c == '/' || c == '"' || c == ':' || c < 32) return false;
            return true;
        }

        // 超时杀进程树：只 Kill cmd.exe 会留下 sfc/dism 子进程继续跑。
        static void KillProcessTree(System.Diagnostics.Process proc)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo(SysExePath("taskkill.exe"),
                        "/PID " + proc.Id + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (System.Diagnostics.Process tk = System.Diagnostics.Process.Start(psi))
                    if (tk != null) tk.WaitForExit(5000);
            }
            catch { }
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { proc.WaitForExit(3000); } catch { }
        }

        // 系统工具全路径：裸名经 cmd/PATH/current-dir 搜索，管理员进程
        // 在下载目录运行时同名假 exe 可被优先执行（DLL/EXE 劫持）。
        static string SysExePath(string name)
        {
            return Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.System), name);
        }
        static string PowerShellPath()
        {
            return Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
        }

        class UserFolder
        {
            public string Name, Guid, RegName;
            public UserFolder(string name, string guid, string regName)
            { Name = name; Guid = guid; RegName = regName; }
        }
        static readonly UserFolder[] Folders = new UserFolder[] {
            new UserFolder("桌面", "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", "Desktop"),
            new UserFolder("文档", "{FDD39AD0-238F-46AF-ADB4-6C8548C38C6B}", "Personal"),
            new UserFolder("下载", "{374DE290-123F-4565-9164-39C4925E467B}", "{374DE290-123F-4565-9164-39C4925E467B}"),
            new UserFolder("图片", "{33E28130-4E1E-4676-835A-98395C3BC3BB}", "My Pictures"),
            new UserFolder("音乐", "{4BD8D571-6D19-48D3-BE97-422220080E43}", "My Music"),
            new UserFolder("视频", "{18989B1D-99B5-455B-841C-AB7C74E4DDFC}", "My Video"),
            new UserFolder("收藏夹", "{1777F761-68AD-4D8A-87BD-30B759FA33DD}", "Favorites"),
            new UserFolder("保存的游戏", "{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}", "{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}"),
            new UserFolder("搜索", "{7D1D3A04-DEBB-4115-95CF-2F29DA2920DA}", "{7D1D3A04-DEBB-4115-95CF-2F29DA2920DA}"),
            new UserFolder("链接", "{BFB9D5E0-C6A9-404C-B2B2-AE6DB6AF4968}", "{BFB9D5E0-C6A9-404C-B2B2-AE6DB6AF4968}"),
        };
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHSetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, string pszPath);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
        static bool SetKnownFolder(UserFolder f, string dst)
        {
            try
            {
                Guid g = new Guid(f.Guid);
                return SHSetKnownFolderPath(ref g, 0, IntPtr.Zero, dst) == 0;
            }
            catch { return false; }
        }
        static string CurrentFolderPath(UserFolder f)
        {
            try
            {
                Guid g = new Guid(f.Guid);
                IntPtr p;
                if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out p) == 0 && p != IntPtr.Zero)
                {
                    string s = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            try
            {
                string v = Reg.Read(new RegEntry("HKCU",
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                    f.RegName, "STRING", null, null));
                if (!string.IsNullOrEmpty(v)) return Environment.ExpandEnvironmentVariables(v);
            }
            catch { }
            // API 与注册表都失败时按英文目录名拼（实际目录是
            // Desktop/Documents 等，中文显示名拼出来不存在）。
            string en = f.Name == "桌面" ? "Desktop" : f.Name == "文档" ? "Documents"
                : f.Name == "下载" ? "Downloads" : f.Name == "图片" ? "Pictures"
                : f.Name == "音乐" ? "Music" : f.Name == "视频" ? "Videos"
                : f.Name == "收藏夹" ? "Favorites" : f.Name == "保存的游戏" ? "Saved Games"
                : f.Name == "搜索" ? "Searches" : f.Name == "链接" ? "Links" : f.Name;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), en);
        }

        // 优化/还原/长任务完成时不再弹注销/重启询问：只记标记，
        // 退出软件时统一询问是否重启（AskRestartOnExit，默认否）。
        // 各完成路径都走这里记标记；
        // 只读扫描/诊断/测速不调用，不会误记。
        void MarkRestartPending(string reason)
        {
            restartPromptPending = true;
            Logger.Log("已记录待重启提示（退出时询问）: " + reason);
        }
        // 退出软件时询问是否重启：默认「否」（回车/Esc/关窗都
        // 不重启、直接退出），防误点丢未保存工作。只在本
        // 次运行做过实际改动时由主窗 FormClosing 调用一次。
        void AskRestartOnExit()
        {
            DialogResult r = MessageBox.Show(
                "本次已执行优化/修改，部分设置重启后完全生效。\n\n"
                + "现在重启电脑吗？未保存的工作请先保存。\n"
                + "选「否」直接退出，不重启。",
                "退出 WinTune", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r == DialogResult.Yes) RunShutdown("/r /t 0");
            else Logger.Log("退出询问：用户选不重启");
        }
        static string MigrateStateFile
        { get { return Path.Combine(AppPaths.BackupDir, "migrate-state.txt"); } }
        // 镜像记录固定放 LocalAppData：便携版 exe 换目录/下载新版到
        // 别处时 WinTuneData 跟着 exe 走，旧记录就找不到了，
        // 「继续未完成迁移」会报没有任务/不起作用。双写双读合并。
        static string MigrateStateMirror
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "WinTune", "migrate-state.txt");
            }
        }
        static bool WriteStateFile(string path, List<string> lines)
        {
            string dir = Path.GetDirectoryName(path);
            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllLines(tmp, lines.ToArray(), Encoding.UTF8);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
            return true;
        }
        // 返回是否落盘成功：调用方据此中止迁移/计数，状态写不进去
        // 还继续移动文件，崩溃后就无从继续/回滚。临时文件+替换，
        // 不留半写的状态文件。主文件与镜像任一成功即可继续。
        static bool SaveMigrateState(List<string> lines)
        {
            bool ok = false;
            try { ok = WriteStateFile(MigrateStateFile, lines); }
            catch (Exception ex) { Logger.Log("保存迁移状态失败（主文件）: " + ex.Message); }
            try
            {
                if (!string.Equals(MigrateStateMirror, MigrateStateFile,
                        StringComparison.OrdinalIgnoreCase))
                    ok = WriteStateFile(MigrateStateMirror, lines) || ok;
            }
            catch (Exception ex) { Logger.Log("保存迁移状态失败（镜像）: " + ex.Message); }
            return ok;
        }
        static void DeleteMigrateState()
        {
            try { if (File.Exists(MigrateStateFile)) File.Delete(MigrateStateFile); } catch { }
            try { if (File.Exists(MigrateStateMirror)) File.Delete(MigrateStateMirror); } catch { }
        }
        // 合并主文件+镜像：同目录记录以较新文件为准（旧文件先入、
        // 新文件覆盖同名行），异常行保留不丢。无记录返回空数组。
        static string[] LoadMigrateStateLines()
        {
            List<string> paths = new List<string>();
            if (File.Exists(MigrateStateFile)) paths.Add(MigrateStateFile);
            if (File.Exists(MigrateStateMirror)
                && !string.Equals(MigrateStateMirror, MigrateStateFile,
                    StringComparison.OrdinalIgnoreCase))
                paths.Add(MigrateStateMirror);
            paths.Sort(delegate(string a, string b)
            {
                return File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b));
            });
            List<string> merged = new List<string>();
            foreach (string path in paths)
            {
                string[] fileLines;
                try { fileLines = File.ReadAllLines(path); }
                catch (Exception ex)
                {
                    Logger.Log("读取迁移记录失败 " + path + ": " + ex.Message);
                    continue;
                }
                foreach (string line in fileLines)
                {
                    if (line.Trim().Length == 0) continue;
                    string name = line.Split('|')[0];
                    int idx = -1;
                    for (int i = 0; i < merged.Count; i++)
                        if (merged[i].Split('|')[0] == name) idx = i;
                    if (idx >= 0) merged[idx] = line;
                    else merged.Add(line);
                }
            }
            if (merged.Count > 0)
                Logger.Log("读取迁移记录 " + merged.Count + " 条（来源 "
                    + string.Join(";", paths.ToArray()) + "）");
            return merged.ToArray();
        }
        static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double v = bytes;
            string[] units = new string[] { "KB", "MB", "GB", "TB" };
            int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
            return v.ToString("0.00") + " " + units[i];
        }
        static string Sha256File(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }

        // 目标路径合法性：非法字符/非法段名捕获为错误信息，不抛异常崩溃。
        static bool ValidTargetPath(string path, out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(path)) { error = "路径为空"; return false; }
            try
            {
                if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                { error = "含非法字符"; return false; }
                if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':'
                    || (path[2] != '\\' && path[2] != '/'))
                { error = "不是盘符完整路径（需如 D:\\UserData，不支持 UNC/相对路径）"; return false; }
                string full = Path.GetFullPath(path);
                string root = Path.GetPathRoot(full);
                string rest = full.Substring(root.Length);
                foreach (string seg in rest.Split('\\'))
                {
                    if (seg.Length == 0) continue;
                    string baseSeg = seg.Split('.')[0].ToUpperInvariant();
                    if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || seg.EndsWith(".") || seg.EndsWith(" ")
                        || baseSeg == "CON" || baseSeg == "PRN" || baseSeg == "AUX"
                        || baseSeg == "NUL" || baseSeg == "CLOCK$"
                        || (baseSeg.Length == 4
                            && (baseSeg.StartsWith("COM") || baseSeg.StartsWith("LPT"))
                            && char.IsDigit(baseSeg[3])))
                    { error = "目录名不合法/保留名：" + seg; return false; }
                }
                // 目标不能落在系统目录/程序目录内：已知文件夹指向
                // Windows/Program Files 会让应用往系统区写个人文件，
                // 回滚/清理也可能误删系统内容。
                string fullTrim = full.TrimEnd('\\');
                foreach (string sysDir in new string[] {
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                {
                    if (string.IsNullOrEmpty(sysDir)) continue;
                    string sd = sysDir.TrimEnd('\\');
                    if (string.Equals(fullTrim, sd, StringComparison.OrdinalIgnoreCase)
                        || fullTrim.StartsWith(sd + "\\", StringComparison.OrdinalIgnoreCase))
                    { error = "目标不能在系统/程序目录内：" + full; return false; }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // 同步已知文件夹指向：Known Folder API + User Shell Folders/Shell Folders 注册表。
        // 值名去重（下载/保存的游戏/搜索/链接 RegName==Guid，不重复写）；
        // 任一步失败恢复原值再抛错，不留「部分指向已改却报未切换」。
        static bool SyncKnownFolder(UserFolder f, string dst)
        {
            if (!Directory.Exists(dst) || IsReparse(dst))
                throw new Exception("目标目录不存在或是链接目录，未切换指向：" + dst);
            List<RegEntry> targets = new List<RegEntry>();
            HashSet<string> seen = new HashSet<string>();
            foreach (string keyPath in new string[] {
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders" })
                foreach (string valName in new string[] { f.Guid, f.RegName })
                {
                    string id = keyPath + "|" + valName;
                    if (!seen.Add(id)) continue;
                    targets.Add(new RegEntry("HKCU", keyPath, valName, "STRING", dst, null));
                }
            Dictionary<string, string> oldVals = new Dictionary<string, string>();
            foreach (RegEntry e in targets)
            {
                try { oldVals[e.Path + "|" + e.Name] = Reg.Read(e); }
                catch { oldVals[e.Path + "|" + e.Name] = null; }
            }
            try
            {
                bool apiOk = SetKnownFolder(f, dst);
                foreach (RegEntry e in targets) Reg.Write(e, dst);
                // 回读校验：写了不等于生效（策略改写/权限），回读不是
                // 目标路径就抛错计失败，不报「已切换指向」的假成功。
                // 全部目标值逐个回读（只查一个会漏 Shell Folders/Guid
                // 值被策略改写的不一致）；%USERPROFILE% 等写法展开后比。
                foreach (RegEntry e in targets)
                {
                    string back = Reg.Read(e);
                    string backExp = string.IsNullOrEmpty(back) ? ""
                        : Environment.ExpandEnvironmentVariables(back);
                    if (!string.Equals(backExp.TrimEnd('\\'), dst.TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase))
                        throw new Exception("已知文件夹指向回读不一致（" + e.Path
                            + "\\" + e.Name + " 当前 "
                            + (string.IsNullOrEmpty(back) ? "<空>" : back)
                            + "，应为 " + dst + "）");
                }
                return apiOk;
            }
            catch (Exception ex)
            {
                bool restored = true;
                foreach (RegEntry e in targets)
                {
                    try { Reg.Write(e, oldVals[e.Path + "|" + e.Name]); }
                    catch { restored = false; }
                }
                throw new Exception(ex.Message + (restored
                    ? "；指向已恢复原值，未切换"
                    : "；指向恢复原值也失败，部分指向可能已改，请人工核对 User Shell Folders"));
            }
        }

        class MoveResult
        {
            public int Moved, Failed, Backups, HashChecked, HashOk, SkippedLinks, SkippedExisting;
            public long MovedBytes;
        }

        // 逐目录枚举文件：某个子目录无权限/被删时只记该目录错误并
        // 继续其余目录，不像 GetFiles(AllDirectories) 一处抛错整棵
        // 枚举作废、更不能把枚举失败当成「空目录/已干净」。
        // errors 非空表示枚举不完整，调用方必须计失败/跳过。
        static List<string> EnumerateFilesRecursive(string root, List<string> errors)
        {
            return EnumerateFilesRecursive(root, errors, null);
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindData
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindData lpFindFileData);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFileW(IntPtr hFindFile, out Win32FindData lpFindFileData);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FindClose(IntPtr hFindFile);

        // onProgress(已枚举文件数) 每目录回调一次，调用方节流刷 UI。
        // 枚举走 FindFirstFileW + \\?\ 前缀：深层长路径（更新下载
        // 缓存 >260）也能列全；返回普通路径（无前缀）。
        // junction/符号链接不跟随（防循环/越界/重复移动目标内容）。
        // links 非空（迁移）：链接收集到 links 跳过、不计错误——
        // 文档里的 My Music/My Pictures/My Videos 等系统兼容 junction
        // 指向音乐/图片/视频目录，内容由目标目录自身迁移或保留，
        // 不能因这几个链接让整个目录迁移失败、不切换指向。
        // links 为空（清理等）：仍记未完成，静默跳过会报清理成功、
        // 链接内容却留在原处。
        static List<string> EnumerateFilesRecursive(string root, List<string> errors,
            Action<int> onProgress)
        {
            return EnumerateFilesRecursive(root, errors, onProgress, null);
        }
        static List<string> EnumerateFilesRecursive(string root, List<string> errors,
            Action<int> onProgress, List<string> links)
        {
            List<string> files = new List<string>();
            if (!LongIsDirectory(root)) return files;
            // 根目录本身是 junction 时绝不跟随：否则清理/迁移会删/移
            // 链接目标的全部内容（%TEMP% 等被重定向时尤甚）。
            if (IsReparse(root))
            {
                if (links != null) links.Add(root);
                else if (errors != null)
                    errors.Add("根目录是链接目录（junction/符号链接），未跟随: " + root);
                return files;
            }
            Stack<string> stack = new Stack<string>();
            stack.Push(StripLongPath(root).TrimEnd('\\'));
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                Win32FindData fd;
                IntPtr h = FindFirstFileW(ToLongPath(dir) + @"\*", out fd);
                if (h == new IntPtr(-1))
                {
                    int err = Marshal.GetLastWin32Error();
                    // 空目录 FindFirst 报 FILE_NOT_FOUND，不算读失败
                    if (err != 2 && err != 3 && errors != null)
                        errors.Add("无法读取目录 " + dir + "：Win32 错误 " + err);
                    if (onProgress != null) onProgress(files.Count);
                    continue;
                }
                try
                {
                    do
                    {
                        string name = fd.cFileName;
                        if (name == "." || name == ".." || string.IsNullOrEmpty(name)) continue;
                        string full = dir + "\\" + name;
                        bool isDir = (fd.dwFileAttributes & 0x10) != 0;
                        if ((fd.dwFileAttributes & 0x400) != 0)
                        {
                            // 链接目录/链接文件：迁移时跳过计数，
                            // 其余场景记未完成（见上方注释）。
                            if (links != null) links.Add(full);
                            else if (errors != null)
                                errors.Add("链接目录未跟随（junction/符号链接）: " + full);
                        }
                        else if (isDir) stack.Push(full);
                        else files.Add(full);
                    } while (FindNextFileW(h, out fd));
                }
                finally { FindClose(h); }
                if (onProgress != null) onProgress(files.Count);
            }
            return files;
        }
        // 日志聚合：逐文件错误只记一条汇总（计数 + 首例），
        // 不再几百行刷屏；errors 列表本身仍逐条计数供 UI 显示。
        static void LogAggregated(string prefix, List<string> errors)
        {
            if (errors == null || errors.Count == 0) return;
            Logger.Log(prefix + " 共 " + errors.Count + " 处，例：" + errors[0]
                + (errors.Count > 1 ? "（其余 " + (errors.Count - 1) + " 处同类，已聚合不逐条记）" : ""));
        }

        // 目标已有同名项不覆盖：唯一备份名（文件/目录/链接通用，
        // 目标名或备份名任一已存在都避开）。
        static string UniqueBakPath(string path)
        {
            string bak = path + ".wintune-bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            int n = 1;
            while (LongExists(bak))
                bak = path + ".wintune-bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (n++);
            return bak;
        }
        // 把目标已有同名文件/目录/链接整体改名备份（链接只移链接本身，
        // 不动其指向内容），腾出原名给迁入项；返回备份路径。
        static string RenameAside(string path, MoveResult r)
        {
            string bak = UniqueBakPath(path);
            if (Directory.Exists(path)) Directory.Move(path, bak);
            else File.Move(path, bak);
            if (r != null) r.Backups++;
            Logger.Log("迁移目标已有同名项改名备份 " + path + " -> " + bak);
            return bak;
        }
        // 确保 path 是真实目录：已存在真实目录直接合并保留其内容；
        // 已存在同名文件或链接（junction 会把文件写到别处）先改名
        // 备份再建目录，绝不覆盖/穿透原有项。
        static void EnsureRealDirectory(string path, MoveResult r)
        {
            if (Directory.Exists(path) && !IsReparse(path)) return;
            if (File.Exists(path) || Directory.Exists(path)) RenameAside(path, r);
            Directory.CreateDirectory(path);
        }
        // 确保 dst 下 relParent 各级都是真实目录（逐级合并/改名备份）。
        static void EnsureParentDirs(string dst, string relParent, MoveResult r)
        {
            EnsureRealDirectory(dst, r);
            if (string.IsNullOrEmpty(relParent)) return;
            string cur = dst;
            foreach (string seg in relParent.Split('\\'))
            {
                if (seg.Length == 0) continue;
                if (seg == "." || seg == ".." || seg.IndexOfAny(
                        Path.GetInvalidFileNameChars()) >= 0)
                    throw new IOException("相对路径段不合法：" + seg);
                cur = Path.Combine(cur, seg);
                EnsureRealDirectory(cur, r);
            }
        }

        // 移动一棵目录树：目标已有目录合并保留、已有同名文件不覆盖
        // （内容相同跳过，不同先改名备份 .wintune-bak-时间戳）；
        // 单文件失败计数并记清单，不中断其余文件。files 为 null 时现场枚举。
        // 源目录不存在计失败（不建空目标冒充迁移成功）；
        // 移动后大小/哈希校验失败不把坏文件留在目标位置冒充好文件：
        // 先移回源位置，移不回则改名 .wintune-bad-时间戳 隔离并报路径；
        // onFile 只在文件真正成功后回调，进度只算成功文件。
        static MoveResult MoveTree(string src, string dst, List<string> files,
            Dictionary<string, string> hashes, List<string> errors,
            Action<string, long> onFile)
        {
            return MoveTree(src, dst, files, hashes, errors, onFile, null);
        }
        // links：预枚举时跳过的链接目录/文件，只计数报告不计失败；
        // files 为 null 现场枚举时链接同样跳过计数。
        static MoveResult MoveTree(string src, string dst, List<string> files,
            Dictionary<string, string> hashes, List<string> errors,
            Action<string, long> onFile, List<string> links)
        {
            MoveResult r = new MoveResult();
            if (!Directory.Exists(src))
            {
                r.Failed++;
                if (errors != null) errors.Add("源目录不存在，未移动：" + src);
                Logger.Log("迁移源目录不存在 " + src);
                return r;
            }
            // 源本身是 junction：移动会搬空链接目标且指向切换后
            // 原链接失效。计失败不切换，请先解除链接再迁移。
            if (IsReparse(src))
            {
                r.Failed++;
                if (errors != null) errors.Add("源目录是链接目录（junction），未移动、未切换指向：" + src);
                Logger.Log("迁移源是链接目录，拒绝移动 " + src);
                return r;
            }
            // 目标父链任一级是链接，文件实际落到别处：拒绝。
            {
                string parent = Path.GetDirectoryName(dst.TrimEnd('\\'));
                while (!string.IsNullOrEmpty(parent) && parent.Length > 3)
                {
                    if (Directory.Exists(parent) && IsReparse(parent))
                    {
                        r.Failed++;
                        if (errors != null) errors.Add("目标父目录是链接目录，未移动：" + parent);
                        return r;
                    }
                    parent = Path.GetDirectoryName(parent);
                }
            }
            EnsureRealDirectory(dst, r);
            if (links != null && links.Count > 0)
            {
                r.SkippedLinks += links.Count;
                Logger.Log("迁移跳过链接目录/文件 " + links.Count + " 个（未跟随，不计失败），例：" + links[0]);
            }
            if (files == null)
            {
                List<string> enumErrors = new List<string>();
                List<string> enumLinks = new List<string>();
                files = EnumerateFilesRecursive(src, enumErrors, null, enumLinks);
                if (enumLinks.Count > 0)
                {
                    r.SkippedLinks += enumLinks.Count;
                    Logger.Log("迁移跳过链接目录/文件 " + enumLinks.Count + " 个（未跟随，不计失败），例：" + enumLinks[0]);
                }
                if (enumErrors.Count > 0)
                {
                    // 枚举不完整：已枚举到的照常移，但整目录计失败，
                    // 调用方不切换指向，未枚举到的文件留在源处。
                    r.Failed += enumErrors.Count;
                    if (errors != null) errors.AddRange(enumErrors);
                    LogAggregated("迁移枚举不完整", enumErrors);
                }
            }
            string srcTrim = src.TrimEnd('\\');
            foreach (string fp in files)
            {
                long size = 0;
                try { size = LongFileSize(fp); } catch { }
                string dest = null, bak = null;
                bool moved = false;
                try
                {
                    // 路径遍历防护：清单外/含 .. 的路径绝不拼到目标外
                    if (!fp.StartsWith(srcTrim + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("文件不在源目录内，已跳过：" + fp);
                    string rel = fp.Substring(srcTrim.Length).TrimStart('\\');
                    foreach (string seg in rel.Split('\\'))
                        if (seg == ".." || seg == ".")
                            throw new IOException("相对路径含遍历段，已跳过：" + fp);
                    dest = Path.Combine(dst, rel);
                    if (!dest.StartsWith(dst.TrimEnd('\\') + "\\",
                        StringComparison.OrdinalIgnoreCase))
                        throw new IOException("目标路径越界，已跳过：" + dest);
                    EnsureParentDirs(dst, Path.GetDirectoryName(rel), r);
                    if (Directory.Exists(dest))
                    {
                        // 目标同名是目录/链接：整体改名备份，不覆盖不穿透
                        bak = RenameAside(dest, r);
                    }
                    else if (File.Exists(dest))
                    {
                        // 目标已有同名文件不覆盖：desktop.ini 保留目标
                        // 原有（新位置的本地化配置），内容完全相同跳过；
                        // 跳过时删源副本完成迁移，目标原文件原样保留。
                        bool same = false;
                        bool isDesktopIni = string.Equals(Path.GetFileName(dest),
                            "desktop.ini", StringComparison.OrdinalIgnoreCase);
                        if (LongFileSize(dest) == size)
                        {
                            try { same = Sha256File(dest) == Sha256File(fp); }
                            catch { same = false; }
                        }
                        if (isDesktopIni && !same)
                        {
                            // 目标 desktop.ini 保留原样，源的改名保存在
                            // 目标旁，不静默删除内容不同的源文件。
                            string keep = UniqueBakPath(dest);
                            File.Move(fp, keep);
                            r.Backups++; r.SkippedExisting++;
                            Logger.Log("迁移 desktop.ini 内容不同，目标保留原样，源改名保存 " + keep);
                            if (onFile != null) onFile(fp, size);
                            continue;
                        }
                        if (same)
                        {
                            File.Delete(fp);
                            r.SkippedExisting++;
                            Logger.Log("迁移目标已有同名文件，跳过不覆盖 " + dest + "（源副本已删）");
                            if (onFile != null) onFile(fp, size);
                            continue;
                        }
                        bak = RenameAside(dest, r);
                    }
                    File.Move(fp, dest);
                    moved = true;
                    if (LongFileSize(dest) != size)
                        throw new Exception("移动后大小不一致");
                    if (hashes != null && hashes.ContainsKey(fp))
                    {
                        r.HashChecked++;
                        if (Sha256File(dest) == hashes[fp]) r.HashOk++;
                        else throw new Exception("哈希校验不一致");
                    }
                    r.Moved++; r.MovedBytes += size;
                    if (onFile != null) onFile(fp, size);
                }
                catch (Exception ex)
                {
                    r.Failed++;
                    string extra = "";
                    if (dest != null && File.Exists(dest))
                    {
                        if (moved && !File.Exists(fp))
                        {
                            // 校验失败/移动后异常：坏文件不留在目标位置。
                            // 先移回源位置保住数据；移不回改名隔离。
                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(fp));
                                File.Move(dest, fp);
                                extra = "，已移回源位置";
                                // 目标原有同名文件备份一并还原
                                if (bak != null && (File.Exists(bak) || Directory.Exists(bak))
                                    && !File.Exists(dest) && !Directory.Exists(dest))
                                {
                                    try
                                    {
                                        if (Directory.Exists(bak)) Directory.Move(bak, dest);
                                        else File.Move(bak, dest);
                                        r.Backups--;
                                    }
                                    catch { extra += "；目标原有项备份保留在 " + bak; }
                                }
                            }
                            catch
                            {
                                try
                                {
                                    string bad = dest + ".wintune-bad-"
                                        + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                                    int n = 1;
                                    while (File.Exists(bad)) bad = dest + ".wintune-bad-"
                                        + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (n++);
                                    File.Move(dest, bad);
                                    extra = "，校验失败文件已隔离为 " + bad + "（未留在目标位置）";
                                }
                                catch { extra = "，且无法移回/隔离，文件仍在 " + dest + "，请人工处理"; }
                            }
                        }
                        else if (!moved && File.Exists(fp) && bak == null)
                        {
                            // 跨卷复制中途失败留下的半成品：源文件还在，
                            // 删掉目标半成品，不留坏文件。
                            try { File.Delete(dest); extra = "，目标半成品已删除，源文件保留"; }
                            catch { extra = "，目标半成品删除失败：" + dest; }
                        }
                        else if (!moved && bak != null && (File.Exists(bak) || Directory.Exists(bak)))
                            extra = "，目标原有项备份在 " + bak;
                    }
                    if (bak != null && dest != null && !File.Exists(dest) && !Directory.Exists(dest)
                        && (File.Exists(bak) || Directory.Exists(bak)))
                    {
                        // 源移动失败且目标已空：把目标原有项备份移回原名，
                        // 不让它只剩 .wintune-bak 名消失。
                        try
                        {
                            if (Directory.Exists(bak)) Directory.Move(bak, dest);
                            else File.Move(bak, dest);
                            r.Backups--; extra += "，目标原有项已恢复原名";
                        }
                        catch { extra += "，目标原有项备份保留在 " + bak; }
                    }
                    if (errors != null) errors.Add(fp + " : " + ex.Message + extra + "（可能被占用/权限不足）");
                    Logger.Log("迁移文件失败 " + fp + " : " + ex.Message + extra);
                }
            }
            // 空子目录在目标端重建 + 清理源空目录：Win32 枚举
            // （长路径可用、不跟随链接）；读不了计失败不假报完整。
            try
            {
                if (Directory.Exists(src))
                {
                    List<string> dirErrors = new List<string>();
                    List<string> dirs = CollectDirsRecursive(src, dirErrors);
                    foreach (string sub in dirs)
                    {
                        string rel = sub.Substring(srcTrim.Length).TrimStart('\\');
                        try { EnsureParentDirs(dst, rel, r); }
                        catch (Exception ex)
                        {
                            r.Failed++;
                            if (errors != null) errors.Add("目标子目录创建失败 " + rel + "：" + ex.Message);
                        }
                    }
                    if (dirErrors.Count > 0)
                    {
                        r.Failed += dirErrors.Count;
                        if (errors != null) errors.AddRange(dirErrors);
                    }
                    dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    // RemoveDirectory 只删空目录，非空自动失败保留
                    foreach (string d in dirs) RemoveDirLong(d);
                }
            }
            catch { }
            return r;
        }

        // ---------- 用户目录迁移 ----------
        void BuildMigratePage()
        {
            content.Controls.Add(MakeLabel("用户目录迁移", 24, 20, 16, true));
            Label desc = MakeLabel("把桌面/文档/下载等已知文件夹迁到其它盘，释放 C 盘。单选或批量勾选，确认目标后点迁移。AppData 不纳入一键迁移。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 28;
            content.Controls.Add(desc);

            // 目标框：圆角、与按钮等高 32、占位提示在框内（无框外标签）
            MintSearchPanel targetWrap = new MintSearchPanel();
            targetWrap.Location = new Point(24, 86);
            targetWrap.Width = 600; targetWrap.Height = BtnH;
            TextBox target = new TextBox();
            target.BorderStyle = BorderStyle.None;
            target.BackColor = MintTheme.Salt;
            target.Text = Directory.Exists(@"D:\") ? @"D:\UserData" : @"C:\UserData";
            SetPlaceholder(target, @"目标根目录，如 D:\UserData");
            targetWrap.Controls.Add(target);
            targetWrap.Click += delegate { target.Focus(); };
            Action layoutTargetInner = delegate
            {
                target.Location = new Point(6,
                    Math.Max(0, (targetWrap.ClientSize.Height - target.PreferredHeight) / 2));
                target.Width = Math.Max(40, targetWrap.ClientSize.Width - 12);
            };
            targetWrap.Resize += delegate { layoutTargetInner(); };
            layoutTargetInner();
            content.Controls.Add(targetWrap);
            Button browse = MakeButton("浏览…", 0, 86);
            browse.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "选择迁移目标根目录";
                    if (d.ShowDialog() == DialogResult.OK) target.Text = d.SelectedPath;
                }
            };
            content.Controls.Add(browse);

            // dstOf 只在 UI 线程调用；非法路径不抛异常，显示提示（迁移时再正式校验）
            Func<UserFolder, string> dstOf = delegate(UserFolder f)
            {
                try { return Path.Combine(target.Text.Trim(), f.Name); }
                catch { return "（目标路径不合法）"; }
            };
            ListView lv = new ListView();
            lv.Location = new Point(24, 130); lv.Width = 940; lv.Height = 280;
            lv.View = View.Details; lv.CheckBoxes = true; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Columns.Add("目录", 110);
            lv.Columns.Add("当前位置", 520);
            lv.Columns.Add("迁移后位置", 310);
            content.Controls.Add(lv);

            CheckBox moveFiles = new CheckBox();
            moveFiles.Text = "同时移动现有文件到新位置（推荐）";
            moveFiles.Checked = true; moveFiles.AutoSize = true;
            content.Controls.Add(moveFiles);

            MintProgressBar progress = new MintProgressBar();
            progress.Height = 22;
            progress.Minimum = 0; progress.Maximum = 100; progress.Value = 0;
            content.Controls.Add(progress);
            Label progressLabel = MakeLabel("迁移进度：未开始", 24, 0, 10, false);
            progressLabel.AutoSize = false; progressLabel.Height = 20;
            content.Controls.Add(progressLabel);
            TextBox verifyBox = new TextBox();
            verifyBox.Multiline = true; verifyBox.ReadOnly = true;
            verifyBox.ScrollBars = ScrollBars.Vertical;
            verifyBox.Text = "校验结果：迁移后显示文件数量、大小与哈希抽样结果。";
            content.Controls.Add(verifyBox);

            Button migrate = MakeButton("迁移所选目录", 0, 0);
            migrate.BackColor = Color.FromArgb(0, 120, 110); migrate.ForeColor = Color.White;
            Button refreshBtn = MakeButton("刷新当前位置", 0, 0);
            Button resumeBtn = MakeButton("继续未完成迁移", 0, 0);
            Button rollbackBtn = MakeButton("回滚上次迁移", 0, 0);
            content.Controls.Add(migrate); content.Controls.Add(refreshBtn);
            content.Controls.Add(resumeBtn);
            content.Controls.Add(rollbackBtn);

            // 随容器宽高重排：最小窗口不截断，校验框底部留边不被切
            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                targetWrap.Width = Math.Max(160, inner - BtnW - 12);
                browse.Location = new Point(24 + inner - BtnW, 86);
                int verifyH = ch >= 680 ? 110 : 64;
                // 固定占用：列表顶 130 + 勾选 28 + 按钮 40 + 进度 28 + 进度文 26 + 校验 + 底边 16
                int lvH = Math.Max(110, ch - 130 - 28 - 40 - 28 - 26 - verifyH - 16);
                lv.Location = new Point(24, 130);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[0].Width = 110;
                lv.Columns[1].Width = Math.Max(160, (inner - 110) * 55 / 100);
                lv.Columns[2].Width = Math.Max(120, inner - 110 - lv.Columns[1].Width);
                int y = 130 + lvH + 6;
                moveFiles.Location = new Point(24, y);
                y += 28;
                // 四按钮整组靠右，间距 12，右缘与列表对齐
                RightAlignButtons(24 + inner, y, migrate, refreshBtn, resumeBtn, rollbackBtn);
                y += 40;
                progress.Location = new Point(24, y); progress.Width = inner;
                y += 28;
                progressLabel.Location = new Point(24, y); progressLabel.Width = inner;
                y += 26;
                verifyBox.Location = new Point(24, y);
                verifyBox.Width = inner; verifyBox.Height = verifyH;
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();

            Action refresh = delegate
            {
                HashSet<string> wasChecked = new HashSet<string>();
                foreach (ListViewItem old in lv.Items)
                    if (old.Checked && old.Tag != null) wasChecked.Add(((UserFolder)old.Tag).Name);
                lv.BeginUpdate();
                lv.Items.Clear();
                foreach (UserFolder f in Folders)
                {
                    ListViewItem li = new ListViewItem(f.Name);
                    li.SubItems.Add(CurrentFolderPath(f));
                    li.SubItems.Add(dstOf(f));
                    li.Tag = f;
                    li.Checked = wasChecked.Contains(f.Name);
                    lv.Items.Add(li);
                }
                lv.EndUpdate();
            };
            // 输入目标路径只原地更新目标列，不整表重建、不重读
            // 当前路径注册表（逐键 refresh 会闪烁丢滚动位置）。
            target.TextChanged += delegate
            {
                foreach (ListViewItem li in lv.Items)
                {
                    UserFolder f = li.Tag as UserFolder;
                    if (f != null && li.SubItems.Count > 2)
                        li.SubItems[2].Text = dstOf(f);
                }
            };
            refreshBtn.Click += delegate { if (!applying) refresh(); };
            refresh();
            // 有未完成记录时页面直接提示并把目标框恢复为记录里的
            // 目标根目录，用户不用猜记录还在不在、目标填什么。
            try
            {
                List<string> pendingNames = new List<string>();
                string pendingRoot = null;
                foreach (string line in LoadMigrateStateLines())
                {
                    string[] pp = line.Split('|');
                    if (pp.Length >= 4 && pp[3] != "done")
                    {
                        pendingNames.Add(pp[0] + "（" + pp[3] + "）");
                        try { pendingRoot = Path.GetDirectoryName(pp[2]); } catch { }
                    }
                }
                if (pendingNames.Count > 0)
                {
                    if (!string.IsNullOrEmpty(pendingRoot)) target.Text = pendingRoot;
                    progressLabel.Text = "迁移进度：有未完成迁移 "
                        + string.Join("、", pendingNames.ToArray())
                        + "，点「继续未完成迁移」重试（链接目录自动跳过）。";
                    verifyBox.Text = "校验结果：检测到未完成迁移记录："
                        + string.Join("、", pendingNames.ToArray())
                        + "。点右下「继续未完成迁移」继续，目标已有内容合并保留、同名文件不覆盖。";
                }
            }
            catch (Exception ex) { Logger.Log("未完成迁移提示失败: " + ex.Message); }

            // 进行中禁用整页入口：迁移/刷新/自定义/继续/回滚/浏览/目标框/列表/勾选
            bool busy = false;
            Action<bool> setBusy = delegate(bool b)
            {
                busy = b;
                migrate.Enabled = !b; refreshBtn.Enabled = !b;
                resumeBtn.Enabled = !b; rollbackBtn.Enabled = !b; browse.Enabled = !b;
                target.Enabled = !b; targetWrap.Enabled = !b;
                lv.Enabled = !b; moveFiles.Enabled = !b;
            };

            migrate.Click += delegate
            {
                if (busy) return;
                List<UserFolder> sel = new List<UserFolder>();
                foreach (ListViewItem li in lv.Items) if (li.Checked) sel.Add((UserFolder)li.Tag);
                if (sel.Count == 0) { MessageBox.Show("先勾选要迁移的目录。", "WinTune"); return; }
                string root = target.Text.Trim();
                string err;
                if (!ValidTargetPath(root, out err))
                { MessageBox.Show("目标根目录不合法：" + err + "。", "WinTune"); return; }
                // 启动线程前算好全部 src/dst，工作线程不读 UI 控件
                Dictionary<string, string> srcMap = new Dictionary<string, string>();
                Dictionary<string, string> dstMap = new Dictionary<string, string>();
                foreach (UserFolder f in sel)
                {
                    srcMap[f.Name] = CurrentFolderPath(f);
                    dstMap[f.Name] = dstOf(f);
                    if (!ValidTargetPath(dstMap[f.Name], out err))
                    { MessageBox.Show(f.Name + " 目标路径不合法：" + dstMap[f.Name] + "（" + err + "）。", "WinTune"); return; }
                    string sFull = srcMap[f.Name].TrimEnd('\\');
                    string dFull = dstMap[f.Name].TrimEnd('\\');
                    if (sFull.Length > 0
                        && !string.Equals(sFull, dFull, StringComparison.OrdinalIgnoreCase)
                        && (dFull.StartsWith(sFull + "\\", StringComparison.OrdinalIgnoreCase)
                            || sFull.StartsWith(dFull + "\\", StringComparison.OrdinalIgnoreCase)))
                    { MessageBox.Show(f.Name + " 源与目标互相包含，不能迁移：\n" + sFull + "\n→ " + dFull, "WinTune"); return; }
                }
                bool doMove = moveFiles.Checked;
                // 预检（扫源目录大小/冲突/空间/写权限）可能很慢，放后台；
                // 全程占全局长任务锁，切页/关窗/其它长任务都被拦住。
                if (!TryBeginLongTask("用户目录迁移")) return;
                setBusy(true);
                progress.Value = 0;
                progressLabel.Text = "迁移进度：迁移前检查中…";
                verifyBox.Text = "校验结果：迁移前检查中…";
                Thread precheck = new Thread(delegate()
                {
                    string msg = "将迁移 " + sel.Count + " 个目录到 " + root + "：\n";
                    string fatal = null;
                    try
                    {
                        string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                        foreach (UserFolder f in sel) msg += "· " + f.Name + "：" + srcMap[f.Name] + " → " + dstMap[f.Name] + "\n";
                        if (string.Equals(Path.GetPathRoot(root), sysDrive, StringComparison.OrdinalIgnoreCase))
                            msg += "\n注意：目标仍在系统盘，不释放 C 盘空间。";
                        // ---- 迁移前检查：空间/权限/冲突/磁盘格式/OneDrive ----
                        long needBytes = 0;
                        foreach (UserFolder f in sel)
                        {
                            string srcC = srcMap[f.Name];
                            int fc = 0; long bc = 0;
                            if (doMove && !Directory.Exists(srcC))
                                msg += "\n警告：" + f.Name + " 源目录不存在（" + srcC + "），迁移时该目录将计失败且不切换指向。";
                            else if (doMove)
                            {
                                List<string> scanErrors = new List<string>();
                                List<string> scanLinks = new List<string>();
                                ScanPath(srcC, ref fc, ref bc, scanErrors, null, scanLinks);
                                if (scanLinks.Count > 0)
                                    msg += "\n提示：" + f.Name + " 有 " + scanLinks.Count
                                        + " 个链接目录/文件（junction/符号链接，如 My Music），迁移时跳过不跟随、不计失败，链接内容由目标目录自身处理。";
                                if (scanErrors.Count > 0)
                                    msg += "\n警告：" + f.Name + " 有 " + scanErrors.Count
                                        + " 处目录无法读取，空间估算可能偏低；迁移时将计失败且不切换指向。";
                            }
                            // 同盘移动不占新空间，不计入需求（否则同盘
                            // 迁移会被误报空间不足中止）
                            if (!string.Equals(Path.GetPathRoot(srcC),
                                Path.GetPathRoot(dstMap[f.Name]),
                                StringComparison.OrdinalIgnoreCase))
                                needBytes += bc;
                            if (Directory.Exists(srcC) && IsReparse(srcC))
                                msg += "\n警告：" + f.Name + " 当前位置是链接目录（junction），迁移将计失败且不切换指向，请先解除链接。";
                            string dstC = dstMap[f.Name];
                            try
                            {
                                if (Directory.Exists(dstC) && Directory.GetFileSystemEntries(dstC).Length > 0)
                                    msg += "\n冲突提示：" + f.Name + " 目标已存在且非空（" + dstC + "），目录合并保留原有内容；同名文件不覆盖，相同跳过、不同改名备份（.wintune-bak-时间戳）。";
                            }
                            catch (Exception ex)
                            {
                                msg += "\n警告：" + f.Name + " 目标目录无法读取（" + ex.Message + "），迁移时可能失败。";
                            }
                            string oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                            if ((!string.IsNullOrEmpty(oneDrive) && (srcC.StartsWith(oneDrive.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(srcC.TrimEnd('\\'), oneDrive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                                || srcC.IndexOf("\\OneDrive\\", StringComparison.OrdinalIgnoreCase) >= 0)
                                msg += "\nOneDrive 提示：" + f.Name + " 当前在 OneDrive 同步目录内，迁移后同步关系会变化，请先确认 OneDrive 设置。";
                        }
                        DriveInfo drive = new DriveInfo(Path.GetPathRoot(root));
                        if (!drive.IsReady)
                            fatal = "目标盘未就绪：" + Path.GetPathRoot(root);
                        else
                        {
                            msg += "\n目标盘可用空间 " + FormatBytes(drive.AvailableFreeSpace)
                                + "，预计需迁移 " + FormatBytes(needBytes) + "，文件系统 " + drive.DriveFormat + "。";
                            if (drive.AvailableFreeSpace < needBytes)
                                fatal = "目标盘空间不足：可用 " + FormatBytes(drive.AvailableFreeSpace)
                                    + "，需 " + FormatBytes(needBytes) + "。";
                            else if (string.Equals(drive.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase))
                                msg += "\n注意：目标盘是 FAT32，不支持单个大于 4GB 文件与权限设置，建议用 NTFS。";
                        }
                        // 目标目录创建/写探针移到用户确认之后（worker
                        // 开头），取消迁移不留新建空目录。
                    }
                    catch (Exception ex)
                    {
                        fatal = "迁移前检查失败：" + ex.Message;
                    }
                    if (fatal == null)
                        msg += "\n迁移前自动备份注册表原值，备份或状态保存失败将中止且不移动文件。有文件失败时不切换该目录指向，可稍后继续迁移。确定继续？";
                    string msg2 = msg, fatal2 = fatal;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (fatal2 != null)
                            {
                                progressLabel.Text = "迁移进度：迁移前检查未通过";
                                verifyBox.Text = "校验结果：" + fatal2;
                                setBusy(false); EndLongTask();
                                MessageBox.Show(fatal2, "WinTune");
                                return;
                            }
                            if (MessageBox.Show(msg2, "确认迁移", MessageBoxButtons.YesNo,
                                MessageBoxIcon.Question) != DialogResult.Yes)
                            {
                                progressLabel.Text = "迁移进度：已取消";
                                verifyBox.Text = "校验结果：已取消迁移，未移动文件。";
                                setBusy(false); EndLongTask();
                                return;
                            }
                            progress.Value = 0;
                            progressLabel.Text = "迁移进度：备份注册表与保存状态中…";
                            verifyBox.Text = "校验结果：迁移中…";
                            Thread worker = new Thread(delegate()
                            {
                                int ok = 0, fail = 0;
                                List<string> report = new List<string>();
                                List<string> errorList = new List<string>();
                                string backupFile = null;
                                try
                                {
                                    Directory.CreateDirectory(root);
                                    string probe = Path.Combine(root,
                                        ".wintune-write-test-" + Guid.NewGuid().ToString("N"));
                                    File.WriteAllText(probe, "ok"); File.Delete(probe);
                                    // 备份/状态先落盘，任一失败中止，未移动任何文件
                                    List<TuneItem> fake = new List<TuneItem>();
                                    foreach (UserFolder f in sel)
                                    {
                                        TuneItem t = new TuneItem();
                                        t.Id = "migrate_" + f.RegName; t.Name = "迁移" + f.Name;
                                        t.Entries.Add(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", f.Guid, "STRING", null, null));
                                        t.Entries.Add(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", f.RegName, "STRING", null, null));
                                        t.Entries.Add(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", f.Guid, "STRING", null, null));
                                        t.Entries.Add(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", f.RegName, "STRING", null, null));
                                        fake.Add(t);
                                    }
                                    backupFile = Backup.NewBackupFile("migrate");
                                    Backup.Save(Backup.Capture(fake), backupFile, "目录迁移前备份");
                                    List<string> stateLines = new List<string>();
                                    // 合并旧记录：本次未选目录的旧迁移
                                    // 记录保留，不覆盖丢失回滚/继续机会。
                                    try
                                    {
                                        foreach (string oldLine in LoadMigrateStateLines())
                                            {
                                                string[] pp = oldLine.Split('|');
                                                bool inSel = false;
                                                foreach (UserFolder f2 in sel)
                                                    if (pp.Length > 0 && pp[0] == f2.Name) inSel = true;
                                                if (!inSel && oldLine.Trim().Length > 0)
                                                    stateLines.Add(oldLine);
                                            }
                                    }
                                    catch { }
                                    foreach (UserFolder f in sel)
                                        stateLines.Add(f.Name + "|" + srcMap[f.Name] + "|" + dstMap[f.Name] + "|pending");
                                    if (!SaveMigrateState(stateLines))
                                        throw new Exception("保存迁移状态失败，已中止（未移动任何文件）");

                                    long totalBytes = 0; int totalFiles = 0;
                                    Dictionary<string, List<string>> plan = new Dictionary<string, List<string>>();
                                    Dictionary<string, List<string>> planLinks = new Dictionary<string, List<string>>();
                                    Dictionary<string, string> planError = new Dictionary<string, string>();
                                    foreach (UserFolder f in sel)
                                    {
                                        List<string> files = new List<string>();
                                        string src0 = srcMap[f.Name];
                                        bool samePath = string.Equals(src0.TrimEnd('\\'),
                                            dstMap[f.Name].TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                                        if (doMove && !samePath)
                                        {
                                            if (!Directory.Exists(src0))
                                            {
                                                planError[f.Name] = "源目录不存在：" + src0;
                                                errorList.Add(f.Name + "：源目录不存在 " + src0);
                                            }
                                            else
                                            {
                                                List<string> enumErrors = new List<string>();
                                                List<string> enumLinks = new List<string>();
                                                files = EnumerateFilesRecursive(src0, enumErrors, null, enumLinks);
                                                planLinks[f.Name] = enumLinks;
                                                foreach (string fp in files)
                                                {
                                                    totalFiles++;
                                                    try { totalBytes += new FileInfo(fp).Length; } catch { }
                                                }
                                                if (enumErrors.Count > 0)
                                                {
                                                    // 枚举不完整不能当空目录成功并切换指向
                                                    planError[f.Name] = enumErrors.Count + " 处目录无法读取";
                                                    foreach (string e in enumErrors)
                                                        errorList.Add(f.Name + "：" + e);
                                                }
                                            }
                                        }
                                        plan[f.Name] = files;
                                    }
                                    long doneBytes = 0; int doneFiles = 0;
                                    DateTime lastProgress = DateTime.MinValue;
                                    Action<string> showProgress = delegate(string current)
                                    {
                                        // done 只在文件成功后累加（MoveTree 回调语义），
                                        // 进度只算成功，失败文件不充进度
                                        int pct = totalBytes > 0 ? (int)(doneBytes * 100 / totalBytes)
                                            : (totalFiles > 0 ? doneFiles * 100 / totalFiles : 0);
                                        if (pct > 100) pct = 100;
                                        if (pct < 100 && (DateTime.Now - lastProgress).TotalMilliseconds < 100)
                                            return;
                                        lastProgress = DateTime.Now;
                                        int p2 = pct, df = doneFiles; long db = doneBytes;
                                        try
                                        {
                                            BeginInvoke((MethodInvoker)delegate
                                            {
                                                if (p2 > progress.Value) progress.Value = p2;
                                                progressLabel.Text = "迁移进度：" + p2 + "%（成功 " + df + "/" + totalFiles
                                                    + " 个文件，" + FormatBytes(db) + "/" + FormatBytes(totalBytes) + "）当前：" + current;
                                            });
                                        }
                                        catch { }
                                    };
                                    showProgress("准备中");
                                    bool abortRest = false;
                                    int processedDirs = 0;
                                    foreach (UserFolder f in sel)
                                    {
                                        if (abortRest) break;
                                        processedDirs++;
                                        string src = srcMap[f.Name];
                                        string dst = dstMap[f.Name];
                                        try
                                        {
                                            MoveResult mr = new MoveResult();
                                            int hashSampleFail = 0;
                                            if (planError.ContainsKey(f.Name))
                                                throw new Exception("未移动、未切换指向：" + planError[f.Name]);
                                            bool samePath = string.Equals(src.TrimEnd('\\'),
                                                dst.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                                            if (doMove && !samePath)
                                            {
                                                List<string> files = plan[f.Name];
                                                Dictionary<string, string> hashes = new Dictionary<string, string>();
                                                int step = files.Count > 20 ? files.Count / 20 : 1;
                                                for (int i = 0; i < files.Count; i += step)
                                                {
                                                    try { hashes[files[i]] = Sha256File(files[i]); }
                                                    catch { hashSampleFail++; }
                                                    if (hashes.Count >= 20) break;
                                                }
                                                mr = MoveTree(src, dst, files, hashes, errorList,
                                                    delegate(string fp, long size)
                                                    {
                                                        doneFiles++; doneBytes += size;
                                                        showProgress(fp);
                                                    },
                                                    planLinks.ContainsKey(f.Name) ? planLinks[f.Name] : null);
                                            }
                                            else EnsureRealDirectory(dst, mr);
                                            string line;
                                            if (mr.Failed > 0)
                                            {
                                                fail++;
                                                line = f.Name + "：迁移 " + mr.Moved + " 个文件，" + FormatBytes(mr.MovedBytes)
                                                    + "，失败 " + mr.Failed + " 个，哈希抽样 " + mr.HashOk + "/" + mr.HashChecked
                                                    + " 通过，同名备份 " + mr.Backups + " 个。未切换指向（仍指向原位置），处理占用后点「继续未完成迁移」。";
                                            }
                                            else
                                            {
                                                bool apiOk = SyncKnownFolder(f, dst);
                                                Logger.Log("更新已知文件夹位置 " + f.Name + (apiOk ? "（Known Folder API 成功）" : "（API 失败，已回退注册表）"));
                                                ok++;
                                                line = f.Name + "：迁移 " + mr.Moved + " 个文件，" + FormatBytes(mr.MovedBytes)
                                                    + "，失败 0 个，哈希抽样 " + mr.HashOk + "/" + mr.HashChecked
                                                    + " 通过，同名备份 " + mr.Backups + " 个，校验通过，已切换指向。";
                                            }
                                            if (mr.SkippedLinks > 0)
                                                line += "（跳过链接目录/文件 " + mr.SkippedLinks + " 个，未跟随、不计失败）";
                                            if (mr.SkippedExisting > 0)
                                                line += "（目标已有同名文件跳过不覆盖 " + mr.SkippedExisting + " 个）";
                                            if (hashSampleFail > 0)
                                                line += "（另有 " + hashSampleFail + " 个抽样源文件读不了，未做哈希校验）";
                                            report.Add(line);
                                            Logger.Log("迁移目录 " + f.Name + " " + src + " -> " + dst + "；" + line);
                                            for (int si = 0; si < stateLines.Count; si++)
                                                if (stateLines[si].StartsWith(f.Name + "|"))
                                                    stateLines[si] = f.Name + "|" + src + "|" + dst + "|" + (mr.Failed > 0 ? "partial" : "done");
                                            if (!SaveMigrateState(stateLines))
                                            {
                                                // 状态落不了盘：后续目录中止，避免无记录地继续移
                                                if (mr.Failed == 0) { ok--; fail++; }
                                                errorList.Add(f.Name + "：保存迁移状态失败，已中止其余目录（本目录结果见上，状态文件可能仍是旧记录）");
                                                report.Add(f.Name + "：状态保存失败，已中止其余目录。");
                                                abortRest = true;
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            fail++;
                                            report.Add(f.Name + "：迁移失败 " + ex.Message + "。");
                                            errorList.Add(f.Name + "：" + ex.Message);
                                            for (int si = 0; si < stateLines.Count; si++)
                                                if (stateLines[si].StartsWith(f.Name + "|"))
                                                    stateLines[si] = f.Name + "|" + src + "|" + dst + "|failed";
                                            if (!SaveMigrateState(stateLines))
                                            {
                                                errorList.Add(f.Name + "：保存迁移状态失败，已中止其余目录");
                                                abortRest = true;
                                            }
                                            Logger.Log("迁移失败 " + f.Name + " : " + ex.Message);
                                        }
                                    }
                                if (abortRest && processedDirs < sel.Count)
                                {
                                    int unprocessed = sel.Count - processedDirs;
                                    fail += unprocessed;
                                    report.Add("未处理 " + unprocessed
                                        + " 个目录（状态保存失败中止，其记录仍为 pending，可点「继续未完成迁移」）。");
                                }
                                }
                                catch (Exception ex)
                                {
                                    // 备份/状态等前置失败：整批中止
                                    fail = sel.Count - ok;
                                    report.Add("迁移已中止：" + ex.Message);
                                    errorList.Add(ex.Message);
                                    Logger.Log("迁移中止: " + ex.Message);
                                }
                                finally
                                {
                                    string reportText = string.Join("\r\n", report.ToArray());
                                    if (errorList.Count > 0)
                                        reportText += "\r\n错误清单（" + errorList.Count + " 条）：\r\n" + string.Join("\r\n", errorList.ToArray());
                                    Logger.Log("迁移校验结果：\r\n" + reportText);
                                    int ok2 = ok, fail2 = fail;
                                    string backup2 = backupFile;
                                    try
                                    {
                                        BeginInvoke((MethodInvoker)delegate
                                        {
                                            try
                                            {
                                                if (fail2 == 0) progress.Value = 100;
                                                progressLabel.Text = "迁移进度：处理完成（成功 " + ok2 + " 个目录，失败/未完成 " + fail2 + " 个）";
                                                verifyBox.Text = "校验结果：\r\n" + reportText;
                                                refresh();
                                            }
                                            finally { setBusy(false); EndLongTask(); }
                                            string note = fail2 > 0
                                                ? "\n\n有失败/未完成目录，未切换其已知文件夹指向的源文件保留在原位置；关闭占用程序后点「继续未完成迁移」重试。"
                                                : "";
                                            MessageBox.Show("迁移完成：成功 " + ok2 + " 个目录，失败/未完成 " + fail2 + " 个。" + note
                                                + "\n\n校验结果：\n" + reportText
                                                + "\n\n备份：" + (backup2 ?? "（未生成，迁移在备份阶段已中止）")
                                                + "\n注销或重启资源管理器后完全生效。", "结果");
                                            if (ok2 > 0) MarkRestartPending("已知文件夹指向重启后完全生效。");
                                        });
                                    }
                                    catch (Exception ex) { Logger.Log("迁移完成回调失败: " + ex.Message); EndLongTaskFromWorker(); }
                                }
                            });
                            worker.IsBackground = true;
                            worker.Start();
                        });
                    }
                    catch (Exception ex) { Logger.Log("迁移预检回调失败: " + ex.Message); EndLongTaskFromWorker(); }
                });
                precheck.IsBackground = true;
                precheck.Start();
            };


            // 继续 / 回滚共用：后台线程移动 + 同步注册表 + 成功清状态文件 + 按实际失败数报告
            Action<bool> runStateOp = delegate(bool rollback)
            {
                Logger.Log("点击" + (rollback ? "回滚上次迁移" : "继续未完成迁移"));
                if (busy)
                {
                    MessageBox.Show("迁移任务进行中，请等它完成后再操作。", "WinTune");
                    return;
                }
                // 主文件+LocalAppData 镜像合并读：exe 换目录后旧记录仍可继续
                string[] lines = LoadMigrateStateLines();
                List<string[]> entries = new List<string[]>();
                List<string> keepLines = new List<string>();
                int skipped = 0, malformed = 0;
                string listMsg = "";
                foreach (string line in lines)
                {
                    string[] parts = line.Split('|');
                    UserFolder f = null;
                    if (parts.Length >= 4)
                        foreach (UserFolder uf in Folders) if (uf.Name == parts[0]) f = uf;
                    if (f == null) { keepLines.Add(line); malformed++; continue; }
                    // 状态文件路径逐条校验：被改坏/指向系统目录/源目标
                    // 互相包含的记录不执行移动，保留记录人工核对。
                    string verr1, verr2;
                    string sTrim = parts[1].TrimEnd('\\'), dTrim = parts[2].TrimEnd('\\');
                    if (!ValidTargetPath(parts[1], out verr1)
                        || !ValidTargetPath(parts[2], out verr2)
                        || (!string.Equals(sTrim, dTrim, StringComparison.OrdinalIgnoreCase)
                            && (dTrim.StartsWith(sTrim + "\\", StringComparison.OrdinalIgnoreCase)
                                || sTrim.StartsWith(dTrim + "\\", StringComparison.OrdinalIgnoreCase))))
                    { keepLines.Add(line); malformed++; continue; }
                    bool process = rollback
                        ? (parts[3] == "done" || parts[3] == "partial" || parts[3] == "failed")
                        : (parts[3] != "done");
                    if (!process)
                    {
                        skipped++;
                        keepLines.Add(line); // 未处理记录一律保留（回滚不删待继续项）
                        continue;
                    }
                    entries.Add(new string[] { parts[0], parts[1], parts[2], parts[3] });
                    listMsg += "· " + parts[0] + "：" + (rollback ? parts[2] + " → " + parts[1]
                        : parts[1] + " → " + parts[2]) + "\n";
                }
                bool reconstructed = false;
                if (entries.Count == 0 && !rollback)
                {
                    // 记录丢失/均已完成时按当前勾选重建：勾选目录的
                    // 当前位置与目标框算出的迁移后位置不一致即待迁移
                    // （已迁到目标的自动跳过）。如文档仍在 C 盘、目标
                    // E:\\User，勾选文档点继续即可，不依赖记录文件。
                    foreach (ListViewItem li in lv.Items)
                    {
                        if (!li.Checked || li.Tag == null) continue;
                        UserFolder f = (UserFolder)li.Tag;
                        string src = CurrentFolderPath(f);
                        string dst = dstOf(f);
                        string verr;
                        if (!ValidTargetPath(dst, out verr)) continue;
                        if (string.Equals(src.TrimEnd('\\'), dst.TrimEnd('\\'),
                                StringComparison.OrdinalIgnoreCase)) continue;
                        string sT = src.TrimEnd('\\'), dT = dst.TrimEnd('\\');
                        if (dT.StartsWith(sT + "\\", StringComparison.OrdinalIgnoreCase)
                            || sT.StartsWith(dT + "\\", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (Directory.Exists(src) && IsReparse(src)) continue;
                        entries.Add(new string[] { f.Name, src, dst, "pending" });
                        listMsg += "· " + f.Name + "：" + src + " → " + dst + "\n";
                    }
                    if (entries.Count > 0)
                    {
                        reconstructed = true;
                        List<string> rebuilt = new List<string>(keepLines);
                        foreach (string[] e in entries)
                            rebuilt.Add(e[0] + "|" + e[1] + "|" + e[2] + "|pending");
                        lines = rebuilt.ToArray();
                        Logger.Log("无未完成记录，按勾选重建继续迁移 " + entries.Count + " 个目录");
                    }
                }
                if (entries.Count == 0)
                {
                    Logger.Log((rollback ? "回滚" : "继续迁移") + "无可处理目录，记录 "
                        + lines.Length + " 条");
                    MessageBox.Show(rollback
                        ? "没有可回滚的已迁移目录（未迁移的记录不回滚）。"
                        : "没有需要继续的目录。\n\n若某目录还没迁过去：先勾选它、确认上方目标根目录正确，再点「继续未完成迁移」；或直接点「迁移所选目录」。", "WinTune");
                    return;
                }
                string confirm = (rollback
                    ? "把下列目录移回原路径并恢复位置设置？原路径已有目录合并、同名文件相同跳过不同改名备份不覆盖。\n"
                    : (reconstructed ? "未找到未完成记录，按当前勾选继续迁移下列目录？"
                        : "继续迁移下列目录？")
                        + "目标已有目录合并、同名文件相同跳过不同改名备份不覆盖，链接目录（junction，如 My Music）自动跳过，有失败文件时不切换指向。\n") + listMsg;
                if (MessageBox.Show(confirm, rollback ? "确认回滚" : "确认继续迁移",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    Logger.Log((rollback ? "回滚" : "继续迁移") + "用户取消确认");
                    progressLabel.Text = (rollback ? "回滚" : "继续迁移") + "：已取消，未移动文件";
                    return;
                }

                if (!TryBeginLongTask(rollback ? "迁移回滚" : "继续迁移")) return;
                setBusy(true);
                progress.Value = 0;
                progressLabel.Text = rollback ? "回滚中…" : "继续迁移中…";
                Thread worker = new Thread(delegate()
                {
                    int ok = 0, fail = 0, movedFiles = 0, failedFiles = 0, backups = 0;
                    List<string> report = new List<string>();
                    List<string> errors = new List<string>();
                    List<string> remain = new List<string>(keepLines);
                    bool cleared = false;
                    try
                    {
                    // 状态文件先验证可写（原样回写）：写不进去就中止，
                    // 不在无记录保障下移动文件。
                    if (!SaveMigrateState(new List<string>(lines)))
                        throw new Exception("迁移状态文件不可写，已中止（未移动任何文件）");
                    foreach (string[] e in entries)
                    {
                        UserFolder f = null;
                        foreach (UserFolder uf in Folders) if (uf.Name == e[0]) f = uf;
                        string from = rollback ? e[2] : e[1];
                        string to = rollback ? e[1] : e[2];
                        try
                        {
                            MoveResult mr = new MoveResult();
                            if (rollback && e[3] == "failed" && !Directory.Exists(from))
                            {
                                // 失败记录且目标目录不存在：文件未移走，
                                // 只把指向同步回原路径即可回滚。
                                EnsureRealDirectory(to, mr);
                            }
                            else if (!string.Equals(from.TrimEnd('\\'), to.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            {
                                // 源不存在由 MoveTree 计失败，不建空目录冒充成功；
                                // 逐文件回推进度，大目录继续时不像没反应。
                                string dirName = e[0];
                                int movedSoFar = 0;
                                DateTime lastUi = DateTime.MinValue;
                                mr = MoveTree(from, to, null, null, errors,
                                    delegate(string fp, long size)
                                    {
                                        movedSoFar++;
                                        if ((DateTime.Now - lastUi).TotalMilliseconds < 150) return;
                                        lastUi = DateTime.Now;
                                        int n = movedSoFar;
                                        try
                                        {
                                            BeginInvoke((MethodInvoker)delegate
                                            {
                                                progressLabel.Text = (rollback ? "回滚" : "继续迁移")
                                                    + "中：" + dirName + " 已移动 " + n + " 个文件，当前 " + fp;
                                            });
                                        }
                                        catch { }
                                    });
                            }
                            else EnsureRealDirectory(to, mr);
                            movedFiles += mr.Moved; failedFiles += mr.Failed; backups += mr.Backups;
                            string linkNote = (mr.SkippedLinks > 0
                                ? "（跳过链接目录/文件 " + mr.SkippedLinks + " 个，未跟随、不计失败）" : "")
                                + (mr.SkippedExisting > 0
                                ? "（目标已有同名文件跳过不覆盖 " + mr.SkippedExisting + " 个）" : "");
                            if (mr.Failed > 0)
                            {
                                fail++;
                                report.Add(e[0] + "：移动 " + mr.Moved + " 个，失败 " + mr.Failed
                                    + " 个，未切换指向。" + linkNote);
                                remain.Add(e[0] + "|" + e[1] + "|" + e[2] + "|partial");
                            }
                            else
                            {
                                bool apiOk = SyncKnownFolder(f, to);
                                Logger.Log((rollback ? "迁移回滚" : "继续迁移") + "完成 " + e[0]
                                    + " -> " + to + (apiOk ? "（API 成功）" : "（API 失败，已回退注册表）"));
                                ok++;
                                report.Add(e[0] + "：移动 " + mr.Moved + " 个文件，失败 0 个，同名备份 "
                                    + mr.Backups + " 个，已同步指向。" + linkNote);
                                if (!rollback)
                                    remain.Add(e[0] + "|" + e[1] + "|" + e[2] + "|done"); // 失败时保留供回滚
                            }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            report.Add(e[0] + "：失败 " + ex.Message + "，未切换指向。");
                            errors.Add(e[0] + "：" + ex.Message);
                            remain.Add(e[0] + "|" + e[1] + "|" + e[2] + "|partial");
                            Logger.Log((rollback ? "回滚" : "继续迁移") + "失败 " + e[0] + " : " + ex.Message);
                        }
                    }
                    // 状态文件逐条保留：回滚成功只移除已回滚项，
                    // 继续成功保留 done 供回滚，未处理项保留；
                    // 仅当无任何记录剩余时才删文件。
                    try
                    {
                        if (fail == 0 && malformed == 0 && remain.Count == 0)
                        {
                            DeleteMigrateState();
                            cleared = true;
                        }
                        else if (!SaveMigrateState(remain))
                        {
                            fail++;
                            errors.Add("保存迁移状态失败：状态文件仍是旧记录，请勿删除，处理后重试");
                        }
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        errors.Add("状态文件处理失败：" + ex.Message);
                    }
                    }
                    catch (Exception ex)
                    {
                        fail = entries.Count - ok;
                        report.Add((rollback ? "回滚" : "继续迁移") + "已中止：" + ex.Message);
                        errors.Add(ex.Message);
                        Logger.Log((rollback ? "回滚" : "继续迁移") + "中止: " + ex.Message);
                    }
                    finally
                    {
                    string reportText = string.Join("\r\n", report.ToArray());
                    if (malformed > 0)
                        reportText += "\r\n另有 " + malformed + " 条异常迁移记录已保留在状态文件中，未处理。";
                    if (errors.Count > 0)
                        reportText += "\r\n错误清单（" + errors.Count + " 条）：\r\n"
                            + string.Join("\r\n", errors.ToArray());
                    Logger.Log((rollback ? "迁移回滚" : "继续迁移") + "结果：成功 " + ok
                        + "，失败 " + fail + "\r\n" + reportText);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                if (fail == 0) progress.Value = 100;
                                progressLabel.Text = (rollback ? "回滚" : "继续迁移")
                                    + "完成：成功 " + ok + " 个目录，失败 " + fail + " 个";
                                verifyBox.Text = "校验结果：\r\n" + reportText;
                                refresh();
                            }
                            finally { setBusy(false); EndLongTask(); }
                            MessageBox.Show((rollback ? "回滚" : "继续迁移") + "完成：成功 " + ok
                                + " 个目录，失败 " + fail + " 个；移动文件 " + movedFiles
                                + " 个，失败文件 " + failedFiles + " 个，同名备份 " + backups + " 个"
                                + (skipped > 0 ? "，跳过 " + skipped + " 个" : "")
                                + (cleared ? "。迁移记录已清除。" : "。")
                                + (fail > 0 ? "\n失败目录未切换指向，处理占用后可重试。" : "")
                                + "\n\n" + reportText
                                + "\n注销或重启资源管理器后完全生效。", "WinTune");
                            if (ok > 0) MarkRestartPending("已知文件夹指向重启后完全生效。");
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.Log("迁移状态操作完成回调失败: " + ex.Message);
                        try { BeginInvoke((MethodInvoker)delegate { setBusy(false); }); } catch { }
                        EndLongTaskFromWorker();
                    }
                    }
                });
                worker.IsBackground = true;
                worker.Start();
            };
            resumeBtn.Click += delegate { runStateOp(false); };
            rollbackBtn.Click += delegate { runStateOp(true); };
        }

        // ---------- 系统修复 SFC / DISM ----------
        // ---------- 磁盘优化（磁盘信息 + 入口，勾选项走项目页列表） ----------
        // 盘符 -> [SSD/HDD 类型, 物理磁盘名]，经存储 WMI 把分区映射到物理盘。
        static Dictionary<string, string[]> DiskMediaMap()
        {
            Dictionary<string, string[]> map = new Dictionary<string, string[]>();
            try
            {
                ManagementScope scope = new ManagementScope(@"root\Microsoft\Windows\Storage");
                Dictionary<string, string[]> disks = new Dictionary<string, string[]>();
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT DeviceId, MediaType, FriendlyName, BusType FROM MSFT_PhysicalDisk")))
                {
                    foreach (ManagementObject mo in searcher.Get()) using (mo)
                    {
                        string id = Convert.ToString(mo["DeviceId"]);
                        int media = 0, bus = 0;
                        try { media = Convert.ToInt32(mo["MediaType"]); } catch { }
                        try { bus = Convert.ToInt32(mo["BusType"]); } catch { }
                        string type = media == 4 ? "SSD（固态）" : (media == 3 ? "HDD（机械）"
                            : (media == 5 ? "SCM" : "未知"));
                        string name = Convert.ToString(mo["FriendlyName"]);
                        if (bus == 17) name += "（NVMe）";
                        else if (bus == 11) name += "（SATA）";
                        else if (bus == 7) name += "（USB）";
                        disks[id] = new string[] { type, name };
                    }
                }
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT DriveLetter, DiskNumber FROM MSFT_Partition")))
                {
                    foreach (ManagementObject mo in searcher.Get()) using (mo)
                    {
                        string letter = Convert.ToString(mo["DriveLetter"]).Trim();
                        string diskNumber = Convert.ToString(mo["DiskNumber"]);
                        string[] info;
                        if (letter.Length == 1 && disks.TryGetValue(diskNumber, out info))
                            map[letter.ToUpperInvariant()] = info;
                    }
                }
            }
            catch (Exception ex) { Logger.Log("磁盘类型读取失败: " + ex.Message); }
            return map;
        }

        static List<string[]> CollectDiskRows()
        {
            Dictionary<string, string[]> media = DiskMediaMap();
            List<string[]> rows = new List<string[]>();
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    string letter = di.Name.TrimEnd('\\', ':').ToUpperInvariant();
                    if (!di.IsReady)
                    {
                        if (di.DriveType == DriveType.Fixed)
                            rows.Add(new string[] { letter + ":", "", "未就绪", "-", "-", "-", "-", "" });
                        continue;
                    }
                    string label = "";
                    try { label = di.VolumeLabel; } catch { }
                    string[] info;
                    string type = media.TryGetValue(letter, out info) ? info[0]
                        : (di.DriveType == DriveType.Removable ? "移动盘" : "未知");
                    string physical = media.TryGetValue(letter, out info) ? info[1] : "";
                    long total = di.TotalSize, free = di.AvailableFreeSpace;
                    string used = total > 0
                        ? ((total - free) * 100.0 / total).ToString("0") + "%" : "-";
                    rows.Add(new string[] {
                        letter + ":", label, type, di.DriveFormat,
                        FormatBytes(total), FormatBytes(free), used, physical });
                }
                catch { }
            }
            rows.Sort(delegate(string[] a, string[] b) { return string.Compare(a[0], b[0]); });
            return rows;
        }

        bool LaunchDiskTool(string file, string args, string name)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo(file, args);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Logger.Log("磁盘优化入口 " + name + " " + file + " " + args);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log("磁盘优化入口启动失败 " + name + ": " + ex.Message);
                MessageBox.Show(name + " 启动失败：" + ex.Message, "WinTune");
                return false;
            }
        }


        // ---------- BitLocker 解锁 ----------
        void ShowBitLockerUnlockDialog()
        {
            using (Form f = new Form())
            {
                f.Text = "BitLocker 解锁";
                f.Width = 760; f.Height = 520;
                f.MinimumSize = new Size(640, 440);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                Label title = MakeLabel("BitLocker 解锁", 24, 16, 16, true);
                f.Controls.Add(title);
                Label desc = MakeLabel("选择已加密且锁定的磁盘，输入 BitLocker 密码或 48 位恢复密钥解锁。密码只传给系统解锁命令，不保存、不写日志。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 40;
                f.Controls.Add(desc);
                ListView lv = new ListView();
                lv.Location = new Point(24, 92);
                lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true;
                lv.Columns.Add("盘符", 80);
                lv.Columns.Add("加密状态", 180);
                lv.Columns.Add("锁定状态", 140);
                lv.Columns.Add("保护状态", 180);
                f.Controls.Add(lv);
                Label pwdLabel = MakeLabel("密码 / 恢复密钥：", 24, 0, 10, false);
                f.Controls.Add(pwdLabel);
                TextBox pwd = new TextBox();
                pwd.UseSystemPasswordChar = true;
                pwd.Font = SharedFont(10f, false);
                f.Controls.Add(pwd);
                CheckBox showPwd = new CheckBox();
                showPwd.Text = "显示";
                showPwd.AutoSize = true;
                showPwd.CheckedChanged += delegate { pwd.UseSystemPasswordChar = !showPwd.Checked; };
                f.Controls.Add(showPwd);
                Label status = MakeLabel("读取加密状态中…", 24, 0, 10, false);
                status.AutoSize = false; status.Height = 22;
                f.Controls.Add(status);
                Button viewKey = MakeButton("查看恢复密钥", 0, 0);
                Button unlock = MakeButton("解锁所选磁盘", 0, 0);
                unlock.BackColor = Color.FromArgb(0, 120, 110); unlock.ForeColor = Color.White;
                Button refreshBtn = MakeButton("刷新", 0, 0);
                Button close = MakeButton("关闭", 0, 0);
                close.DialogResult = DialogResult.Cancel;
                f.Controls.Add(viewKey); f.Controls.Add(unlock); f.Controls.Add(refreshBtn); f.Controls.Add(close);
                f.CancelButton = close;
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner;
                    int btnY = ch - 16 - BtnH;
                    int statusY = btnY - 30;
                    int pwdY = statusY - 40;
                    lv.Width = inner;
                    lv.Height = Math.Max(120, pwdY - 12 - 92);
                    lv.Columns[3].Width = Math.Max(120, inner - 80 - 180 - 140);
                    pwdLabel.Location = new Point(24, pwdY + 4);
                    pwd.Location = new Point(160, pwdY);
                    pwd.Width = Math.Max(160, inner - 136 - 70);
                    pwd.Height = 28;
                    showPwd.Location = new Point(24 + inner - 60, pwdY + 4);
                    status.Location = new Point(24, statusY);
                    status.Width = inner;
                    RightAlignButtons(24 + inner, btnY, viewKey, unlock, refreshBtn, close);
                };
                f.Resize += delegate { layout(); };
                bool busy = false;
                GuardDialogClose(f, delegate { return busy; },
                    delegate { status.Text = "任务进行中，完成后才能关闭此窗口…"; });
                Action doLoad = null;
                doLoad = delegate
                {
                    if (busy) return;
                    busy = true; unlock.Enabled = false; refreshBtn.Enabled = false; viewKey.Enabled = false;
                    status.Text = "读取加密状态中…";
                    Thread th = new Thread(delegate()
                    {
                        List<string[]> rows = new List<string[]>();
                        string err = null;
                        try
                        {
                            string outText;
                            int code = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                                + "$ErrorActionPreference='Stop'; Get-BitLockerVolume | ForEach-Object { $_.MountPoint + '|' + $_.VolumeStatus + '|' + $_.LockStatus + '|' + $_.ProtectionStatus }\"",
                                out outText, 120);
                            if (code != 0) err = "读取失败，退出码 " + code + "（家庭版无 BitLocker 管理功能时也会这样）";
                            else
                                foreach (string line in (outText ?? "").Replace("\r\n", "\n").Split('\n'))
                                {
                                    string[] parts = line.Trim().Split('|');
                                    if (parts.Length == 4 && parts[0].Length >= 2) rows.Add(parts);
                                }
                        }
                        catch (Exception ex) { err = ex.Message; }
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                lv.BeginUpdate(); lv.Items.Clear();
                                foreach (string[] r in rows)
                                {
                                    ListViewItem li = new ListViewItem(r[0]);
                                    li.SubItems.Add(r[1]); li.SubItems.Add(r[2]); li.SubItems.Add(r[3]);
                                    li.Tag = r[0];
                                    if (r[2].IndexOf("Locked", StringComparison.OrdinalIgnoreCase) >= 0
                                        && r[2].IndexOf("Unlocked", StringComparison.OrdinalIgnoreCase) < 0)
                                        li.Font = SharedFont(9.5f, true);
                                    lv.Items.Add(li);
                                }
                                lv.EndUpdate();
                                status.Text = err != null ? err
                                    : rows.Count == 0 ? "没有找到 BitLocker 卷。"
                                    : "共 " + rows.Count + " 个卷，选中锁定磁盘后输入密码解锁。";
                                busy = false; unlock.Enabled = true; refreshBtn.Enabled = true; viewKey.Enabled = true;
                            });
                        }
                        catch { }
                    });
                    th.IsBackground = true; th.Start();
                };
                refreshBtn.Click += delegate { doLoad(); };

                viewKey.Click += delegate
                {
                    if (busy) return;
                    if (lv.SelectedItems.Count == 0) { status.Text = "先选中要查看恢复密钥的磁盘。"; return; }
                    string mount = Convert.ToString(lv.SelectedItems[0].Tag);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(mount, @"^[A-Za-z]:$"))
                    { status.Text = "盘符不合法：" + mount; return; }
                    if (MessageBox.Show(f, "恢复密钥是 48 位数字，谁拿到都能解锁 " + mount
                        + "。\n确认周围没人看屏幕再显示？", "查看恢复密钥",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    busy = true; unlock.Enabled = false; refreshBtn.Enabled = false; viewKey.Enabled = false;
                    status.Text = "读取 " + mount + " 恢复密钥中…";
                    Thread th = new Thread(delegate()
                    {
                        string outText = ""; int code = -1;
                        try { code = Runner.Run("\"%SystemRoot%\\System32\\manage-bde.exe\" -protectors -get " + mount, out outText, 120); }
                        catch (Exception ex) { outText = ex.Message; }
                        // 只提取 48 位恢复密钥，不把完整输出写日志
                        System.Text.RegularExpressions.MatchCollection ms =
                            System.Text.RegularExpressions.Regex.Matches(outText ?? "",
                                @"\b\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}\b");
                        List<string> keys = new List<string>();
                        foreach (System.Text.RegularExpressions.Match m in ms)
                            if (!keys.Contains(m.Value)) keys.Add(m.Value);
                        Logger.Log("查看 BitLocker 恢复密钥 " + mount + "，找到 " + keys.Count + " 个");
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                busy = false; unlock.Enabled = true; refreshBtn.Enabled = true; viewKey.Enabled = true;
                                if (keys.Count == 0)
                                {
                                    status.Text = code != 0
                                        ? mount + " 读取恢复密钥失败（退出码 " + code + "），未确认有无恢复密钥。"
                                        : mount + " 没有可查看的恢复密钥（未设数字密码保护器，或磁盘已锁定需先解锁）。";
                                    MessageBox.Show(f, mount + " 没有可查看的恢复密钥。\n"
                                        + "可能未设置恢复密钥保护器，或磁盘处于锁定状态需先解锁。\n"
                                        + "BitLocker 密码本身无法查看，只能查看恢复密钥。",
                                        "查看恢复密钥", MessageBoxButtons.OK, MessageBoxIcon.Information);
                                    return;
                                }
                                string msg = mount + " 恢复密钥：\n\n" + string.Join("\n", keys.ToArray())
                                    + "\n\n点「是」复制到剪贴板。妥善保管，不要发给任何人。";
                                status.Text = mount + " 恢复密钥已显示。";
                                if (MessageBox.Show(f, msg, "查看恢复密钥",
                                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                                {
                                    try
                                    {
                                        Clipboard.SetText(string.Join("\r\n", keys.ToArray()));
                                        status.Text = mount + " 恢复密钥已复制到剪贴板。";
                                    }
                                    catch (Exception ex) { status.Text = "复制恢复密钥失败：" + ex.Message; }
                                }
                            });
                        }
                        catch { }
                    });
                    th.IsBackground = true; th.Start();
                };
                unlock.Click += delegate
                {
                    if (busy) return;
                    if (lv.SelectedItems.Count == 0) { status.Text = "先选中要解锁的磁盘。"; return; }
                    string mount = Convert.ToString(lv.SelectedItems[0].Tag);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(mount, @"^[A-Za-z]:$"))
                    { status.Text = "盘符不合法：" + mount; return; }
                    string secret = pwd.Text;
                    if (secret.Length == 0) { status.Text = "先输入密码或恢复密钥。"; return; }
                    bool isRecovery = System.Text.RegularExpressions.Regex.IsMatch(
                        secret.Trim(), @"^(\d{6}-){7}\d{6}$");
                    if (!TryBeginLongTask("BitLocker 解锁")) return;
                    busy = true; unlock.Enabled = false; refreshBtn.Enabled = false; viewKey.Enabled = false;
                    status.Text = "解锁 " + mount + " 中…";
                    Thread th = new Thread(delegate()
                    {
                        int code = -1; string outText = "";
                        try
                        {
                            string script = isRecovery
                                ? "$ErrorActionPreference='Stop'; $p=[Console]::In.ReadLine().Trim(); Unlock-BitLocker -MountPoint '" + mount + "' -RecoveryPassword $p"
                                : "$ErrorActionPreference='Stop'; $p=[Console]::In.ReadLine(); $s=ConvertTo-SecureString $p -AsPlainText -Force; Unlock-BitLocker -MountPoint '" + mount + "' -Password $s";
                            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(
                                PowerShellPath(), "-NoProfile -ExecutionPolicy Bypass -Command \"" + script + "\"");
                            psi.UseShellExecute = false;
                            psi.CreateNoWindow = true;
                            psi.RedirectStandardInput = true;
                            psi.RedirectStandardOutput = true;
                            psi.RedirectStandardError = true;
                            using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi))
                            {
                                string so = "", se = "";
                                Thread rt1 = new Thread(delegate() { try { so = proc.StandardOutput.ReadToEnd(); } catch { } });
                                Thread rt2 = new Thread(delegate() { try { se = proc.StandardError.ReadToEnd(); } catch { } });
                                rt1.IsBackground = true; rt2.IsBackground = true;
                                rt1.Start(); rt2.Start();
                                proc.StandardInput.WriteLine(secret);
                                proc.StandardInput.Close();
                                if (!proc.WaitForExit(120000))
                                {
                                    KillProcessTree(proc);
                                    code = -1; outText = "解锁命令超时（120 秒）已终止";
                                }
                                else
                                {
                                    rt1.Join(3000); rt2.Join(3000);
                                    outText = so + se;
                                    code = proc.ExitCode;
                                }
                            }
                        }
                        catch (Exception ex) { outText = ex.Message; }
                        Logger.Log("BitLocker 解锁 " + mount + " 退出码 " + code);
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                busy = false; unlock.Enabled = true; refreshBtn.Enabled = true; viewKey.Enabled = true;
                                EndLongTask();
                                pwd.Text = "";
                                status.Text = code == 0
                                    ? mount + " 解锁成功。"
                                    : "解锁失败（退出码 " + code + "）：密码/恢复密钥不对，或磁盘未锁定。"
                                        + (outText.Trim().Length > 0 ? " " + outText.Trim().Split('\n')[0] : "");
                                if (code == 0) doLoad();
                            });
                        }
                        catch { EndLongTaskFromWorker(); }
                    });
                    th.IsBackground = true; th.Start();
                };
                MintTheme.Apply(f);
                layout();
                f.Shown += delegate { doLoad(); };
                f.ShowDialog(this);
            }
        }


        // ---------- chkdsk 自定义磁盘检查 ----------
        void ShowChkdskDialog(string defaultLetter)
        {
            using (Form f = new Form())
            {
                f.Text = "chkdsk 检查";
                f.Width = 620; f.Height = 420;
                f.MinimumSize = new Size(540, 380);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                f.Controls.Add(MakeLabel("chkdsk 检查", 24, 16, 16, true));
                Label desc = MakeLabel("选择要检查的磁盘和方式，在命令窗口中运行，可看到完整进度。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 24;
                f.Controls.Add(desc);
                f.Controls.Add(MakeLabel("磁盘：", 24, 84, 10, false));
                ComboBox drive = new ComboBox();
                drive.Location = new Point(90, 80); drive.Width = 460; drive.Height = 28;
                drive.DropDownStyle = ComboBoxStyle.DropDownList;
                drive.Font = SharedFont(10f, false);
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                        string letter = di.Name.TrimEnd('\\', ':').ToUpperInvariant();
                        string label = "";
                        try { if (di.IsReady) label = di.VolumeLabel; } catch { }
                        drive.Items.Add(letter + ":  " + label
                            + (di.IsReady ? "  " + FormatBytes(di.TotalSize) : "  未就绪"));
                        if (letter == defaultLetter) drive.SelectedIndex = drive.Items.Count - 1;
                    }
                    catch { }
                }
                if (drive.SelectedIndex < 0 && drive.Items.Count > 0) drive.SelectedIndex = 0;
                f.Controls.Add(drive);
                if (drive.Items.Count == 0)
                    desc.Text = "没有找到可检查的磁盘（固定/移动磁盘）。";
                RadioButton scan = new RadioButton();
                scan.Text = "在线扫描 /scan（只查不修，不重启，推荐先用这个）";
                scan.Location = new Point(24, 126); scan.AutoSize = true; scan.Checked = true;
                RadioButton fix = new RadioButton();
                fix.Text = "修复文件系统错误 /f（占用时提示下次重启检查）";
                fix.Location = new Point(24, 158); fix.AutoSize = true;
                RadioButton bad = new RadioButton();
                bad.Text = "修复 + 坏道扫描 /r（很慢，大盘可能数小时）";
                bad.Location = new Point(24, 190); bad.AutoSize = true;
                RadioButton free = new RadioButton();
                free.Text = "只读检查（无参数，不修不重启）";
                free.Location = new Point(24, 222); free.AutoSize = true;
                f.Controls.Add(scan); f.Controls.Add(fix); f.Controls.Add(bad); f.Controls.Add(free);
                Label warn = MakeLabel("注意：/f、/r 修复系统盘时需重启后在开机阶段运行；检查中不要关机或拔移动盘。", 24, 256, 9, false);
                warn.AutoSize = false; warn.Height = 36;
                f.Controls.Add(warn);
                Button run = MakeButton("开始检查", 0, 0);
                run.BackColor = Color.FromArgb(0, 120, 110); run.ForeColor = Color.White;
                Button close = MakeButton("关闭", 0, 0);
                close.DialogResult = DialogResult.Cancel;
                f.Controls.Add(run); f.Controls.Add(close);
                f.CancelButton = close;
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner; warn.Width = inner;
                    drive.Width = Math.Max(200, inner - 66);
                    RightAlignButtons(24 + inner, ch - 16 - BtnH, run, close);
                };
                f.Resize += delegate { layout(); };
                if (drive.Items.Count == 0) run.Enabled = false;
                run.Click += delegate
                {
                    if (drive.SelectedItem == null) return;
                    string letter = Convert.ToString(drive.SelectedItem).Substring(0, 1);
                    string args = scan.Checked ? " /scan" : (fix.Checked ? " /f" : (bad.Checked ? " /r" : ""));
                    if ((fix.Checked || bad.Checked)
                        && MessageBox.Show(f, "对 " + letter + ": 执行 chkdsk" + args + "？\n"
                            + "磁盘被占用时会提示下次重启检查，命令窗口里按 Y 确认。",
                            "chkdsk 检查", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return;
                    if (LaunchDiskTool(SysExePath("cmd.exe"), "/k \"" + SysExePath("chkdsk.exe") + "\" " + letter + ":" + args, "chkdsk 检查"))
                        f.Close();
                };
                MintTheme.Apply(f);
                layout();
                f.ShowDialog(this);
            }
        }


        // ---------- 磁盘清理（自定义磁盘 + 自定义清理项） ----------
        void ShowDiskCleanDialog(string defaultLetter)
        {
            using (Form f = new Form())
            {
                f.Text = "磁盘清理";
                f.Width = 800; f.Height = 440;
                f.MinimumSize = new Size(720, 400);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                f.Controls.Add(MakeLabel("磁盘清理", 24, 16, 16, true));
                Label desc = MakeLabel("选择要清理的磁盘。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 36;
                f.Controls.Add(desc);
                f.Controls.Add(MakeLabel("磁盘：", 24, 96, 10, false));
                ComboBox drive = new ComboBox();
                drive.Location = new Point(90, 92); drive.Width = 460; drive.Height = 28;
                drive.DropDownStyle = ComboBoxStyle.DropDownList;
                drive.Font = SharedFont(10f, false);
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                        string letter = di.Name.TrimEnd('\\', ':').ToUpperInvariant();
                        string label = "";
                        try { if (di.IsReady) label = di.VolumeLabel; } catch { }
                        drive.Items.Add(letter + ":  " + label
                            + (di.IsReady ? "  可用 " + FormatBytes(di.AvailableFreeSpace)
                                + " / " + FormatBytes(di.TotalSize) : "  未就绪"));
                        if (letter == defaultLetter) drive.SelectedIndex = drive.Items.Count - 1;
                    }
                    catch { }
                }
                if (drive.SelectedIndex < 0 && drive.Items.Count > 0) drive.SelectedIndex = 0;
                f.Controls.Add(drive);
                Label note = MakeLabel("「打开磁盘清理」：系统清理窗口，手动勾选清理项。", 24, 140, 9.5f, false);
                note.AutoSize = false; note.Height = 72;
                f.Controls.Add(note);
                Button openBtn = MakeButton("打开磁盘清理", 0, 0);
                openBtn.BackColor = Color.FromArgb(0, 120, 110); openBtn.ForeColor = Color.White;
                Button closeBtn = MakeButton("关闭", 0, 0);
                closeBtn.DialogResult = DialogResult.Cancel;
                f.Controls.Add(openBtn); f.Controls.Add(closeBtn);
                f.CancelButton = closeBtn;
                if (drive.Items.Count == 0)
                {
                    openBtn.Enabled = false;
                    desc.Text = "没有找到可清理的磁盘（固定/移动磁盘）。";
                }
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner; note.Width = inner;
                    drive.Width = Math.Max(200, inner - 66);
                    RightAlignButtons(24 + inner, ch - 16 - BtnH, openBtn, closeBtn);
                };
                f.Resize += delegate { layout(); };
                Func<string> letterOf = delegate
                {
                    return drive.SelectedItem == null ? null
                        : Convert.ToString(drive.SelectedItem).Substring(0, 1);
                };
                openBtn.Click += delegate
                {
                    string letter = letterOf(); if (letter == null) return;
                    if (LaunchDiskTool(SysExePath("cleanmgr.exe"), "/d " + letter, "磁盘清理"))
                        f.Close();
                };
                MintTheme.Apply(f);
                layout();
                f.ShowDialog(this);
            }
        }

        void BuildDiskBar(Panel bar)
        {
            ListView lv = new ListView();
            lv.Location = new Point(12, 8); lv.Width = 940; lv.Height = 116;
            lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Font = SharedFont(9.5f, false);
            lv.Columns.Add("盘符", 60);
            lv.Columns.Add("卷标", 120);
            lv.Columns.Add("类型", 110);
            lv.Columns.Add("文件系统", 90);
            lv.Columns.Add("总容量", 110);
            lv.Columns.Add("可用", 110);
            lv.Columns.Add("已用", 70);
            lv.Columns.Add("物理磁盘", 240);
            bar.Controls.Add(lv);

            Button refresh = MakeButton("刷新磁盘信息", 12, 132);
            Button clean = MakeButton("磁盘清理", 336, 132);
            Button chkdsk = MakeButton("chkdsk 检查", 498, 132);
            Button bitlocker = MakeButton("BitLocker 解锁", 660, 132);
            bitlocker.Click += delegate { if (!applying) ShowBitLockerUnlockDialog(); };
            bar.Controls.Add(refresh);
            bar.Controls.Add(clean); bar.Controls.Add(chkdsk); bar.Controls.Add(bitlocker);

            Label note = MakeLabel("选中磁盘后「磁盘清理」针对该盘，未选为系统盘；「chkdsk 检查」可自定义选择任意磁盘和检查方式。下方勾选=优化，点「优化」才执行。", 12, 170, 8.5f, false);
            note.AutoSize = false; note.Width = 940; note.Height = 32;
            bar.Controls.Add(note);

            Action layout = delegate
            {
                int bw = bar.ClientSize.Width;
                if (bw <= 0) bw = 964;
                int w = Math.Max(320, bw - 24);
                lv.Width = w; note.Width = w;
                lv.Columns[7].Width = Math.Max(80, w - 60 - 120 - 110 - 90 - 110 - 110 - 70);
                // 四按钮整组靠右，间距 12，右缘与列表对齐
                RightAlignButtons(12, 12 + w, 132, refresh, clean, chkdsk, bitlocker);
            };
            bar.Resize += delegate { layout(); };
            layout();

            // 加载中禁用全部工具按钮+列表防重复点/选到半成品行；
            // 加载是自动的短任务，不占全局长任务锁（WMI 卡住时还能切页），
            // 但完成恢复要避开 Program「应用」期间：applying 时先不启用，
            // 用定时器等 applying 结束再恢复，否则 SetApplying 保存的
            // 禁用态会在应用结束时把按钮又压回禁用。
            bool loading = false;
            Action restoreDiskButtons = null;
            restoreDiskButtons = delegate
            {
                if (lv.IsDisposed) return;
                if (applying)
                {
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                    t.Interval = 500;
                    t.Tick += delegate
                    {
                        if (lv.IsDisposed || !applying)
                        {
                            t.Stop(); t.Dispose();
                            if (!lv.IsDisposed && !loading)
                            {
                                refresh.Enabled = true;
                                clean.Enabled = true; chkdsk.Enabled = true;
                                bitlocker.Enabled = true;
                                lv.Enabled = true;
                            }
                        }
                    };
                    t.Start();
                    return;
                }
                refresh.Enabled = true;
                clean.Enabled = true; chkdsk.Enabled = true;
                bitlocker.Enabled = true;
                lv.Enabled = true;
            };
            Action load = delegate
            {
                if (loading) return;
                loading = true;
                refresh.Enabled = false;
                clean.Enabled = false; chkdsk.Enabled = false;
                bitlocker.Enabled = false;
                lv.Enabled = false;
                lv.Items.Clear();
                lv.Items.Add(new ListViewItem(new string[] { "读取中…", "", "", "", "", "", "", "" }));
                Thread th = new Thread(delegate()
                {
                    List<string[]> rows = null;
                    string loadError = null;
                    try { rows = CollectDiskRows(); }
                    catch (Exception ex)
                    {
                        loadError = ex.Message;
                        Logger.Log("磁盘信息读取失败: " + ex.Message);
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                if (lv.IsDisposed) return;
                                lv.BeginUpdate();
                                try
                                {
                                    lv.Items.Clear();
                                    if (loadError != null)
                                        lv.Items.Add(new ListViewItem(new string[] {
                                            "读取失败", loadError, "", "", "", "", "", "" }));
                                    else
                                    {
                                        foreach (string[] r in rows)
                                        {
                                            ListViewItem li = new ListViewItem(r[0]);
                                            for (int i = 1; i < r.Length; i++) li.SubItems.Add(r[i]);
                                            li.Tag = r[0].TrimEnd(':');
                                            lv.Items.Add(li);
                                        }
                                        if (rows.Count == 0)
                                            lv.Items.Add(new ListViewItem(new string[] { "未找到磁盘", "", "", "", "", "", "", "" }));
                                    }
                                }
                                finally { lv.EndUpdate(); }
                            }
                            finally
                            {
                                loading = false;
                                restoreDiskButtons();
                            }
                        });
                    }
                    catch (Exception ex) { Logger.Log("磁盘信息回调失败: " + ex.Message); loading = false; }
                });
                th.IsBackground = true; th.Start();
            };
            refresh.Click += delegate { if (!applying) load(); };
            Func<string> selectedLetter = delegate
            {
                if (lv.SelectedItems.Count > 0)
                {
                    string tag = Convert.ToString(lv.SelectedItems[0].Tag);
                    if (tag.Length == 1) return tag;
                }
                string sys = Environment.GetEnvironmentVariable("SystemDrive");
                return string.IsNullOrEmpty(sys) ? "C" : sys.TrimEnd('\\', ':');
            };
            clean.Click += delegate
            {
                if (!loading && !applying) ShowDiskCleanDialog(selectedLetter());
            };
            chkdsk.Click += delegate
            {
                if (!loading && !applying) ShowChkdskDialog(selectedLetter());
            };
            load();
        }

        void BuildRepairPage()
        {
            content.Controls.Add(MakeLabel("系统修复", 24, 20, 16, true));
            Label desc = MakeLabel("SFC 与 DISM 检查/修复系统文件，DLL 重新注册、VC++ 运行库检测与第三方驱动卸载。需管理员权限，耗时较久，运行中不要关机。", 24, 56, 10, false);
            desc.AutoSize = false; desc.Height = 24;
            content.Controls.Add(desc);
            MintProgressBar bar = new MintProgressBar();
            bar.Location = new Point(24, 92); bar.Width = 940; bar.Height = 20;
            bar.Style = ProgressBarStyle.Continuous; bar.Minimum = 0; bar.Maximum = 100;
            content.Controls.Add(bar);
            Label status = MakeLabel("未运行", 24, 120, 10, false);
            status.AutoSize = false; status.Height = 22;
            status.Width = 940; content.Controls.Add(status);
            TextBox output = new TextBox();
            output.Location = new Point(24, 236); output.Width = 940; output.Height = 420;
            output.Multiline = true; output.ReadOnly = true;
            output.ScrollBars = ScrollBars.Both;
            output.Font = SharedFont("Consolas", 9.5f, false);
            content.Controls.Add(output);

            // 进度条量程统一管理：DLL 注册用「个数」量程，其余任务用
            // 0-100。每个任务开始/结束都复位到 0-100，避免先跑 DLL
            // 注册后 SFC/DISM/VC++ 的百分比被旧上限钳制/写错量程；
            // Value 本身再钳制一次，异常时按钮一律恢复。
            Action resetBar100 = delegate
            {
                bar.Style = ProgressBarStyle.Continuous;
                bar.Minimum = 0; bar.Maximum = 100; bar.Value = 0;
            };
            Action<int> setBarPct = delegate(int pct)
            {
                bar.Style = ProgressBarStyle.Continuous;
                bar.Minimum = 0; bar.Maximum = 100;
                bar.Value = Math.Max(0, Math.Min(100, pct));
            };
            List<Button> buttons = new List<Button>();
            // 本地恢复按钮后结束全局长任务（顺序见 TryBeginLongTask 约定）；
            // 各 worker 的 finally 统一走这里，异常也不留禁用态。
            Action enableButtons = delegate
            {
                foreach (Button bb in buttons) if (!bb.IsDisposed) bb.Enabled = true;
                EndLongTask();
            };
            string[,] jobs = new string[,] {
                { "SFC 扫描修复", "\"%SystemRoot%\\System32\\sfc.exe\" /scannow", "60" },
                { "DISM 检查健康", "\"%SystemRoot%\\System32\\dism.exe\" /online /cleanup-image /checkhealth", "30" },
                { "DISM 扫描健康", "\"%SystemRoot%\\System32\\dism.exe\" /online /cleanup-image /scanhealth", "60" },
                { "DISM 修复映像", "\"%SystemRoot%\\System32\\dism.exe\" /online /cleanup-image /restorehealth", "120" },
            };
            for (int i = 0; i < jobs.GetLength(0); i++)
            {
                string name = jobs[i, 0], cmd = jobs[i, 1];
                int timeoutMin = int.Parse(jobs[i, 2]);
                Button b = MakeButton(name, 0, 152);
                buttons.Add(b);
                b.Click += delegate
                {
                    if (!TryBeginLongTask(name)) return;
                    foreach (Button bb in buttons) bb.Enabled = false;
                    resetBar100();
                    bar.Style = ProgressBarStyle.Marquee;
                    status.Text = "运行中：" + name + "（" + cmd + "，超时 " + timeoutMin + " 分钟）";
                    output.Text = "";
                    Logger.Log("系统修复开始 " + name + " " + cmd);
                    Thread th = new Thread(delegate()
                    {
                        int code = -1;
                        bool timedOut = false;
                        int lastPct = 0;
                        StringBuilder all = new StringBuilder();
                        int droppedChars = 0;
                        DateTime lastFlush = DateTime.MinValue;
                        // 输出节流+封顶：每行都 BeginInvoke 全文快照是
                        // O(n²) 且刷爆 UI 队列；合并到 200ms 一次，
                        // 缓冲超 20 万字符截头留尾并注明截断量。
                        Action<string, int> appendLine = delegate(string line, int pct)
                        {
                            string snap = null;
                            int pctShow = -1;
                            lock (all)
                            {
                                all.AppendLine(line);
                                if (all.Length > 200000)
                                {
                                    int cut = all.Length - 160000;
                                    all.Remove(0, cut);
                                    droppedChars += cut;
                                }
                                // 进度单调：DISM 分阶段百分比会回落，
                                // 只接受比已显示更大的值
                                if (pct > lastPct) lastPct = pct;
                                if ((DateTime.Now - lastFlush).TotalMilliseconds >= 200)
                                {
                                    lastFlush = DateTime.Now;
                                    pctShow = lastPct;
                                    snap = (droppedChars > 0
                                        ? "…（输出过长，前部已截断 " + droppedChars + " 字符）\r\n" : "")
                                        + all.ToString();
                                }
                            }
                            if (snap == null) return;
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                {
                                    if (output.IsDisposed) return;
                                    output.Text = snap;
                                    output.SelectionStart = output.Text.Length;
                                    output.ScrollToCaret();
                                    if (pctShow > 0)
                                    {
                                        setBarPct(pctShow);
                                        status.Text = "运行中：" + name + " " + pctShow + "%";
                                    }
                                });
                            }
                            catch { }
                        };
                        try
                        {
                            System.Diagnostics.ProcessStartInfo psi =
                                new System.Diagnostics.ProcessStartInfo(SysExePath("cmd.exe"), "/c " + cmd);
                            psi.UseShellExecute = false;
                            psi.RedirectStandardOutput = true;
                            psi.RedirectStandardError = true;
                            psi.CreateNoWindow = true;
                            using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi))
                            {
                                if (proc == null) throw new Exception("进程启动失败");
                                // 双流都异步读：只读一流时另一流管道填满会死锁，
                                // 且同步 ReadLine 无法做超时控制
                                proc.ErrorDataReceived += delegate(object sender,
                                    System.Diagnostics.DataReceivedEventArgs ev)
                                {
                                    if (ev.Data != null) appendLine(ev.Data, -1);
                                };
                                proc.OutputDataReceived += delegate(object sender,
                                    System.Diagnostics.DataReceivedEventArgs ev)
                                {
                                    if (ev.Data == null) return;
                                    int pct = -1;
                                    int pctIdx = ev.Data.IndexOf('%');
                                    if (pctIdx > 0)
                                    {
                                        int st = pctIdx - 1;
                                        while (st >= 0 && (char.IsDigit(ev.Data[st]) || ev.Data[st] == '.')) st--;
                                        double pctD;
                                        if (double.TryParse(ev.Data.Substring(st + 1, pctIdx - st - 1),
                                            System.Globalization.NumberStyles.Float,
                                            System.Globalization.CultureInfo.InvariantCulture, out pctD))
                                        {
                                            int p2 = (int)Math.Round(pctD);
                                            if (p2 >= 0 && p2 <= 100) pct = p2;
                                        }
                                    }
                                    appendLine(ev.Data, pct);
                                };
                                proc.BeginErrorReadLine();
                                proc.BeginOutputReadLine();
                                if (!proc.WaitForExit(timeoutMin * 60 * 1000))
                                {
                                    timedOut = true;
                                    appendLine("（超过 " + timeoutMin + " 分钟未结束，已终止进程树）", -1);
                                    KillProcessTree(proc);
                                    code = -2;
                                }
                                else
                                {
                                    proc.WaitForExit(); // 等异步回调排空
                                    code = proc.ExitCode;
                                }
                            }
                        }
                        catch (Exception ex) { appendLine("启动/运行失败：" + ex.Message, -1); }
                        finally
                        {
                            string finalText;
                            int pctFinal, droppedFinal;
                            lock (all)
                            {
                                finalText = (droppedChars > 0
                                    ? "…（输出过长，前部已截断 " + droppedChars + " 字符）\r\n" : "")
                                    + all.ToString();
                                pctFinal = lastPct;
                                droppedFinal = droppedChars;
                            }
                            // 退出码 0 不等于全修好：SFC 找到损坏但无法修复
                            // 时退出码仍可能为 0，按输出区分；3010 是成功需重启
                            bool unableFix = finalText.IndexOf("unable to fix", StringComparison.OrdinalIgnoreCase) >= 0
                                || finalText.IndexOf("无法修复", StringComparison.Ordinal) >= 0;
                            string result;
                            if (timedOut)
                                result = name + " 超时（" + timeoutMin + " 分钟）已终止，未完成，见上方输出";
                            else if (code == 3010)
                                result = name + " 完成，退出码 3010（成功，需要重启后生效）";
                            else if (code == 0 && unableFix)
                                result = name + " 完成，退出码 0，但有损坏文件未能修复（见上方输出，建议先 DISM 修复映像再重跑 SFC）";
                            else
                                result = name + " 完成，退出码 " + code
                                    + (code == 0 ? "（正常）" : "（有异常，见上方输出）");
                            Logger.Log("系统修复结果 " + result
                                + (droppedFinal > 0 ? "（输出截断 " + droppedFinal + " 字符）" : ""));
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                {
                                    try
                                    {
                                        // 失败/超时不置 100：停在实际单调进度
                                        setBarPct((code == 0 || code == 3010) ? 100 : pctFinal);
                                        status.Text = result;
                                        output.Text = finalText + "\r\n" + result;
                                        output.SelectionStart = output.Text.Length;
                                        output.ScrollToCaret();
                                    }
                                    finally { enableButtons(); }
                                    if ((code == 0 || code == 3010)
                                        && (name.IndexOf("SFC") >= 0
                                            || name.IndexOf("修复映像") >= 0
                                            || code == 3010))
                                        MarkRestartPending(result + "。");
                                });
                            }
                            catch (Exception ex) { Logger.Log("系统修复完成回调失败: " + ex.Message); EndLongTaskFromWorker(); }
                        }
                    });
                    th.IsBackground = true; th.Start();
                };
                content.Controls.Add(b);
            }
            // ---------- DLL 修复：重新注册 / VC++ 检测 / 缺失说明 ----------
            // 常用可注册的系统 COM DLL（System32 与 SysWOW64 各一份）。
            // 没有 DllRegisterServer 入口的会失败跳过，不代表 DLL 损坏。
            string[] dllNames = new string[] {
                "actxprxy.dll", "atl.dll", "browseui.dll", "cryptdlg.dll",
                "dssenh.dll", "gpkcsp.dll", "initpki.dll", "jscript.dll",
                "mshtml.dll", "msxml3.dll", "msxml6.dll", "oleaut32.dll",
                "rsaenh.dll", "scardssp.dll", "sccbase.dll", "slbcsp.dll",
                "softpub.dll", "urlmon.dll", "vbscript.dll", "wintrust.dll",
                "wshext.dll", "wshom.ocx", "scrrun.dll", "dispex.dll",
            };
            Button dllRegBtn = MakeButton("重新注册系统 DLL", 0, 192);
            Button vcBtn = MakeButton("VC++ 运行库检测", 0, 192);
            Button dllHelpBtn = MakeButton("DLL 缺失修复说明", 0, 192);
            Button drvBtn = MakeButton("驱动卸载", 0, 192);
            buttons.Add(dllRegBtn); buttons.Add(vcBtn); buttons.Add(dllHelpBtn);
            buttons.Add(drvBtn);
            content.Controls.Add(dllRegBtn);
            content.Controls.Add(vcBtn);
            content.Controls.Add(dllHelpBtn);
            content.Controls.Add(drvBtn);
            drvBtn.Click += delegate
            {
                if (applying)
                { MessageBox.Show("已有任务进行中，请等它完成后再操作。", "WinTune"); return; }
                ShowDriverUninstallDialog(status, output);
            };

            dllHelpBtn.Click += delegate
            {
                if (applying) return;
                status.Text = "DLL 缺失修复说明";
                resetBar100();
                output.Text =
                    "=== DLL 缺失修复顺序 ===\r\n\r\n" +
                    "1. 先看报错的 DLL 名字：\r\n" +
                    "   · msvcp140 / vcruntime140 / api-ms-win-crt 开头 → 缺 VC++ 2015-2022 运行库，点「VC++ 运行库检测」确认后到微软官网装对应 x64/x86 版。\r\n" +
                    "   · msvcr100/msvcp100 → VC++ 2010；msvcr90 → VC++ 2008；msvcr80 → VC++ 2005。\r\n" +
                    "   · d3dx9 / xinput / d3dcompiler 开头 → 缺 DirectX 运行库，装微软 DirectX End-User Runtime。\r\n" +
                    "   · 程序自己目录里的 DLL → 重装该程序，不要从网上单独下载 DLL 拷进去（版本/位数不对或带毒）。\r\n\r\n" +
                    "2. 系统 DLL 缺失/损坏（oleaut32、urlmon 等系统文件）：\r\n" +
                    "   先点上方「SFC 扫描修复」；SFC 报无法修复时，先点「DISM 修复映像」再重跑 SFC。\r\n\r\n" +
                    "3. 程序报「模块已加载但找不到入口点 / 类未注册」：\r\n" +
                    "   点「重新注册系统 DLL」批量 regsvr32 常用系统 COM DLL，失败项自动跳过并统计。\r\n\r\n" +
                    "4. 仍不行：卸载最近装的软件/驱动，或用系统还原点回退；不要用 DLL 下载站的文件替换系统 DLL。";
                Logger.Log("系统修复查看 DLL 缺失修复说明");
            };

            vcBtn.Click += delegate
            {
                int vcGen;
                if (!TryBeginLongTask("VC++ 运行库检测", out vcGen)) return;
                foreach (Button bb in buttons) bb.Enabled = false;
                resetBar100();
                bar.Style = ProgressBarStyle.Marquee;
                status.Text = "运行中：VC++ 运行库检测";
                output.Text = "";
                Logger.Log("系统修复开始 VC++ 运行库检测");
                Thread th = new Thread(delegate()
                {
                  try
                  {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("=== VC++ 运行库检测 ===");
                    sb.AppendLine();
                    // 区分三类，不把注册表残留/读不到报成已安装：
                    // healthy=登记且关键 DLL 在；incomplete=登记但 DLL 缺
                    // （损坏/卸载残留）或 DLL 在但未登记；unknown=读失败无法确认
                    int healthy = 0, incomplete = 0, unknown = 0;
                    string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    string sysWow = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.Windows), "SysWOW64");
                    if (!Environment.Is64BitOperatingSystem) sysWow = sys32;
                    // 2015-2022 统一运行库：注册表 Runtimes 键最可靠
                    foreach (string arch in new string[] { "x64", "x86" })
                    {
                        if (arch == "x64" && !Environment.Is64BitOperatingSystem)
                        { sb.AppendLine("VC++ 2015-2022 x64：不适用（32 位系统）"); continue; }
                        string ver = null; bool installed = false, readOk = true;
                        try
                        {
                            // x86 运行库登记在 WOW6432Node（32 位视图），
                            // 用默认 64 位视图读 HKLM\SOFTWARE 永远读不到，
                            // 旧版因此把已装的 x86 报成未检测到。
                            RegistryView view = arch == "x86"
                                ? RegistryView.Registry32 : RegistryView.Registry64;
                            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(
                                RegistryHive.LocalMachine, view))
                            using (RegistryKey k = baseKey.OpenSubKey(
                                @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\" + arch, false))
                            {
                                if (k != null)
                                {
                                    installed = Convert.ToInt32(k.GetValue("Installed", 0)) == 1;
                                    ver = Convert.ToString(k.GetValue("Version"));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            readOk = false; unknown++;
                            sb.AppendLine("VC++ 2015-2022 " + arch + "：无法确认（注册表读取失败："
                                + ex.Message + "）");
                        }
                        if (!readOk) continue;
                        string dllDir = arch == "x64" ? sys32 : sysWow;
                        bool dllOk = File.Exists(Path.Combine(dllDir, "vcruntime140.dll"))
                            && File.Exists(Path.Combine(dllDir, "msvcp140.dll"));
                        if (installed && dllOk)
                        {
                            healthy++;
                            sb.AppendLine("VC++ 2015-2022 " + arch + "：已安装且完整"
                                + (string.IsNullOrEmpty(ver) ? "" : "（" + ver + "）"));
                        }
                        else if (installed && !dllOk)
                        {
                            incomplete++;
                            sb.AppendLine("VC++ 2015-2022 " + arch
                                + "：注册表显示已安装，但关键 DLL 缺失（损坏/不完整，建议重装对应位数版）");
                        }
                        else if (!installed && dllOk)
                        {
                            incomplete++;
                            sb.AppendLine("VC++ 2015-2022 " + arch
                                + "：关键 DLL 存在但未登记（可能随程序自带，不等于系统级已安装）");
                        }
                        else sb.AppendLine("VC++ 2015-2022 " + arch + "：未检测到");
                    }
                    // 旧版运行库：卸载列表按名称找
                    string[] oldVers = new string[] { "2013", "2012", "2010", "2008", "2005" };
                    List<string> uninstallNames = new List<string>();
                    foreach (RegistryView view in new RegistryView[] {
                        RegistryView.Registry64, RegistryView.Registry32 })
                    {
                        try
                        {
                            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(
                                RegistryHive.LocalMachine, view))
                            using (RegistryKey root = baseKey.OpenSubKey(
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", false))
                            {
                                if (root == null) continue;
                                foreach (string sub in root.GetSubKeyNames())
                                    using (RegistryKey sk = root.OpenSubKey(sub, false))
                                    {
                                        if (sk == null) continue;
                                        string dn = Convert.ToString(sk.GetValue("DisplayName"));
                                        if (dn.IndexOf("Visual C++", StringComparison.OrdinalIgnoreCase) >= 0
                                            && dn.IndexOf("Redistributable", StringComparison.OrdinalIgnoreCase) >= 0
                                            && !uninstallNames.Contains(dn))
                                            uninstallNames.Add(dn);
                                    }
                            }
                        }
                        catch (Exception ex)
                        {
                            unknown++;
                            sb.AppendLine("旧版运行库卸载列表读取失败（" + view + "）：" + ex.Message);
                        }
                    }
                    Dictionary<string, string[]> oldDlls = new Dictionary<string, string[]>();
                    oldDlls["2013"] = new string[] { "msvcr120.dll", "msvcp120.dll" };
                    oldDlls["2012"] = new string[] { "msvcr110.dll", "msvcp110.dll" };
                    oldDlls["2010"] = new string[] { "msvcr100.dll", "msvcp100.dll" };
                    oldDlls["2008"] = new string[] { "msvcr90.dll", "msvcp90.dll" };
                    oldDlls["2005"] = new string[] { "msvcr80.dll", "msvcp80.dll" };
                    foreach (string ver in oldVers)
                    {
                        List<string> hits = new List<string>();
                        foreach (string dn in uninstallNames)
                            if (dn.IndexOf(ver) >= 0) hits.Add(dn);
                        List<string> missingDlls = new List<string>();
                        foreach (string dll in oldDlls[ver])
                            if (!File.Exists(Path.Combine(sys32, dll))
                                && !File.Exists(Path.Combine(sysWow, dll)))
                                missingDlls.Add(dll);
                        bool dllOk = missingDlls.Count == 0;
                        bool anyDll = missingDlls.Count < oldDlls[ver].Length;
                        if (hits.Count > 0 && dllOk)
                        {
                            healthy++;
                            sb.AppendLine("VC++ " + ver + "：已安装且关键 DLL 存在（"
                                + string.Join("；", hits.ToArray()) + "）");
                        }
                        else if (hits.Count > 0 && !dllOk)
                        {
                            incomplete++;
                            sb.AppendLine("VC++ " + ver + "：卸载列表有登记但关键 DLL 不完整，缺 "
                                + string.Join("、", missingDlls.ToArray())
                                + "（损坏/残留，建议重装）：" + string.Join("；", hits.ToArray()));
                        }
                        else if (hits.Count == 0 && anyDll)
                        {
                            incomplete++;
                            sb.AppendLine("VC++ " + ver + "：关键 DLL 存在但未登记（不等于系统级已安装）");
                        }
                        else sb.AppendLine("VC++ " + ver + "：未检测到");
                    }
                    sb.AppendLine();
                    sb.AppendLine("[关键运行库 DLL]");
                    string[] dllCheck = new string[] {
                        "vcruntime140.dll", "msvcp140.dll", "msvcr100.dll", "msvcp100.dll" };
                    foreach (string dll in dllCheck)
                    {
                        bool in64 = File.Exists(Path.Combine(sys32, dll));
                        bool in32 = Directory.Exists(sysWow) && File.Exists(Path.Combine(sysWow, dll));
                        sb.AppendLine(dll + "：System32 " + (in64 ? "有" : "无")
                            + "，SysWOW64 " + (in32 ? "有" : "无"));
                    }
                    sb.AppendLine();
                    string verdict;
                    if (healthy > 0 && incomplete == 0 && unknown == 0)
                        verdict = "结论：已检测到 " + healthy + " 类完整 VC++ 运行库。程序仍报缺 DLL 时，先对报错名字：msvcp140/vcruntime140 缺失装 2015-2022 对应位数版，msvcr100 缺失装 2010 版。";
                    else if (healthy > 0)
                        verdict = "结论：完整 " + healthy + " 类，不完整/未登记 " + incomplete
                            + " 类，无法确认 " + unknown + " 处。不完整的建议到微软官网重装对应版本（本工具离线，不自动下载）。";
                    else if (incomplete > 0 || unknown > 0)
                        verdict = "结论：未检测到完整 VC++ 运行库（不完整/未登记 " + incomplete
                            + " 类，无法确认 " + unknown + " 处）。建议到微软官网安装 VC++ 2015-2022 x64 与 x86 两个版本。";
                    else
                        verdict = "结论：未检测到 VC++ 运行库。建议到微软官网安装 VC++ 2015-2022 x64 与 x86 两个版本（本工具离线，不自动下载）。";
                    sb.AppendLine(verdict);
                    string text = sb.ToString();
                    Logger.Log("系统修复结果 VC++ 运行库检测：完整 " + healthy
                        + "，不完整 " + incomplete + "，无法确认 " + unknown);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                setBarPct(healthy > 0 ? 100 : 0);
                                status.Text = "VC++ 运行库检测完成：完整 " + healthy
                                    + " 类，不完整 " + incomplete + " 类，无法确认 " + unknown + " 处";
                                output.Text = text;
                            }
                            finally { enableButtons(); }
                        });
                    }
                    catch { }
                  }
                  catch (Exception ex)
                  {
                    Logger.Log("系统修复 VC++ 运行库检测异常: " + ex.Message);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                resetBar100();
                                status.Text = "VC++ 运行库检测失败：" + ex.Message;
                                output.Text = "检测异常：" + ex.Message;
                            }
                            finally { enableButtons(); }
                        });
                    }
                    catch { }
                  }
                  finally
                  {
                      // 兜底恢复：成功/失败回调若抛错，按钮与全局锁也不留死
                      try
                      {
                          BeginInvoke((MethodInvoker)delegate
                          { if (IsCurrentLongTask(vcGen)) enableButtons(); });
                      }
                      catch (Exception ex) { Logger.Log("VC++ 检测恢复回调失败: " + ex.Message); }
                  }
                });
                th.IsBackground = true; th.Start();
            };

            dllRegBtn.Click += delegate
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                List<string> targets = new List<string>();
                foreach (string dir in new string[] {
                    Path.Combine(winDir, "System32"), Path.Combine(winDir, "SysWOW64") })
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string dll in dllNames)
                        targets.Add(Path.Combine(dir, dll));
                }
                if (MessageBox.Show("将对 " + targets.Count + " 个常用系统 DLL（System32"
                    + (Environment.Is64BitOperatingSystem ? " 与 SysWOW64" : "")
                    + "）逐个执行 regsvr32 /s 重新注册。\r\n"
                    + "没有注册入口的 DLL 会失败跳过，不代表损坏。需管理员权限。确定继续？",
                    "重新注册系统 DLL", MessageBoxButtons.YesNo, MessageBoxIcon.Question)
                    != DialogResult.Yes) return;
                int dllGen;
                if (!TryBeginLongTask("重新注册系统 DLL", out dllGen)) return;
                foreach (Button bb in buttons) bb.Enabled = false;
                bar.Style = ProgressBarStyle.Continuous;
                bar.Minimum = 0; bar.Maximum = targets.Count; bar.Value = 0;
                status.Text = "运行中：重新注册系统 DLL（共 " + targets.Count + " 个）";
                output.Text = "";
                Logger.Log("系统修复开始 重新注册系统 DLL，共 " + targets.Count + " 个");
                Thread th = new Thread(delegate()
                {
                  try
                  {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("=== 重新注册系统 DLL（regsvr32 /s）===");
                    sb.AppendLine("失败多为该 DLL 无 DllRegisterServer 入口或被占用，跳过即可，不代表损坏。");
                    sb.AppendLine();
                    int ok = 0, fail = 0, missing = 0, noEntry = 0;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        string path = targets[i];
                        string line;
                        if (!File.Exists(path))
                        {
                            missing++;
                            line = "跳过（文件不存在）" + path;
                        }
                        else
                        {
                            int code = -1;
                            try
                            {
                                string regsvr = Path.Combine(Path.GetDirectoryName(path), "regsvr32.exe");
                                System.Diagnostics.ProcessStartInfo psi =
                                    new System.Diagnostics.ProcessStartInfo(regsvr, "/s \"" + path + "\"");
                                psi.UseShellExecute = false;
                                psi.CreateNoWindow = true;
                                using (System.Diagnostics.Process proc =
                                    System.Diagnostics.Process.Start(psi))
                                {
                                    if (!proc.WaitForExit(15000))
                                    {
                                        try { proc.Kill(); } catch { }
                                        code = -2;
                                    }
                                    else code = proc.ExitCode;
                                }
                            }
                            catch (Exception ex) { line = null; code = -3; sb.AppendLine("失败 " + path + "：" + ex.Message); }
                            if (code == 0) { ok++; line = "成功 " + path; }
                            else if (code == 3 || code == 4)
                            {
                                // regsvr32: 3=LoadLibrary 失败 4=无 DllRegisterServer
                                // 入口，属预期跳过，不计损坏、也不冒充成功
                                noEntry++;
                                line = "跳过（无注册入口/加载失败，退出码 " + code + "）" + path;
                            }
                            else if (code != -3)
                            {
                                fail++;
                                line = "失败（退出码 " + code
                                    + (code == -2 ? "，超时已终止" : code == 5 ? "，DllRegisterServer 返回失败" : "")
                                    + "）" + path;
                            }
                            else { fail++; line = null; }
                        }
                        if (line != null) sb.AppendLine(line);
                        int done = i + 1;
                        int ok2 = ok, fail2 = fail, noEntry2 = noEntry, missing2 = missing;
                        string snap = sb.ToString();
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                bar.Value = Math.Max(bar.Minimum,
                                    Math.Min(bar.Maximum, done));
                                status.Text = "运行中：重新注册系统 DLL " + done + " / " + targets.Count
                                    + "（成功 " + ok2 + "，失败 " + fail2 + "，无入口跳过 " + noEntry2
                                    + "，不存在跳过 " + missing2 + "）";
                                output.Text = snap;
                                output.SelectionStart = output.Text.Length;
                                output.ScrollToCaret();
                            });
                        }
                        catch { }
                    }
                    string summary = (ok > 0 ? "重新注册完成" : "重新注册未成功（成功 0 个）")
                        + "：成功 " + ok + " 个，失败 " + fail + " 个，无入口跳过 " + noEntry
                        + " 个，文件不存在跳过 " + missing + " 个，共 " + targets.Count + " 个。";
                    sb.AppendLine();
                    sb.AppendLine(summary);
                    sb.AppendLine("仍报 DLL 错误时看「DLL 缺失修复说明」：系统文件损坏先 SFC/DISM，运行库缺失装 VC++。");
                    Logger.Log("系统修复结果 " + summary);
                    string finalText = sb.ToString();
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                // 结束即把量程复位回 0-100（满格），
                                // 下一个任务不会继承 DLL 个数量程
                                setBarPct(ok > 0 ? 100 : 0);
                                status.Text = summary;
                                output.Text = finalText;
                                output.SelectionStart = output.Text.Length;
                                output.ScrollToCaret();
                            }
                            finally { enableButtons(); }
                            if (ok > 0)
                                MarkRestartPending("重新注册系统 DLL 完成。注销或重启后完全生效。");
                        });
                    }
                    catch { }
                  }
                  catch (Exception ex)
                  {
                    Logger.Log("系统修复 重新注册系统 DLL 异常: " + ex.Message);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                resetBar100();
                                status.Text = "重新注册系统 DLL 失败：" + ex.Message;
                            }
                            finally { enableButtons(); }
                        });
                    }
                    catch { }
                  }
                  finally
                  {
                      try
                      {
                          BeginInvoke((MethodInvoker)delegate
                          { if (IsCurrentLongTask(dllGen)) enableButtons(); });
                      }
                      catch (Exception ex) { Logger.Log("DLL 注册恢复回调失败: " + ex.Message); }
                  }
                });
                th.IsBackground = true; th.Start();
            };
            // 随容器宽高重排：最小窗口不截断；两排按钮整组靠右间距 12
            Action layout = delegate
            {
                if (output.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                bar.Width = inner; status.Width = inner;
                RightAlignButtons(24 + inner, 152,
                    buttons[0], buttons[1], buttons[2], buttons[3]);
                RightAlignButtons(24 + inner, 192,
                    buttons[4], buttons[5], buttons[6], buttons[7]);
                output.Width = inner;
                output.Height = Math.Max(100, ch - 236 - 16);
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }

        // ---------- 驱动卸载（第三方驱动包 pnputil） ----------
        class DriverPkg
        {
            public string Published, Original, Provider, ClassName, Version;
        }

        // 解析 pnputil /enum-drivers 输出（中英文标签都认）。
        // 只保留 oem*.inf 第三方驱动包；Microsoft 厂商的系统驱动不列，计数返回。
        static List<DriverPkg> ParseDriverPackages(string text, out int filteredSystem)
        {
            filteredSystem = 0;
            List<DriverPkg> all = new List<DriverPkg>();
            DriverPkg cur = null;
            if (string.IsNullOrEmpty(text)) return all;
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                int full = line.IndexOf('：');
                if (full >= 0 && (colon < 0 || full < colon)) colon = full;
                if (colon <= 0) continue;
                string key = line.Substring(0, colon).Trim();
                string val = line.Substring(colon + 1).Trim();
                if (key == "Published Name" || key == "发布名称" || key == "发布名")
                {
                    if (cur != null && !string.IsNullOrEmpty(cur.Published)) all.Add(cur);
                    cur = new DriverPkg();
                    cur.Published = val;
                }
                else if (cur == null) continue;
                else if (key == "Original Name" || key == "原始名称" || key == "原始名") cur.Original = val;
                else if (key == "Provider Name" || key == "提供程序名称" || key == "提供商名称" || key == "厂商名称") cur.Provider = val;
                else if (key == "Class Name" || key == "类名" || key == "类别名称") cur.ClassName = val;
                else if (key == "Driver Version" || key == "驱动程序版本" || key == "驱动版本") cur.Version = val;
            }
            if (cur != null && !string.IsNullOrEmpty(cur.Published)) all.Add(cur);

            List<DriverPkg> result = new List<DriverPkg>();
            foreach (DriverPkg d in all)
            {
                // 发布名必须是 oemNN.inf：既过滤系统驱动，也防命令拼接注入
                if (!System.Text.RegularExpressions.Regex.IsMatch(
                    d.Published ?? "", @"^oem\d+\.inf$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                { filteredSystem++; continue; }
                string p = (d.Provider ?? "").Trim();
                if (p.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith("微软"))
                { filteredSystem++; continue; }
                result.Add(d);
            }
            result.Sort(delegate(DriverPkg a, DriverPkg b)
            {
                int c = string.Compare(DriverCategory(a.ClassName), DriverCategory(b.ClassName),
                    StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(a.Provider ?? "", b.Provider ?? "",
                    StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.Original ?? "", b.Original ?? "",
                    StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }


        // 驱动版本字段形如 "01/15/2024 31.0.101.5085"：先比版本段，再比日期
        static int CompareDriverVersion(string a, string b)
        {
            Version va = ParseDriverVersion(a), vb = ParseDriverVersion(b);
            if (va != null && vb != null)
            {
                int c = va.CompareTo(vb);
                if (c != 0) return c;
            }
            else if (va != null) return 1;
            else if (vb != null) return -1;
            DateTime da, db;
            bool oka = DateTime.TryParse((a ?? "").Split(' ')[0], out da);
            bool okb = DateTime.TryParse((b ?? "").Split(' ')[0], out db);
            if (oka && okb) return da.CompareTo(db);
            return string.Compare(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }
        static Version ParseDriverVersion(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string[] parts = s.Trim().Split(new char[] { ' ', '\t' },
                StringSplitOptions.RemoveEmptyEntries);
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                Version v;
                if (Version.TryParse(parts[i], out v)) return v;
            }
            return null;
        }


        // 驱动类别英文类名 -> 中文分类（分组显示用）
        static string DriverCategory(string className)
        {
            string c = (className ?? "").Trim();
            switch (c.ToLowerInvariant())
            {
                case "display": return "显卡";
                case "net": return "网卡";
                case "media": return "声卡/多媒体";
                case "printer": return "打印机";
                case "usb": return "USB";
                case "bluetooth": return "蓝牙";
                case "system": return "系统设备";
                case "hdc": return "硬盘控制器";
                case "scsiadapter": return "存储控制器";
                case "diskdrive": return "磁盘驱动器";
                case "cdrom": return "光驱";
                case "keyboard": return "键盘";
                case "mouse": return "鼠标";
                case "hidclass": return "人体学输入设备";
                case "monitor": return "显示器";
                case "camera": case "image": return "摄像头/图像设备";
                case "battery": return "电池";
                case "firmware": return "固件";
                case "softwarecomponent": return "软件组件";
                case "extension": return "驱动扩展";
                case "securitydevices": return "安全设备";
                case "biometric": return "生物识别";
                case "smartcardreader": return "智能卡读卡器";
                case "ports": return "端口（COM/LPT）";
                case "processor": return "处理器";
                case "computer": return "计算机";
                case "": return "其它";
                default: return c;
            }
        }

        void ShowDriverUninstallDialog(Label mainStatus, TextBox mainOutput)
        {
            using (Form f = new Form())
            {
                f.Text = "驱动卸载（第三方驱动）";
                f.Width = 920; f.Height = 640;
                f.MinimumSize = new Size(760, 520);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;

                Label title = MakeLabel("驱动卸载", 24, 16, 16, true);
                f.Controls.Add(title);
                Label desc = MakeLabel("只列第三方驱动包（oem*.inf），系统/Microsoft 驱动不列。勾选后点「卸载所选」；删除后对应设备可能无法工作，请确认不再需要，建议先建还原点。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 40;
                f.Controls.Add(desc);

                ListView lv = new ListView();
                lv.Location = new Point(24, 92);
                lv.View = View.Details; lv.CheckBoxes = true;
                lv.FullRowSelect = true; lv.GridLines = true; lv.ShowGroups = true;
                lv.Columns.Add("驱动名称", 230);
                lv.Columns.Add("厂商", 210);
                lv.Columns.Add("类别", 120);
                lv.Columns.Add("版本", 190);
                lv.Columns.Add("发布名", 100);
                f.Controls.Add(lv);

                CheckBox force = new CheckBox();
                force.Text = "强制删除（/force，驱动正在使用时也删，风险更高）";
                force.AutoSize = true;
                f.Controls.Add(force);
                CheckBox backupDrv = new CheckBox();
                backupDrv.Text = "卸载前备份驱动包到 WinTuneData\\DriverBackup（推荐，删错可重装）";
                backupDrv.Checked = true;
                backupDrv.AutoSize = true;
                f.Controls.Add(backupDrv);

                TextBox log = new TextBox();
                log.Multiline = true; log.ReadOnly = true;
                log.ScrollBars = ScrollBars.Both;
                log.Font = SharedFont("Consolas", 9.5f, false);
                f.Controls.Add(log);

                Label status = MakeLabel("读取驱动列表中…", 24, 0, 10, false);
                status.AutoSize = false; status.Height = 22;
                f.Controls.Add(status);

                Button refresh = MakeButton("刷新列表", 0, 0);
                Button checkOld = MakeButton("勾选旧版本", 0, 0);
                Button checkAll = MakeButton("全选", 0, 0);
                Button uninstall = MakeButton("卸载所选", 0, 0);
                uninstall.BackColor = Color.FromArgb(0, 120, 110);
                uninstall.ForeColor = Color.White;
                Button close = MakeButton("关闭", 0, 0);
                close.DialogResult = DialogResult.Cancel;
                f.Controls.Add(refresh); f.Controls.Add(checkOld); f.Controls.Add(checkAll);
                f.Controls.Add(uninstall); f.Controls.Add(close);
                f.CancelButton = close;
                List<Button> dlgButtons = new List<Button> { refresh, checkOld, checkAll, uninstall, close };

                // 随窗体宽高重排：按钮 150×32 整组靠右间距 12
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner;
                    int btnY = ch - 16 - BtnH;
                    int statusY = btnY - 30;
                    int logH = 96;
                    int logY = statusY - 8 - logH;
                    int forceY = logY - 58;
                    lv.Width = inner;
                    lv.Height = Math.Max(120, forceY - 8 - 92);
                    lv.Columns[0].Width = Math.Max(140, inner - 210 - 120 - 190 - 100);
                    force.Location = new Point(24, forceY);
                    backupDrv.Location = new Point(24, forceY + 28);
                    log.Location = new Point(24, logY);
                    log.Width = inner; log.Height = logH;
                    status.Location = new Point(24, statusY);
                    status.Width = inner;
                    RightAlignButtons(24 + inner, btnY, refresh, checkOld, checkAll, uninstall, close);
                };
                f.Resize += delegate { layout(); };

                bool busy = false;
                Action setBusy = delegate
                {
                    foreach (Button b in dlgButtons) b.Enabled = !busy;
                    lv.Enabled = !busy; force.Enabled = !busy; backupDrv.Enabled = !busy;
                };
                // 枚举/卸载进行中拦截关窗（X/Alt+F4/Esc 都走 FormClosing），
                // 否则 worker 回调写已释放控件、驱动删一半不知结果
                f.FormClosing += delegate(object sender, FormClosingEventArgs e)
                {
                    if (!busy) return;
                    e.Cancel = true;
                    status.Text = "任务进行中，完成后才能关闭此窗口…";
                };
                bool suppressChecked = false;
                Action updateCheckAll = delegate
                {
                    bool all = lv.Items.Count > 0;
                    foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                    checkAll.Text = all ? "取消" : "全选";
                };
                checkAll.Click += delegate
                {
                    if (busy) return;
                    bool all = lv.Items.Count > 0;
                    foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                    // 批量勾选抑制逐项 ItemChecked 全表扫描（O(n²)）
                    suppressChecked = true;
                    lv.BeginUpdate();
                    try
                    {
                        foreach (ListViewItem li in lv.Items)
                            if (li.Checked != !all) li.Checked = !all;
                    }
                    finally { lv.EndUpdate(); suppressChecked = false; }
                    updateCheckAll();
                };
                lv.ItemChecked += delegate { if (!suppressChecked) updateCheckAll(); };
                checkOld.Click += delegate
                {
                    if (busy) return;
                    // 同一驱动（原始名+厂商+类别）多个版本：保留最新版，勾选其余旧版
                    Dictionary<string, DriverPkg> newest = new Dictionary<string, DriverPkg>();
                    foreach (ListViewItem li in lv.Items)
                    {
                        DriverPkg d = li.Tag as DriverPkg;
                        if (d == null) continue;
                        string k = (d.Original ?? "") + "|" + (d.Provider ?? "") + "|" + (d.ClassName ?? "");
                        DriverPkg cur;
                        if (!newest.TryGetValue(k, out cur)
                            || CompareDriverVersion(d.Version, cur.Version) > 0)
                            newest[k] = d;
                    }
                    int n = 0;
                    suppressChecked = true;
                    lv.BeginUpdate();
                    try
                    {
                        foreach (ListViewItem li in lv.Items)
                        {
                            DriverPkg d = li.Tag as DriverPkg;
                            if (d == null) { li.Checked = false; continue; }
                            string k = (d.Original ?? "") + "|" + (d.Provider ?? "") + "|" + (d.ClassName ?? "");
                            // 只勾严格更旧的：同版本可能是不同架构
                            // （x64/x86 同名同版），自动勾删会删错一份
                            li.Checked = newest[k] != d
                                && CompareDriverVersion(d.Version, newest[k].Version) < 0;
                            if (li.Checked) n++;
                        }
                    }
                    finally { lv.EndUpdate(); suppressChecked = false; }
                    updateCheckAll();
                    status.Text = n > 0
                        ? "已勾选 " + n + " 个旧版本驱动（每组保留最新版）。确认后点「卸载所选」。"
                        : "没有发现同驱动的旧版本。";
                };

                Action doRefresh = null;
                doRefresh = delegate
                {
                    if (busy) return;
                    if (!TryBeginLongTask("驱动列表读取"))
                    {
                        status.Text = "已有任务进行中，未读取驱动列表。";
                        return;
                    }
                    busy = true; setBusy();
                    status.Text = "读取驱动列表中（pnputil /enum-drivers）…";
                    Thread th = new Thread(delegate()
                    {
                        string outText = "";
                        int code = -1, filtered = 0;
                        List<DriverPkg> pkgs = new List<DriverPkg>();
                        try
                        {
                            code = Runner.Run("\"%SystemRoot%\\System32\\pnputil.exe\" /enum-drivers", out outText, 120);
                            pkgs = ParseDriverPackages(outText, out filtered);
                            Logger.Log("驱动卸载枚举：第三方 " + pkgs.Count + " 个，隐藏系统/Microsoft "
                                + filtered + " 个，退出码 " + code);
                        }
                        catch (Exception ex)
                        {
                            outText = ex.Message;
                            Logger.Log("驱动卸载枚举异常: " + ex.Message);
                        }
                        finally
                        {
                            try
                            {
                                f.BeginInvoke((MethodInvoker)delegate
                                {
                                    try
                                    {
                                        if (code == 0 && pkgs.Count == 0 && filtered == 0
                                            && (outText ?? "").IndexOf("oem", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            status.Text = "驱动列表解析失败（输出格式无法识别），列表保留上次结果，见下方输出。";
                                            log.Text = outText ?? "";
                                        }
                                        else if (code == 0)
                                        {
                                            lv.BeginUpdate();
                                            try
                                            {
                                                lv.Items.Clear();
                                                lv.Groups.Clear();
                                                Dictionary<string, ListViewGroup> groups =
                                                    new Dictionary<string, ListViewGroup>();
                                                foreach (DriverPkg d in pkgs)
                                                {
                                                    string cat = DriverCategory(d.ClassName);
                                                    ListViewGroup grp;
                                                    if (!groups.TryGetValue(cat, out grp))
                                                    {
                                                        grp = new ListViewGroup(cat);
                                                        groups[cat] = grp;
                                                        lv.Groups.Add(grp);
                                                    }
                                                    ListViewItem li = new ListViewItem(d.Original ?? "");
                                                    li.Group = grp;
                                                    li.SubItems.Add(d.Provider ?? "");
                                                    li.SubItems.Add(cat);
                                                    li.SubItems.Add(d.Version ?? "");
                                                    li.SubItems.Add(d.Published ?? "");
                                                    li.Tag = d;
                                                    lv.Items.Add(li);
                                                }
                                            }
                                            finally { lv.EndUpdate(); }
                                            updateCheckAll();
                                            status.Text = "共 " + pkgs.Count + " 个第三方驱动（已隐藏系统/Microsoft 驱动 "
                                                + filtered + " 个）。勾选要卸载的驱动。";
                                        }
                                        else
                                        {
                                            // 读取失败保留旧列表，不清空冒充「没有驱动」
                                            status.Text = "读取失败，退出码 " + code + "，列表保留上次结果，见下方输出。";
                                            log.Text = outText ?? "";
                                        }
                                    }
                                    finally { busy = false; setBusy(); EndLongTask(); }
                                });
                            }
                            catch (Exception ex) { Logger.Log("驱动枚举回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                        }
                    });
                    th.IsBackground = true; th.Start();
                };
                refresh.Click += delegate { doRefresh(); };

                uninstall.Click += delegate
                {
                    if (busy) return;
                    List<DriverPkg> sel = new List<DriverPkg>();
                    foreach (ListViewItem li in lv.Items)
                        if (li.Checked && li.Tag is DriverPkg) sel.Add((DriverPkg)li.Tag);
                    if (sel.Count == 0)
                    {
                        MessageBox.Show(f, "先勾选要卸载的驱动。", "驱动卸载",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    StringBuilder confirm = new StringBuilder();
                    confirm.AppendLine("将卸载以下 " + sel.Count + " 个第三方驱动包：");
                    confirm.AppendLine();
                    for (int i = 0; i < sel.Count && i < 30; i++)
                        confirm.AppendLine("· " + sel[i].Original + "（" + sel[i].Provider
                            + "，" + sel[i].Published + "）");
                    if (sel.Count > 30) confirm.AppendLine("· …等共 " + sel.Count + " 个");
                    confirm.AppendLine();
                    confirm.AppendLine("删除后对应设备可能无法工作，需重装驱动才能恢复；"
                        + "正在使用的驱动默认会删除失败。");
                    if (force.Checked)
                        confirm.AppendLine("已勾选强制删除（/force）：正在使用的驱动也会被删，风险更高。");
                    confirm.AppendLine("建议先建系统还原点。确定卸载？");
                    if (MessageBox.Show(f, confirm.ToString(), "驱动卸载",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return;

                    bool useForce = force.Checked;
                    bool useBackup = backupDrv.Checked;
                    if (!TryBeginLongTask("驱动卸载")) return;
                    busy = true; setBusy();
                    status.Text = "卸载中…";
                    Logger.Log("驱动卸载开始，共 " + sel.Count + " 个"
                        + (useForce ? "（强制 /force）" : ""));
                    Thread th = new Thread(delegate()
                    {
                        StringBuilder sb = new StringBuilder();
                        sb.AppendLine("=== 驱动卸载（pnputil /delete-driver /uninstall"
                            + (useForce ? " /force" : "") + "）===");
                        int ok = 0, fail = 0; bool reboot = false;
                        try
                        {
                        string backupDir = null;
                        bool backupDirFailed = false;
                        if (useBackup)
                        {
                            try
                            {
                                backupDir = Path.Combine(Path.GetDirectoryName(AppPaths.BackupDir),
                                    "DriverBackup", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                                Directory.CreateDirectory(backupDir);
                                sb.AppendLine("驱动备份目录：" + backupDir);
                            }
                            catch (Exception ex)
                            {
                                backupDir = null; backupDirFailed = true;
                                sb.AppendLine("创建驱动备份目录失败（跳过全部卸载）：" + ex.Message);
                            }
                        }
                        for (int i = 0; i < sel.Count; i++)
                        {
                            DriverPkg d = sel[i];
                            if (useBackup && backupDirFailed)
                            {
                                fail++;
                                sb.AppendLine("跳过（备份目录创建失败）" + d.Published + " " + d.Original);
                                continue;
                            }
                            if (backupDir != null)
                            {
                                string bout;
                                int bcode = Runner.Run("\"%SystemRoot%\\System32\\pnputil.exe\" /export-driver " + d.Published
                                    + " \"" + backupDir + "\"", out bout, 180);
                                sb.AppendLine((bcode == 0 ? "已备份 " : "备份失败（退出码 " + bcode + "），跳过卸载 ")
                                    + d.Published + " " + d.Original);
                                Logger.Log("驱动备份 " + d.Published + " 退出码 " + bcode + " -> " + backupDir);
                                if (bcode != 0) { fail++; continue; }
                            }
                            string cmd = "\"%SystemRoot%\\System32\\pnputil.exe\" /delete-driver " + d.Published
                                + " /uninstall" + (useForce ? " /force" : "");
                            string outText;
                            int code = Runner.Run(cmd, out outText, 180);
                            bool success = code == 0 || code == 3010;
                            if (code == 3010) reboot = true;
                            if (success) ok++; else fail++;
                            sb.AppendLine((success ? "成功 " : "失败（退出码 " + code + "）")
                                + d.Original + "（" + d.Provider + "，" + d.Published + "）");
                            if (!string.IsNullOrEmpty(outText))
                                sb.AppendLine("  " + outText.Replace("\r\n", "\n").Replace("\n", "\r\n  "));
                            Logger.Log("驱动卸载" + (success ? "成功 " : "失败 ")
                                + d.Published + " " + d.Original + " 退出码 " + code);
                            int done = i + 1, ok2 = ok, fail2 = fail;
                            string snap = sb.ToString();
                            try
                            {
                                f.BeginInvoke((MethodInvoker)delegate
                                {
                                    status.Text = "卸载中 " + done + " / " + sel.Count
                                        + "（成功 " + ok2 + "，失败 " + fail2 + "）";
                                    log.Text = snap;
                                    log.SelectionStart = log.Text.Length;
                                    log.ScrollToCaret();
                                });
                            }
                            catch { }
                        }
                        }
                        catch (Exception ex)
                        {
                            fail = sel.Count - ok;
                            sb.AppendLine("驱动卸载异常中断：" + ex.Message);
                            Logger.Log("驱动卸载异常: " + ex.Message);
                        }
                        finally
                        {
                            string summary = "驱动卸载完成：成功 " + ok + " 个，失败 " + fail
                                + " 个，共 " + sel.Count + " 个。"
                                + (reboot ? "有驱动需要重启后完全移除。" : "")
                                + (fail > 0 ? "失败多为驱动正在使用，可关掉相关设备/程序后重试，或勾选强制删除。" : "");
                            sb.AppendLine();
                            sb.AppendLine(summary);
                            Logger.Log("驱动卸载结果 " + summary);
                            string finalText = sb.ToString();
                            try
                            {
                                f.BeginInvoke((MethodInvoker)delegate
                                {
                                    try
                                    {
                                        log.Text = finalText;
                                        log.SelectionStart = log.Text.Length;
                                        log.ScrollToCaret();
                                        status.Text = summary;
                                        mainStatus.Text = summary;
                                        mainOutput.Text = finalText;
                                    }
                                    finally { busy = false; setBusy(); EndLongTask(); }
                                    if (ok > 0)
                                        MarkRestartPending(reboot
                                            ? "驱动卸载完成，有驱动需要重启后完全移除。"
                                            : "驱动卸载完成。注销或重启后完全生效。");
                                    // 释放全局锁后再刷新列表（刷新会重新占锁）
                                    doRefresh();
                                });
                            }
                            catch (Exception ex) { Logger.Log("驱动卸载回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                        }
                    });
                    th.IsBackground = true; th.Start();
                };

                MintTheme.Apply(f);
                layout();
                f.Shown += delegate { doRefresh(); };
                f.ShowDialog(this);
            }
        }

        // ---------- 垃圾清理（扫描后确认） ----------
        class CleanCat
        {
            public string Name, Note;
            public string[] Paths;
            public bool DefaultCheck, IsDns, IsSearch, IsRecycle;
            public bool Scanned;
            public long ScannedBytes;
            public int ScanErrors; // 无法读取的目录数：>0 时数字只是下限，未确认干净
            public CleanCat(string n, string note, bool def, params string[] paths)
            { Name = n; Note = note; DefaultCheck = def; Paths = paths; }
        }

        // 回收站先用系统接口清空；接口失败（HRESULT 非 0，如
        // 0x8000FFFF）或仍有残留时兜底逐文件删 $Recycle.Bin 内容
        // （保留 desktop.ini 元数据），删后回读如实报残留。
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        static string[] ExpandPaths(string[] raw)
        {
            return ExpandPaths(raw, null);
        }
        // 通配展开失败（目录无权限等）记 errors，不吞成「没有文件」
        // 清理路径安全闸：环境变量被改（如 TEMP 指向文档目录）时
        // 展开结果可能是个人目录/盘根/系统目录，绝不扫描删除。
        static bool IsSafeCleanPath(string p)
        {
            try
            {
                if (string.IsNullOrEmpty(p)) return false;
                string full = Path.GetFullPath(p).TrimEnd('\\');
                if (full.Length <= 3) return false; // 盘根
                foreach (string bad in new string[] {
                    DesktopProfile(),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) })
                {
                    if (string.IsNullOrEmpty(bad)) continue;
                    string b = bad.TrimEnd('\\');
                    if (string.Equals(full, b, StringComparison.OrdinalIgnoreCase))
                        return false;
                    // 个人已知文件夹本身（文档/桌面/下载等）不清理
                    if (string.Equals(Path.GetDirectoryName(full), b,
                        StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(b, Environment.GetFolderPath(
                                Environment.SpecialFolder.UserProfile).TrimEnd('\\'),
                                StringComparison.OrdinalIgnoreCase)
                            || string.Equals(b, DesktopProfile().TrimEnd('\\'),
                                StringComparison.OrdinalIgnoreCase)))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }
        // 提权账户与桌面用户不同时，%TEMP%/%LocalAppData% 等环境变量
        // 指向管理员自己，清理/残留扫描会清错人。按桌面用户 SID 的
        // ProfileImagePath 与其 Environment 键解析用户级变量，
        // 系统级变量（%SystemRoot% 等）仍走环境展开。
        static string DesktopProfile()
        {
            return CmdState.DesktopProfilePath().TrimEnd('\\');
        }
        static string DesktopLocalAppData()
        {
            string p = DesktopProfile();
            return string.IsNullOrEmpty(p)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : Path.Combine(p, @"AppData\Local");
        }
        static string DesktopAppData()
        {
            string p = DesktopProfile();
            return string.IsNullOrEmpty(p)
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : Path.Combine(p, @"AppData\Roaming");
        }
        static string ExpandCleanEnv(string r)
        {
            if (Reg.Sys == null || string.IsNullOrEmpty(Reg.Sys.UserSid)
                || Reg.Sys.UserSid == Reg.Sys.CurrentSid)
                return Environment.ExpandEnvironmentVariables(r);
            string profile = DesktopProfile();
            string temp = null;
            try
            {
                temp = Reg.Read(new RegEntry("HKCU", "Environment",
                    "TEMP", "STRING", null, null));
            }
            catch { }
            if (string.IsNullOrEmpty(temp))
                temp = Path.Combine(DesktopLocalAppData(), "Temp");
            else
                temp = temp.Replace("%USERPROFILE%", profile);
            string p = r
                .Replace("%TEMP%", temp).Replace("%TMP%", temp)
                .Replace("%LocalAppData%", DesktopLocalAppData())
                .Replace("%AppData%", DesktopAppData())
                .Replace("%UserProfile%", profile);
            return Environment.ExpandEnvironmentVariables(p);
        }
        static string[] ExpandPaths(string[] raw, List<string> errors)
        {
            List<string> list = new List<string>();
            foreach (string r in raw)
            {
                string p = ExpandCleanEnv(r);
                string checkPath = p.IndexOf('*') >= 0 ? Path.GetDirectoryName(p) : p;
                if (!IsSafeCleanPath(checkPath))
                {
                    if (errors != null)
                        errors.Add("清理路径不安全已跳过（环境变量可能被改）：" + p);
                    continue;
                }
                if (p.IndexOf('*') >= 0)
                {
                    try
                    {
                        string dir = Path.GetDirectoryName(p);
                        string pat = Path.GetFileName(p);
                        if (LongIsDirectory(dir) && IsReparse(dir))
                        {
                            if (errors != null)
                                errors.Add("通配目录是链接目录，未跟随：" + dir);
                        }
                        else if (LongIsDirectory(dir))
                        {
                            Win32FindData fd;
                            IntPtr h = FindFirstFileW(ToLongPath(dir) + "\\" + pat, out fd);
                            if (h != new IntPtr(-1))
                            {
                                try
                                {
                                    do
                                    {
                                        if ((fd.dwFileAttributes & 0x10) == 0
                                            && fd.cFileName != "." && fd.cFileName != "..")
                                            list.Add(dir + "\\" + fd.cFileName);
                                    } while (FindNextFileW(h, out fd));
                                }
                                finally { FindClose(h); }
                            }
                            else
                            {
                                int err = Marshal.GetLastWin32Error();
                                if (err != 2 && err != 3 && errors != null)
                                    errors.Add("无法展开 " + p + "：Win32 错误 " + err);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (errors != null) errors.Add("无法展开 " + p + "：" + ex.Message);
                    }
                }
                else list.Add(p);
            }
            return list.ToArray();
        }

        // 逐目录扫描：读不了的目录记 errors 继续其余目录，
        // 调用方据 errors 标注「未确认干净」，不把下限当确切值。
        // 路径不存在不算错误（该分类本机没有，如未装浏览器）。
        static void ScanPath(string path, ref int files, ref long bytes,
            List<string> errors, Action<int> onProgress)
        {
            ScanPath(path, ref files, ref bytes, errors, onProgress, null);
        }
        // links 非空（迁移预检）：链接跳过收集不计错误，同枚举口径。
        static void ScanPath(string path, ref int files, ref long bytes,
            List<string> errors, Action<int> onProgress, List<string> links)
        {
            try
            {
                if (LongExists(path) && !LongIsDirectory(path))
                {
                    files++;
                    try { bytes += LongFileSize(path); }
                    catch (Exception ex)
                    { if (errors != null) errors.Add("无法读取大小 " + path + "：" + ex.Message); }
                    return;
                }
                if (!LongIsDirectory(path)) return;
                List<string> found = EnumerateFilesRecursive(path, errors, onProgress, links);
                foreach (string fp in found)
                {
                    files++;
                    try { bytes += LongFileSize(fp); }
                    catch (Exception ex)
                    { if (errors != null) errors.Add("无法读取大小 " + fp + "：" + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                if (errors != null) errors.Add("扫描失败 " + path + "：" + ex.Message);
            }
        }
        static void ScanPath(string path, ref int files, ref long bytes, List<string> errors)
        {
            ScanPath(path, ref files, ref bytes, errors, null);
        }

        // 回收站残留回读：desktop.ini 是元数据，清空后仍在不算残留；
        // 其余文件数 + 总大小（长路径枚举/大小）。
        static int CountRecycleRemain(string[] roots, out long remainBytes,
            List<string> errors)
        {
            remainBytes = 0;
            int remain = 0;
            foreach (string p in roots)
            {
                if (!LongIsDirectory(p)) continue;
                foreach (string fp in EnumerateFilesRecursive(p, errors))
                {
                    if (string.Equals(Path.GetFileName(fp), "desktop.ini",
                        StringComparison.OrdinalIgnoreCase)) continue;
                    remain++;
                    try { remainBytes += LongFileSize(fp); }
                    catch (Exception ex)
                    { if (errors != null) errors.Add("无法读取大小 " + fp + "：" + ex.Message); }
                }
            }
            return remain;
        }
        // SHEmptyRecycleBin 失败兜底：逐文件删各盘 $Recycle.Bin 内容
        // （$I/$R 文件，长路径删除；保留 desktop.ini），再删空的
        // SID 子目录（根目录保留）。占用/拒绝计跳过，其余计失败，
        // 只回首例错误供聚合日志，不逐文件刷。
        static void FallbackEmptyRecycle(string[] roots, out int deleted,
            out int skipped, out int failed, out string firstError)
        {
            deleted = 0; skipped = 0; failed = 0; firstError = null;
            foreach (string p in roots)
            {
                if (!LongIsDirectory(p)) continue;
                List<string> enumErrors = new List<string>();
                foreach (string fp in EnumerateFilesRecursive(p, enumErrors))
                {
                    if (string.Equals(Path.GetFileName(fp), "desktop.ini",
                        StringComparison.OrdinalIgnoreCase)) continue;
                    int err = DeleteFileLong(fp);
                    if (err == 0) deleted++;
                    else
                    {
                        if (err == 5 || err == 32 || err == 33) skipped++;
                        else failed++;
                        if (firstError == null)
                            firstError = fp + " Win32 错误 " + err;
                    }
                }
                if (enumErrors.Count > 0)
                {
                    skipped += enumErrors.Count;
                    if (firstError == null) firstError = enumErrors[0];
                }
                // 空子目录自深到浅删（非空 RemoveDirectory 自动失败，不强删）
                List<string> dirs = new List<string>();
                Stack<string> stack = new Stack<string>();
                stack.Push(StripLongPath(p).TrimEnd('\\'));
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    Win32FindData fd;
                    IntPtr h = FindFirstFileW(ToLongPath(dir) + @"\*", out fd);
                    if (h == new IntPtr(-1)) continue;
                    try
                    {
                        do
                        {
                            if ((fd.dwFileAttributes & 0x10) != 0
                                && (fd.dwFileAttributes & 0x400) == 0
                                && fd.cFileName != "." && fd.cFileName != "..")
                            {
                                string sub = dir + "\\" + fd.cFileName;
                                dirs.Add(sub);
                                stack.Push(sub);
                            }
                        } while (FindNextFileW(h, out fd));
                    }
                    finally { FindClose(h); }
                }
                dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                foreach (string d in dirs) RemoveDirLong(d);
            }
        }

        void BuildCleanPage()
        {
            content.Controls.Add(MakeLabel("垃圾清理", 24, 20, 16, true));
            Label desc = MakeLabel("先扫描看分类/文件数/预计可释放空间（只算勾选分类），勾选后点清理。默认不删下载目录、个人文档、密码、登录凭据、Cookie、系统还原点。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 28;
            content.Controls.Add(desc);
            List<CleanCat> cats = new List<CleanCat>();
            cats.Add(new CleanCat("用户临时文件", "%TEMP%", true, @"%TEMP%"));
            cats.Add(new CleanCat("Windows 临时文件", @"C:\Windows\Temp", true, @"%SystemRoot%\Temp"));
            cats.Add(new CleanCat("缩略图/图标缓存", "资源管理器缓存，自动重建", true,
                @"%LocalAppData%\Microsoft\Windows\Explorer\thumbcache_*.db",
                @"%LocalAppData%\Microsoft\Windows\Explorer\iconcache_*.db"));
            CleanCat dns = new CleanCat("DNS 缓存", "清空解析缓存，无文件大小", true);
            dns.IsDns = true; cats.Add(dns);
            List<string> recycle = new List<string>();
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try { if (di.IsReady) recycle.Add(Path.Combine(di.RootDirectory.FullName, "$Recycle.Bin")); }
                catch { }
            }
            CleanCat recycleCat = new CleanCat("回收站",
                "经 SHEmptyRecycleBin 清空全部磁盘回收站，删除不可恢复", false, recycle.ToArray());
            recycleCat.IsRecycle = true; cats.Add(recycleCat);
            cats.Add(new CleanCat("更新下载缓存", "SoftwareDistribution\\Download", true,
                @"%SystemRoot%\SoftwareDistribution\Download"));
            cats.Add(new CleanCat("传递优化缓存", "DeliveryOptimization", true,
                @"%SystemRoot%\SoftwareDistribution\DeliveryOptimization"));
            cats.Add(new CleanCat("过期日志", "Windows\\Logs 与崩溃转储/WER", true,
                @"%SystemRoot%\Logs", @"%SystemRoot%\Minidump",
                @"%ProgramData%\Microsoft\Windows\WER"));
            CleanCat search = new CleanCat("搜索缓存", "Windows Search 索引缓存，清理后自动重建索引（重建期间搜索变慢）", false,
                @"%ProgramData%\Microsoft\Search\Data\Applications\Windows");
            search.IsSearch = true; cats.Add(search);
            cats.Add(new CleanCat("浏览器缓存（可选）", "Edge/Chrome 缓存，不删 Cookie/密码/收藏，先关浏览器", false,
                @"%LocalAppData%\Microsoft\Edge\User Data\Default\Cache",
                @"%LocalAppData%\Microsoft\Edge\User Data\Default\Code Cache",
                @"%LocalAppData%\Google\Chrome\User Data\Default\Cache",
                @"%LocalAppData%\Google\Chrome\User Data\Default\Code Cache"));
            cats.Add(new CleanCat("应用临时缓存（可选）", "DirectX/字体缓存等，自动重建", false,
                @"%LocalAppData%\D3DSCache", @"%LocalAppData%\NVIDIA\DXCache"));

            ListView lv = new ListView();
            lv.Location = new Point(24, 92); lv.Width = 940; lv.Height = 380;
            lv.View = View.Details; lv.CheckBoxes = true; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Columns.Add("分类", 220);
            lv.Columns.Add("文件数", 110);
            lv.Columns.Add("预计可释放", 150);
            lv.Columns.Add("说明", 460);
            content.Controls.Add(lv);
            foreach (CleanCat c in cats)
            {
                ListViewItem li = new ListViewItem(c.Name);
                li.SubItems.Add("未扫描"); li.SubItems.Add("-"); li.SubItems.Add(c.Note);
                li.Tag = c; li.Checked = c.DefaultCheck;
                lv.Items.Add(li);
            }
            Label status = MakeLabel("点「扫描」统计大小。", 24, 560, 10, false);
            status.AutoSize = false; status.Height = 22;
            status.Width = 940; content.Controls.Add(status);
            MintProgressBar bar = new MintProgressBar();
            bar.Location = new Point(24, 530); bar.Width = 940; bar.Height = 20;
            content.Controls.Add(bar);

            Button scan = MakeButton("扫描", 0, 484);
            Button clean = MakeButton("清理所选", 0, 484);
            clean.BackColor = Color.FromArgb(0, 120, 110); clean.ForeColor = Color.White;
            Button checkAll = MakeButton("全选", 0, 484);

            // 预计可释放只算勾选且已扫描的分类
            bool busy = false;
            Func<long> checkedBytes = delegate
            {
                long sum = 0;
                foreach (ListViewItem li in lv.Items)
                {
                    CleanCat c = (CleanCat)li.Tag;
                    if (li.Checked && c.Scanned) sum += c.ScannedBytes;
                }
                return sum;
            };
            Action updateEstimate = delegate
            {
                bool any = false;
                foreach (CleanCat c in cats) if (c.Scanned) any = true;
                if (any && !busy)
                {
                    int scanErr = 0;
                    foreach (CleanCat c in cats) scanErr += c.ScanErrors;
                    status.Text = "预计可释放（已勾选分类）约 " + FormatBytes(checkedBytes())
                        + (scanErr > 0 ? "（另有 " + scanErr + " 处无法读取，实际可能更多，未确认干净）" : "")
                        + "。勾选要清理的分类后点「清理所选」。";
                }
            };
            Action updateCheckAll = delegate
            {
                bool all = lv.Items.Count > 0;
                foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                checkAll.Text = all ? "取消" : "全选";
            };
            checkAll.Click += delegate
            {
                if (busy) return;
                bool all = lv.Items.Count > 0;
                foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                foreach (ListViewItem li in lv.Items) li.Checked = !all;
                updateCheckAll();
                updateEstimate();
            };
            lv.ItemChecked += delegate { updateCheckAll(); updateEstimate(); };
            updateCheckAll();
            content.Controls.Add(scan); content.Controls.Add(clean); content.Controls.Add(checkAll);

            // 随容器宽高重排：最小窗口不截断；三按钮整组靠右间距 12
            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                int lvH = Math.Max(140, ch - 92 - 40 - 28 - 26 - 16);
                lv.Location = new Point(24, 92);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[3].Width = Math.Max(120, inner - 220 - 110 - 150);
                int y = 92 + lvH + 8;
                RightAlignButtons(24 + inner, y, checkAll, scan, clean);
                y += 40;
                bar.Location = new Point(24, y); bar.Width = inner;
                y += 28;
                status.Location = new Point(24, y); status.Width = inner;
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();

            // 进度 UI 节流：枚举/删除逐文件回调只合并到 150ms 刷一次，
            // pct 单调不回退；每任务开始先复位 0，不沿用上次的 100。
            DateTime lastCleanUi = DateTime.MinValue;
            int lastCleanPct = 0;
            Action<string, int, bool> showCleanProgress = delegate(string text, int pct, bool force)
            {
                if (pct > lastCleanPct) lastCleanPct = pct;
                if (!force && (DateTime.Now - lastCleanUi).TotalMilliseconds < 150) return;
                lastCleanUi = DateTime.Now;
                int p2 = Math.Max(0, Math.Min(100, lastCleanPct));
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (bar.IsDisposed) return;
                        bar.Value = p2;
                        status.Text = text;
                    });
                }
                catch { }
            };
            Action resetCleanProgress = delegate
            {
                lastCleanPct = 0;
                lastCleanUi = DateTime.MinValue;
                bar.Value = 0;
            };

            scan.Click += delegate
            {
                if (busy) return;
                if (!TryBeginLongTask("垃圾清理扫描")) return;
                busy = true;
                scan.Enabled = false; clean.Enabled = false; checkAll.Enabled = false; lv.Enabled = false;
                resetCleanProgress();
                status.Text = "扫描中…";
                Thread th = new Thread(delegate()
                {
                    int totalScanErrors = 0;
                    string scanFatal = null;
                    try
                    {
                        for (int i = 0; i < cats.Count; i++)
                        {
                            CleanCat c = cats[i];
                            int files = 0; long bytes = 0;
                            List<string> errors = new List<string>();
                            int catIdx = i;
                            if (!c.IsDns)
                                foreach (string p in ExpandPaths(c.Paths, errors))
                                    ScanPath(p, ref files, ref bytes, errors,
                                        delegate(int n)
                                        {
                                            showCleanProgress("扫描中：" + c.Name
                                                + "（已数 " + n + " 个文件）",
                                                catIdx * 100 / cats.Count, false);
                                        });
                            c.Scanned = true; c.ScannedBytes = bytes;
                            c.ScanErrors = errors.Count;
                            totalScanErrors += errors.Count;
                            LogAggregated("垃圾扫描无法读取 " + c.Name, errors);
                            int idx = i, f2 = files, e2 = errors.Count; long b2 = bytes;
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                {
                                    if (lv.IsDisposed) return;
                                    lv.Items[idx].SubItems[1].Text = c.IsDns ? "-"
                                        : f2.ToString() + (e2 > 0 ? "（" + e2 + " 处无法读取）" : "");
                                    lv.Items[idx].SubItems[2].Text = c.IsDns ? "-"
                                        : (e2 > 0 ? "≥" : "") + FormatBytes(b2);
                                });
                            }
                            catch { }
                            showCleanProgress("扫描中：" + c.Name
                                + (errors.Count > 0 ? "（" + errors.Count + " 处无法读取）" : ""),
                                (i + 1) * 100 / cats.Count, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        scanFatal = ex.Message;
                        Logger.Log("垃圾扫描异常: " + ex.Message);
                    }
                    finally
                    {
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                try
                                {
                                    if (scanFatal != null)
                                        status.Text = "扫描失败：" + scanFatal;
                                    else
                                    {
                                        bar.Value = 100;
                                        busy = false; // updateEstimate 查 busy，先清再算
                                        updateEstimate();
                                        if (totalScanErrors > 0)
                                            status.Text += " 扫描有 " + totalScanErrors + " 处无法读取。";
                                    }
                                }
                                finally
                                {
                                    busy = false;
                                    scan.Enabled = true; clean.Enabled = true;
                                    checkAll.Enabled = true; lv.Enabled = true;
                                    EndLongTask();
                                }
                            });
                        }
                        catch (Exception ex) { Logger.Log("垃圾扫描回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                    }
                });
                th.IsBackground = true; th.Start();
            };

            clean.Click += delegate
            {
                if (busy) { status.Text = "正在扫描/清理中，等完成后再点清理。"; return; }
                List<CleanCat> sel = new List<CleanCat>();
                foreach (ListViewItem li in lv.Items) if (li.Checked) sel.Add((CleanCat)li.Tag);
                if (sel.Count == 0) { MessageBox.Show("先勾选要清理的分类。", "WinTune"); return; }
                bool anyUnscanned = false;
                foreach (CleanCat c0 in sel) if (!c0.Scanned && !c0.IsDns) anyUnscanned = true;
                if (MessageBox.Show("清理所选 " + sel.Count + " 个分类（"
                    + (anyUnscanned ? "尚未扫描，预计释放未知"
                        : "预计可释放约 " + FormatBytes(checkedBytes()))
                    + "，只算勾选分类）？占用/权限不足的文件自动跳过。",
                    "确认清理", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!TryBeginLongTask("垃圾清理")) return;
                busy = true;
                scan.Enabled = false; checkAll.Enabled = false; lv.Enabled = false;
                resetCleanProgress();
                status.Text = "清理中…";
                Thread th = new Thread(delegate()
                {
                    int okFiles = 0, skipFiles = 0, failFiles = 0;
                    long freed = 0;
                    List<string> lines = new List<string>();
                    try
                    {
                    for (int i = 0; i < sel.Count; i++)
                    {
                        CleanCat c = sel[i];
                        int ok = 0, skip = 0, fail = 0; long bytes = 0;
                        List<string> notes = new List<string>();
                        int catIdx = i;
                        try
                        {
                        if (c.IsDns)
                        {
                            string output;
                            int code = Runner.Run("\"%SystemRoot%\\System32\\ipconfig.exe\" /flushdns", out output, 60);
                            if (code == 0) ok++;
                            else { fail++; notes.Add("flushdns 退出码 " + code); }
                        }
                        else if (c.IsRecycle)
                        {
                            // SHERB_NOCONFIRMATION|SHERB_NOPROGRESSUI|SHERB_NOSOUND
                            long before = c.ScannedBytes;
                            List<string> beforeErrors = new List<string>();
                            if (!c.Scanned)
                            {
                                int bf = 0;
                                foreach (string p in ExpandPaths(c.Paths, beforeErrors))
                                    ScanPath(p, ref bf, ref before, beforeErrors);
                            }
                            string[] recycleRoots = ExpandPaths(c.Paths, null);
                            int hr = SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
                            long remainB;
                            List<string> remainErrors = new List<string>();
                            int realRemain = CountRecycleRemain(recycleRoots,
                                out remainB, remainErrors);
                            if (hr != 0 || realRemain > 0)
                            {
                                // 接口失败（实测 HRESULT=0x8000FFFF）或报
                                // 成功仍残留：兜底逐文件删 $Recycle.Bin
                                // 内容，删后回读；清干净算成功并注明兜底，
                                // 仍残留如实计失败，不再只报 HRESULT 就停。
                                int fbDel, fbSkip, fbFail;
                                string fbFirst;
                                FallbackEmptyRecycle(recycleRoots,
                                    out fbDel, out fbSkip, out fbFail, out fbFirst);
                                remainErrors = new List<string>();
                                realRemain = CountRecycleRemain(recycleRoots,
                                    out remainB, remainErrors);
                                string fbNote = (hr != 0
                                        ? "SHEmptyRecycleBin 失败 HRESULT=0x" + hr.ToString("X8") + "，"
                                        : "SHEmptyRecycleBin 后仍有残留，")
                                    + "已兜底逐文件删除 " + fbDel + " 个"
                                    + (fbSkip > 0 ? "，跳过 " + fbSkip + " 个" : "")
                                    + (fbFail > 0 ? "，失败 " + fbFail + " 个" : "")
                                    + "，回读残留 " + realRemain + " 个文件"
                                    + (fbFirst != null ? "（例：" + fbFirst + "）" : "");
                                notes.Add(fbNote);
                                Logger.Log("清空回收站 " + fbNote);
                                skip += fbSkip;
                                if (realRemain > 0 || remainErrors.Count > 0)
                                {
                                    fail++;
                                    if (remainErrors.Count > 0)
                                    {
                                        notes.Add("回收站有 " + remainErrors.Count
                                            + " 处无法读取，未确认清空");
                                        LogAggregated("回收站残留回读无法读取", remainErrors);
                                    }
                                }
                                else ok++;
                            }
                            else if (remainErrors.Count > 0)
                            {
                                // 接口报成功但读不了：不报已清空
                                fail++;
                                notes.Add("回收站有 " + remainErrors.Count
                                    + " 处无法读取，未确认清空");
                                LogAggregated("回收站残留回读无法读取", remainErrors);
                            }
                            else ok++;
                            bytes = Math.Max(0, before - remainB);
                        }
                        else
                        {
                            // 先逐目录枚举目标：读不了的目录计跳过并注明，
                            // 不把枚举失败当「已干净」
                            List<string> targets = new List<string>();
                            List<string> enumErrors = new List<string>();
                            foreach (string p in ExpandPaths(c.Paths, enumErrors))
                            {
                                if (LongExists(p) && !LongIsDirectory(p)) targets.Add(p);
                                else if (LongIsDirectory(p))
                                    targets.AddRange(EnumerateFilesRecursive(p, enumErrors,
                                        delegate(int n)
                                        {
                                            showCleanProgress("清理中：" + c.Name
                                                + "（枚举已数 " + n + " 个文件）",
                                                catIdx * 100 / sel.Count, false);
                                        }));
                            }
                            if (enumErrors.Count > 0)
                            {
                                skip += enumErrors.Count;
                                notes.Add(enumErrors.Count + " 处目录无法读取，未确认干净");
                                LogAggregated("垃圾清理枚举无法读取 " + c.Name, enumErrors);
                            }
                            if (targets.Count == 0 && enumErrors.Count == 0)
                                notes.Add("目标不存在或已干净，无文件可删");

                            // 搜索索引被 WSearch 占用：原运行才停、删完 finally
                            // 必重启并回查状态；停/启失败都计失败，不假装处理完
                            bool searchStopped = false;
                            try
                            {
                                if (c.IsSearch && targets.Count > 0)
                                {
                                    string qOut;
                                    Runner.Run("\"%SystemRoot%\\System32\\sc.exe\" query WSearch", out qOut, 30);
                                    bool wasRunning = qOut != null
                                        && (qOut.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0
                                            || qOut.IndexOf("START_PENDING", StringComparison.OrdinalIgnoreCase) >= 0);
                                    if (wasRunning)
                                    {
                                        string stopOut;
                                        int stopCode = Runner.Run("\"%SystemRoot%\\System32\\net.exe\" stop WSearch /y", out stopOut, 120);
                                        if (stopCode == 0) searchStopped = true;
                                        else
                                        {
                                            fail++;
                                            notes.Add("停止 WSearch 失败（退出码 " + stopCode + "），索引文件可能删不掉");
                                            Logger.Log("停止 WSearch 失败 退出码 " + stopCode + " " + stopOut);
                                        }
                                    }
                                }
                                string firstSkip = null;
                                for (int ti = 0; ti < targets.Count; ti++)
                                {
                                    string fp = targets[ti];
                                    long size = 0;
                                    try { size = LongFileSize(fp); } catch { }
                                    // 长路径删除（\\?\ 前缀）：更新下载缓存
                                    // 深层文件不再因 >260 逐个跳过
                                    int delErr = DeleteFileLong(fp);
                                    if (delErr == 0) { ok++; bytes += size; }
                                    else if (delErr == 5 || delErr == 32 || delErr == 33)
                                    {
                                        skip++; // 拒绝访问/占用/锁定
                                        if (firstSkip == null)
                                            firstSkip = fp + " Win32 错误 " + delErr;
                                    }
                                    else
                                    {
                                        fail++;
                                        if (firstSkip == null)
                                            firstSkip = fp + " Win32 错误 " + delErr;
                                    }
                                    if (targets.Count > 0)
                                        showCleanProgress("清理中：" + c.Name + "（" + (ti + 1)
                                            + "/" + targets.Count + "）",
                                            (catIdx * 100 + (ti + 1) * 100 / targets.Count) / sel.Count,
                                            false);
                                }
                                if (firstSkip != null)
                                {
                                    notes.Add("跳过/失败首例：" + firstSkip);
                                    Logger.Log("垃圾清理 " + c.Name
                                        + " 跳过/失败聚合首例：" + firstSkip);
                                }
                            }
                            finally
                            {
                                if (searchStopped)
                                {
                                    string startOut;
                                    int startCode = Runner.Run("\"%SystemRoot%\\System32\\sc.exe\" start WSearch", out startOut, 120);
                                    bool running = false;
                                    for (int w = 0; w < 10 && startCode == 0; w++)
                                    {
                                        string qOut;
                                        Runner.Run("\"%SystemRoot%\\System32\\sc.exe\" query WSearch", out qOut, 30);
                                        if (qOut != null && qOut.IndexOf("RUNNING",
                                            StringComparison.OrdinalIgnoreCase) >= 0)
                                        { running = true; break; }
                                        Thread.Sleep(1000);
                                    }
                                    if (startCode != 0 || !running)
                                    {
                                        fail++;
                                        notes.Add("重启 WSearch 失败（退出码 " + startCode
                                            + "），搜索索引服务未恢复，请手动启动 Windows Search 服务");
                                        Logger.Log("重启 WSearch 失败 退出码 " + startCode + " " + startOut);
                                    }
                                    else Logger.Log("WSearch 已重启并确认运行");
                                }
                            }
                        }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            notes.Add("异常：" + ex.Message);
                            Logger.Log("垃圾清理分类异常 " + c.Name + " : " + ex.Message);
                        }
                        okFiles += ok; skipFiles += skip; failFiles += fail; freed += bytes;
                        // 清理后刷新剩余：剩余扫描同样逐目录计错
                        int remainFiles = 0; long remainBytes = 0;
                        List<string> remainErrs = new List<string>();
                        if (!c.IsDns)
                            foreach (string p in ExpandPaths(c.Paths, remainErrs))
                                ScanPath(p, ref remainFiles, ref remainBytes, remainErrs);
                        c.Scanned = true; c.ScannedBytes = remainBytes;
                        c.ScanErrors = remainErrs.Count;
                        if (remainErrs.Count > 0)
                            notes.Add("剩余量有 " + remainErrs.Count + " 处无法读取，未确认干净");
                        string line = c.Name + "：成功 " + ok + "，跳过 " + skip + "，失败 " + fail
                            + (c.IsDns ? "" : "，释放 " + FormatBytes(bytes)
                                + "，剩余 " + remainFiles + " 个文件/" + FormatBytes(remainBytes))
                            + (notes.Count > 0 ? "；" + string.Join("；", notes.ToArray()) : "");
                        lines.Add(line);
                        Logger.Log("垃圾清理 " + line);
                        int catIdx2 = cats.IndexOf(c);
                        int rf = remainFiles, re = remainErrs.Count; long rb = remainBytes;
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                if (lv.IsDisposed) return;
                                if (catIdx2 >= 0 && catIdx2 < lv.Items.Count)
                                {
                                    lv.Items[catIdx2].SubItems[1].Text = c.IsDns ? "-"
                                        : rf.ToString() + (re > 0 ? "（" + re + " 处无法读取）" : "");
                                    lv.Items[catIdx2].SubItems[2].Text = c.IsDns ? "-"
                                        : (re > 0 ? "≥" : "") + FormatBytes(rb);
                                }
                            });
                        }
                        catch { }
                        showCleanProgress("清理中：" + c.Name, (i + 1) * 100 / sel.Count, true);
                    }
                    }
                    catch (Exception ex)
                    {
                        failFiles++;
                        lines.Add("清理异常中断：" + ex.Message);
                        Logger.Log("垃圾清理异常: " + ex.Message);
                    }
                    finally
                    {
                        string report = string.Join("\r\n", lines.ToArray())
                            + "\r\n合计：成功 " + okFiles + "，跳过 " + skipFiles + "，失败 " + failFiles
                            + "，释放约 " + FormatBytes(freed);
                        Logger.Log("垃圾清理结果：\r\n" + report);
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                try
                                {
                                    bar.Value = 100;
                                    status.Text = "清理完成：成功 " + okFiles + "，跳过 " + skipFiles
                                        + "，失败 " + failFiles + "，释放约 " + FormatBytes(freed)
                                        + "；已刷新列表，已勾选分类剩余约 " + FormatBytes(checkedBytes()) + "。";
                                }
                                finally
                                {
                                    busy = false;
                                    scan.Enabled = true; clean.Enabled = true;
                                    checkAll.Enabled = true; lv.Enabled = true;
                                    EndLongTask();
                                }
                                MessageBox.Show(report, "清理结果");
                                bool nonDns = false;
                                foreach (CleanCat c0 in sel) if (!c0.IsDns) nonDns = true;
                                if (okFiles > 0 && nonDns)
                                    MarkRestartPending("垃圾清理完成。注销或重启后可释放被占用文件的残留。");
                            });
                        }
                        catch (Exception ex) { Logger.Log("垃圾清理回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                    }
                });
                th.IsBackground = true; th.Start();
            };
        }

        // ---------- 启动管理 ----------
        class StartupEntry
        {
            public string Name, Command, Hive, ApprovedPath;
            public bool Enabled;
        }

        int startupLoadFails = 0;
        List<StartupEntry> LoadStartup()
        {
            startupLoadFails = 0;
            List<StartupEntry> list = new List<StartupEntry>();
            string[,] sources = new string[,] {
                { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Run",
                  @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run" },
                { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                  @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run" },
                { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                  @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32" },
            };
            for (int i = 0; i < sources.GetLength(0); i++)
            {
                try
                {
                    using (RegistryKey k = Reg.OpenKey(sources[i, 0], sources[i, 1], false))
                    using (RegistryKey a = Reg.OpenKey(sources[i, 0], sources[i, 2], false))
                    {
                        if (k == null) continue;
                        foreach (string name in k.GetValueNames())
                        {
                            StartupEntry e = new StartupEntry();
                            e.Name = name;
                            e.Command = Convert.ToString(k.GetValue(name));
                            e.Hive = sources[i, 0];
                            e.ApprovedPath = sources[i, 2];
                            e.Enabled = true;
                            try
                            {
                                if (a != null)
                                {
                                    byte[] b = a.GetValue(name) as byte[];
                                    if (b != null && b.Length > 0 && (b[0] & 1) == 1) e.Enabled = false;
                                }
                            }
                            catch { }
                            list.Add(e);
                        }
                    }
                }
                catch { startupLoadFails++; }
            }
            return list;
        }

        void BuildStartupPage()
        {
            content.Controls.Add(MakeLabel("启动管理", 24, 20, 16, true));
            Label desc = MakeLabel("开机自启动程序（注册表 Run 项）。勾选后点禁用/启用，使用系统 StartupApproved 机制，可随时恢复。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 28;
            content.Controls.Add(desc);
            ListView lv = new ListView();
            lv.Location = new Point(24, 92); lv.Width = 940; lv.Height = 420;
            lv.View = View.Details; lv.CheckBoxes = true; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Columns.Add("名称", 220);
            lv.Columns.Add("状态", 80);
            lv.Columns.Add("位置", 90);
            lv.Columns.Add("命令", 550);
            content.Controls.Add(lv);
            Label startupStatus = MakeLabel("", 24, 0, 9.5f, false);
            startupStatus.AutoSize = false; startupStatus.Height = 20;
            content.Controls.Add(startupStatus);

            Action refresh = delegate
            {
                List<ListViewItem> rows = new List<ListViewItem>();
                foreach (StartupEntry e in LoadStartup())
                {
                    ListViewItem li = new ListViewItem(e.Name);
                    li.SubItems.Add(e.Enabled ? "启用" : "已禁用");
                    li.SubItems.Add(e.Hive);
                    li.SubItems.Add(e.Command);
                    li.Tag = e;
                    if (!e.Enabled) li.ForeColor = MintTheme.Muted;
                    rows.Add(li);
                }
                if (rows.Count == 0)
                {
                    ListViewItem li = new ListViewItem("（没有注册表自启动项）");
                    li.SubItems.Add(""); li.SubItems.Add(""); li.SubItems.Add("");
                    rows.Add(li);
                }
                lv.BeginUpdate();
                try
                {
                    lv.Items.Clear();
                    lv.Items.AddRange(rows.ToArray());
                }
                finally { lv.EndUpdate(); }
                startupStatus.Text = startupLoadFails > 0
                    ? "有 " + startupLoadFails + " 处启动项读取失败，列表可能不完整。"
                    : "共 " + rows.Count + " 项。";
            };
            refresh();

            // 写入后回读校验；OpenKey 返回 null 或回读不一致都计失败并明示
            Action<bool> setEnabled = delegate(bool enable)
            {
                if (applying) return;
                int ok = 0, fail = 0, checkedCount = 0;
                List<string> failures = new List<string>();
                foreach (ListViewItem li in lv.Items)
                {
                    if (!li.Checked || li.Tag == null) continue;
                    checkedCount++;
                    StartupEntry e = (StartupEntry)li.Tag;
                    try
                    {
                        byte[] b = new byte[12];
                        b[0] = (byte)(enable ? 2 : 3);
                        using (RegistryKey a = Reg.OpenKey(e.Hive, e.ApprovedPath, true))
                        {
                            if (a == null)
                                throw new Exception("打开 StartupApproved 键失败（返回空，可能权限不足）");
                            a.SetValue(e.Name, b, RegistryValueKind.Binary);
                            byte[] back = a.GetValue(e.Name) as byte[];
                            if (back == null || back.Length == 0 || back[0] != b[0])
                                throw new Exception("回读校验不一致");
                        }
                        Logger.Log((enable ? "启用" : "禁用") + "启动项 " + e.Name);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        failures.Add(e.Name + "：" + ex.Message);
                        Logger.Log("启动项修改失败 " + e.Name + " : " + ex.Message);
                    }
                }
                refresh();
                if (checkedCount == 0) { MessageBox.Show("先勾选启动项。", "WinTune"); return; }
                string msg = (enable ? "已启用 " : "已禁用 ") + ok + " 项"
                    + (enable ? "。" : "，重启后生效。");
                if (fail > 0)
                    msg += "\n失败 " + fail + " 项：\n" + string.Join("\n", failures.ToArray());
                MessageBox.Show(msg, "WinTune");
                if (ok > 0)
                    MarkRestartPending("启动项修改完成。注销或重启后生效。");
            };

            Button disable = MakeButton("禁用所选", 0, 528);
            disable.BackColor = Color.FromArgb(0, 120, 110); disable.ForeColor = Color.White;
            disable.Click += delegate { setEnabled(false); };
            content.Controls.Add(disable);
            Button enableBtn = MakeButton("启用所选", 0, 528);
            enableBtn.Click += delegate { setEnabled(true); };
            content.Controls.Add(enableBtn);
            Button refreshBtn = MakeButton("刷新", 0, 528);
            refreshBtn.Click += delegate { if (!applying) refresh(); };
            content.Controls.Add(refreshBtn);
            Button openFolder = MakeButton("打开启动文件夹", 0, 528);
            openFolder.Click += delegate
            {
                try { System.Diagnostics.Process.Start(SysExePath("explorer.exe"), "shell:startup"); }
                catch (Exception ex) { startupStatus.Text = "打开启动文件夹失败：" + ex.Message; }
            };
            content.Controls.Add(openFolder);

            // 随容器宽高重排：最小窗口不截断；四按钮整组靠右间距 12
            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                int lvH = Math.Max(140, ch - 92 - 40 - 24 - 16);
                lv.Location = new Point(24, 92);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[3].Width = Math.Max(140, inner - 220 - 80 - 90);
                startupStatus.Location = new Point(24, 92 + lvH + 4);
                startupStatus.Width = inner;
                RightAlignButtons(24 + inner, 92 + lvH + 28,
                    disable, enableBtn, refreshBtn, openFolder);
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }





        // ---------- 注册表清理 ----------
        class RegJunk
        {
            public string Category, Name, Detail, Hive, ParentPath, KeyName, ValueName;
            public bool IsValue; // true=删值 false=删整个子键
            public bool DefaultChecked = true; // IFEO 等需人工确认项默认不勾
        }
        // 规范化提取出的路径：\SystemRoot\、System32\ 等相对写法补成完整路径；
        // 无法确定盘符的相对路径返回 null（宁可漏报，不误报删除）
        static string NormalizeExePath(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            p = p.Trim().Trim('"');
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (p.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
                p = p.Substring(4);
            if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                p = win + p.Substring(11);
            else if (p.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase))
                p = win + p.Substring(10);
            else if (p.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
                p = Path.Combine(win, p);
            // 只认盘符路径和 UNC 路径；其余相对写法无法判定存在性，跳过
            if (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '\\') return p;
            if (p.StartsWith(@"\\")) return p;
            return null;
        }
        static string ExtractExePath(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return null;
            string s = Environment.ExpandEnvironmentVariables(cmd.Trim());
            // MuiCache 值名形如 C:\...\app.exe.FriendlyAppName，先剥掉后缀，
            // 否则 .exe 后跟 . 不是分隔符，整串会被误判为文件不存在
            foreach (string suf in new string[] { ".FriendlyAppName", ".ApplicationCompany" })
                if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    s = s.Substring(0, s.Length - suf.Length);
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                return end > 1 ? NormalizeExePath(s.Substring(1, end - 1)) : null;
            }
            // 未加引号且含空格的路径（如 C:\Program Files\...\x.dll）：
            // 按已知扩展名截取完整路径，不能在第一个空格处截断，
            // 否则 C:\Program 会被误判为文件不存在（批量误报）。
            // 扩展名后必须是结尾/空格/引号等分隔符，避免把
            // Windows.System.Profile...dll 里的 .Sys 当扩展名截断误报
            System.Text.RegularExpressions.MatchCollection ms =
                System.Text.RegularExpressions.Regex.Matches(s,
                    @"\.(exe|dll|ocx|cpl|sys|scr|com|bat|cmd|wav|ttf|otf|chm|hlp)(?=$|[\s"",;])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string best = null;
            foreach (System.Text.RegularExpressions.Match m in ms)
            {
                if (m.Index <= 0) continue;
                string cand = NormalizeExePath(s.Substring(0, m.Index + m.Length));
                if (cand == null) continue;
                if (ExistsAlt(cand)) return cand;
                if (best == null) best = cand; // 首个候选是程序本体，后面多为参数路径
            }
            if (best != null) return best;
            // 无已知扩展名：逐段拼空格前缀，取第一个真实存在的；
            // 都不存在则返回整串（调用方以不存在判定，但详情显示完整路径）
            string[] parts = s.Split(' ');
            string acc = "";
            foreach (string part in parts)
            {
                acc = acc.Length == 0 ? part : acc + " " + part;
                if (File.Exists(acc)) return NormalizeExePath(acc);
            }
            return s.Contains("\\") ? NormalizeExePath(s) : null;
        }
        // 文件存在判定：System32/SysWOW64、Program Files/(x86) 互换也算存在，
        // 避免 WOW64 重定向与 32/64 位路径写法差异造成误报
        static bool ExistsAlt(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (File.Exists(path)) return true;
            string[][] swaps = new string[][] {
                new string[] { @"\System32\", @"\SysWOW64\" },
                new string[] { @"\SysWOW64\", @"\System32\" },
                new string[] { @"\Program Files (x86)\", @"\Program Files\" },
                new string[] { @"\Program Files\", @"\Program Files (x86)\" },
            };
            foreach (string[] sw in swaps)
            {
                int idx = path.IndexOf(sw[0], StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string alt = path.Substring(0, idx) + sw[1] + path.Substring(idx + sw[0].Length);
                    if (File.Exists(alt)) return true;
                }
            }
            return false;
        }
        // 失效判定保守闸：程序在移动盘/网络盘/离线盘上时文件
        // 「不存在」只是盘没插/没连，宁可漏报绝不误删注册表项
        // （防火墙放行规则、启动项、服务尤其如此）。
        static bool JunkDriveReady(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || path.StartsWith("\\\\")) return false;
                if (path.Length < 3 || path[1] != ':') return false;
                DriveInfo di = new DriveInfo(path.Substring(0, 2));
                return di.IsReady && di.DriveType == DriveType.Fixed;
            }
            catch { return false; }
        }
        void BuildRegCleanPage()
        {
            content.Controls.Add(MakeLabel("注册表清理", 24, 20, 16, true));
            Label desc = MakeLabel("扫描失效的注册表残留：ActiveX/COM、文件类型、应用程序路径、已安装的程序、帮助文件、历史记录、共享 DLL、字体、防火墙规则、启动程序、声音事件、Windows 服务、右键菜单、映像文件执行等。删除前自动导出 .reg 备份到 WinTuneData\\RegBackup，可双击恢复。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 40;
            content.Controls.Add(desc);
            // 扫描区域分类勾选（默认全选，只扫描勾选的分类）
            string[] regCats = new string[] {
                "ActiveX/COM 组件", "文件类型", "应用程序路径", "已安装的程序",
                "帮助文件", "历史记录列表", "共享的 DLL", "字体", "防火墙规则",
                "启动程序", "声音和应用程序事件", "Windows 服务", "右键菜单项", "映像文件执行" };
            // 7 列 × 2 行等宽网格，上下左右对齐
            TableLayoutPanel catPanel = new TableLayoutPanel();
            catPanel.Location = new Point(24, 94);
            catPanel.ColumnCount = 7; catPanel.RowCount = 2;
            for (int ci = 0; ci < 7; ci++)
                catPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 7));
            catPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            catPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            List<CheckBox> catBoxes = new List<CheckBox>();
            for (int ci = 0; ci < regCats.Length; ci++)
            {
                CheckBox cb = new CheckBox();
                cb.Text = regCats[ci]; cb.Checked = true; cb.AutoSize = false;
                cb.Dock = DockStyle.Fill;
                cb.Font = SharedFont(9f, false);
                cb.Margin = new Padding(0);
                catPanel.Controls.Add(cb, ci % 7, ci / 7);
                catBoxes.Add(cb);
            }
            content.Controls.Add(catPanel);
            ListView lv = new ListView();
            lv.Location = new Point(24, 156); lv.Width = 940; lv.Height = 364;
            lv.View = View.Details; lv.CheckBoxes = true; lv.FullRowSelect = true; lv.GridLines = true;
            lv.ShowGroups = true;
            lv.Columns.Add("名称", 300);
            lv.Columns.Add("问题", 340);
            lv.Columns.Add("注册表位置", 300);
            content.Controls.Add(lv);
            lv.DoubleClick += delegate
            {
                if (lv.SelectedItems.Count == 0) return;
                RegJunk j = lv.SelectedItems[0].Tag as RegJunk;
                if (j == null) return;
                MessageBox.Show(j.Category + "\n" + j.Name + "\n" + j.Detail + "\n"
                    + j.Hive + "\\" + j.ParentPath + "\\" + (j.IsValue ? j.ValueName : j.KeyName),
                    "注册表清理详情", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Label status = MakeLabel("点「扫描」查找失效残留，双击查看完整路径。", 24, 528, 10, false);
            status.AutoSize = false; status.Height = 22;
            content.Controls.Add(status);

            int scanReadFails = 0;
            Func<HashSet<string>, List<RegJunk>> scan = delegate(HashSet<string> wantCats)
            {
                scanReadFails = 0;
                Func<string, bool> want = delegate(string c) { return wantCats.Contains(c); };
                List<RegJunk> list = new List<RegJunk>();
                // 1) 失效卸载项：UninstallString 指向的 exe 不存在且安装目录不存在
                if (want("已安装的程序")) {
                string[][] uninstallRoots = new string[][] {
                    new string[] { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" },
                    new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" },
                    new string[] { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Uninstall" },
                };
                foreach (string[] r in uninstallRoots)
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                        {
                            if (root == null) continue;
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string name = Convert.ToString(k.GetValue("DisplayName"));
                                        string cmd = Convert.ToString(k.GetValue("UninstallString"));
                                        string loc = Convert.ToString(k.GetValue("InstallLocation"));
                                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(cmd)) continue;
                                        string exe = ExtractExePath(cmd);
                                        if (exe == null || !exe.Contains("\\")) continue;
                                        if (exe.ToLowerInvariant().Contains("msiexec")) continue;
                                        if (ExistsAlt(exe)) continue;
                                        if (!JunkDriveReady(exe)) continue;
                                        if (!string.IsNullOrEmpty(loc) && Directory.Exists(loc.Trim().Trim('"'))) continue;
                                        list.Add(new RegJunk { Category = "已安装的程序", Name = name,
                                            Detail = "卸载程序不存在：" + exe, Hive = r[0],
                                            ParentPath = r[1], KeyName = sub, IsValue = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }
                }
                if (want("启动程序")) {
                // 2) 失效自启动项
                string[][] runRoots = new string[][] {
                    new string[] { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Run" },
                    new string[] { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run" },
                    new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" },
                };
                foreach (string[] r in runRoots)
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                        {
                            if (root == null) continue;
                            foreach (string vn in root.GetValueNames())
                            {
                                string cmd = Convert.ToString(root.GetValue(vn));
                                string exe = ExtractExePath(cmd);
                                if (exe == null || !exe.Contains("\\")) continue;
                                if (ExistsAlt(exe) || !JunkDriveReady(exe)) continue;
                                list.Add(new RegJunk { Category = "启动程序", Name = vn,
                                    Detail = "启动文件不存在：" + exe, Hive = r[0],
                                    ParentPath = r[1], ValueName = vn, IsValue = true });
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }
                }
                if (want("共享的 DLL")) {
                // 3) 失效 SharedDLLs
                try
                {
                    using (RegistryKey root = Reg.OpenKey("HKLM",
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", false))
                    {
                        if (root != null)
                            foreach (string vn in root.GetValueNames())
                            {
                                string path = NormalizeExePath(Environment.ExpandEnvironmentVariables(vn));
                                if (path == null || File.Exists(path) || !JunkDriveReady(path)) continue;
                                list.Add(new RegJunk { Category = "共享的 DLL", Name = Path.GetFileName(path),
                                    Detail = "文件不存在：" + path, Hive = "HKLM",
                                    ParentPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs",
                                    ValueName = vn, IsValue = true });
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("应用程序路径")) {
                // 4) 失效 App Paths
                foreach (string hive in new string[] { "HKLM", "HKCU" })
                {
                    string basePath = hive == "HKLM"
                        ? @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"
                        : @"Software\Microsoft\Windows\CurrentVersion\App Paths";
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(hive, basePath, false))
                        {
                            if (root == null) continue;
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string exe = ExtractExePath(Convert.ToString(k.GetValue("")));
                                        if (exe == null || !exe.Contains("\\") || ExistsAlt(exe)
                                            || !JunkDriveReady(exe)) continue;
                                        list.Add(new RegJunk { Category = "应用程序路径", Name = sub,
                                            Detail = "程序不存在：" + exe, Hive = hive,
                                            ParentPath = basePath, KeyName = sub, IsValue = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }

                }
                if (want("ActiveX/COM 组件")) {
                // 5) ActiveX/COM：CLSID 服务器文件不存在
                string[][] clsidRoots = new string[][] {
                    new string[] { "HKLM", @"SOFTWARE\Classes\CLSID" },
                    new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Classes\CLSID" },
                    new string[] { "HKCU", @"Software\Classes\CLSID" },
                };
                foreach (string[] r in clsidRoots)
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                        {
                            if (root == null) continue;
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string exe = null; bool anyServer = false, anyExists = false;
                                        foreach (string srv in new string[] { "InprocServer32", "LocalServer32" })
                                        {
                                            string server = null;
                                            using (RegistryKey sk = k.OpenSubKey(srv))
                                                if (sk != null) server = Convert.ToString(sk.GetValue(""));
                                            string cand = ExtractExePath(server);
                                            if (cand == null || !cand.Contains("\\")) continue;
                                            anyServer = true;
                                            if (exe == null) exe = cand;
                                            if (ExistsAlt(cand)) anyExists = true;
                                        }
                                        if (!anyServer || anyExists || !JunkDriveReady(exe)) continue;
                                        string nm = Convert.ToString(k.GetValue(""));
                                        list.Add(new RegJunk { Category = "ActiveX/COM 组件",
                                            Name = string.IsNullOrEmpty(nm) ? sub : nm,
                                            Detail = "组件文件不存在：" + exe, Hive = r[0],
                                            ParentPath = r[1], KeyName = sub, IsValue = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }
                }
                if (want("文件类型")) {
                // 6) 文件类型：扩展名指向不存在的 ProgId
                try
                {
                    using (RegistryKey root = Reg.OpenKey("HKLM", @"SOFTWARE\Classes", false))
                    {
                        if (root != null)
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                if (!sub.StartsWith(".")) continue;
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string progId = Convert.ToString(k.GetValue(""));
                                        if (string.IsNullOrEmpty(progId) || !SafeNameSegment(progId)) continue;
                                        bool progExists = false;
                                        string[][] classRoots = new string[][] {
                                            new string[] { "HKLM", @"SOFTWARE\Classes" },
                                            new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Classes" },
                                            new string[] { "HKCU", @"Software\Classes" } };
                                        foreach (string[] cr in classRoots)
                                        {
                                            try
                                            {
                                                using (RegistryKey crk = Reg.OpenKey(cr[0], cr[1] + @"\" + progId, false))
                                                    if (crk != null) progExists = true;
                                            }
                                            catch { scanReadFails++; }
                                            if (progExists) break;
                                        }
                                        if (progExists) continue;
                                        using (RegistryKey ow = k.OpenSubKey("OpenWithProgids"))
                                            if (ow != null && ow.GetValueNames().Length > 0) continue;
                                        // 整键还有其它值/子键时只删失效默认值，不删整键
                                        bool otherContent = k.GetValueNames().Length > 1
                                            || k.GetSubKeyNames().Length > 0;
                                        if (otherContent)
                                            list.Add(new RegJunk { Category = "文件类型", Name = sub,
                                                Detail = "关联程序不存在：" + progId + "（只删失效默认值，保留其它内容）",
                                                Hive = "HKLM",
                                                ParentPath = @"SOFTWARE\Classes\" + sub,
                                                ValueName = "", IsValue = true });
                                        else
                                            list.Add(new RegJunk { Category = "文件类型", Name = sub,
                                                Detail = "关联程序不存在：" + progId, Hive = "HKLM",
                                                ParentPath = @"SOFTWARE\Classes", KeyName = sub, IsValue = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("帮助文件")) {
                // 7) 帮助文件
                foreach (string hp in new string[] {
                    @"SOFTWARE\Microsoft\Windows\Help", @"SOFTWARE\Microsoft\Windows\HtmlHelp" })
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey("HKLM", hp, false))
                        {
                            if (root == null) continue;
                            foreach (string vn in root.GetValueNames())
                            {
                                string path = NormalizeExePath(Environment.ExpandEnvironmentVariables(
                                    Convert.ToString(root.GetValue(vn))));
                                if (path == null) continue;
                                if (File.Exists(path) || Directory.Exists(path)
                                    || !JunkDriveReady(path)) continue;
                                list.Add(new RegJunk { Category = "帮助文件", Name = vn,
                                    Detail = "帮助文件不存在：" + path, Hive = "HKLM",
                                    ParentPath = hp, ValueName = vn, IsValue = true });
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }
                }
                if (want("历史记录列表")) {
                // 8) 历史记录列表（MuiCache 失效程序名缓存）
                try
                {
                    string muiPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
                    using (RegistryKey root = Reg.OpenKey("HKCU", muiPath, false))
                    {
                        if (root != null)
                            foreach (string vn in root.GetValueNames())
                            {
                                string exe = ExtractExePath(vn);
                                if (exe == null || !exe.Contains("\\") || ExistsAlt(exe)
                                    || !JunkDriveReady(exe)) continue;
                                list.Add(new RegJunk { Category = "历史记录列表",
                                    Name = Path.GetFileName(exe),
                                    Detail = "程序不存在：" + exe, Hive = "HKCU",
                                    ParentPath = muiPath, ValueName = vn, IsValue = true });
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("字体")) {
                // 9) 字体
                try
                {
                    string fontsPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";
                    string fontsDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
                    using (RegistryKey root = Reg.OpenKey("HKLM", fontsPath, false))
                    {
                        if (root != null)
                            foreach (string vn in root.GetValueNames())
                            {
                                string file = Environment.ExpandEnvironmentVariables(
                                    Convert.ToString(root.GetValue(vn)));
                                if (string.IsNullOrEmpty(file)) continue;
                                string full = file.Contains("\\") ? file : Path.Combine(fontsDir, file);
                                if (File.Exists(full) || !JunkDriveReady(full)) continue;
                                list.Add(new RegJunk { Category = "字体", Name = vn,
                                    Detail = "字体文件不存在：" + full, Hive = "HKLM",
                                    ParentPath = fontsPath, ValueName = vn, IsValue = true });
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("防火墙规则")) {
                // 10) 防火墙规则（程序不存在）
                try
                {
                    string fwPath = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
                    using (RegistryKey root = Reg.OpenKey("HKLM", fwPath, false))
                    {
                        if (root != null)
                            foreach (string vn in root.GetValueNames())
                            {
                                string rule = Convert.ToString(root.GetValue(vn));
                                int appIdx = rule.IndexOf("App=", StringComparison.OrdinalIgnoreCase);
                                if (appIdx < 0) continue;
                                string rest = rule.Substring(appIdx + 4);
                                int bar = rest.IndexOf('|');
                                string app = NormalizeExePath(Environment.ExpandEnvironmentVariables(
                                    (bar >= 0 ? rest.Substring(0, bar) : rest).Trim()));
                                // 防火墙规则最保守：移动/网络/离线盘、商店
                                // 应用、系统程序一律不报；默认不勾选，删错
                                // 放行规则会让客户端（如代理 UDP 节点）连不上。
                                if (app == null || File.Exists(app) || !JunkDriveReady(app)) continue;
                                string appLow = app.ToLowerInvariant();
                                if (appLow.Contains("\\windowsapps\\")
                                    || appLow.Contains("\\system32\\")
                                    || appLow.Contains("\\syswow64\\")) continue;
                                list.Add(new RegJunk { Category = "防火墙规则",
                                    Name = Path.GetFileName(app),
                                    Detail = "规则程序不存在（默认不勾，确认程序已卸载再删，删错放行规则会影响联网）：" + app,
                                    Hive = "HKLM",
                                    ParentPath = fwPath, ValueName = vn, IsValue = true,
                                    DefaultChecked = false });
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("声音和应用程序事件")) {
                // 11) 声音和应用程序事件
                try
                {
                    string appsPath = @"AppEvents\Schemes\Apps";
                    using (RegistryKey root = Reg.OpenKey("HKCU", appsPath, false))
                    {
                        if (root != null)
                            foreach (string app in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey ak = root.OpenSubKey(app))
                                    {
                                        if (ak == null) continue;
                                        foreach (string ev in ak.GetSubKeyNames())
                                        {
                                            try
                                            {
                                                using (RegistryKey ck = ak.OpenSubKey(ev + @"\.Current"))
                                                {
                                                    if (ck == null) continue;
                                                    string wav = NormalizeExePath(Environment.ExpandEnvironmentVariables(
                                                        Convert.ToString(ck.GetValue(""))));
                                                    if (wav == null) continue;
                                                    if (File.Exists(wav) || !JunkDriveReady(wav)) continue;
                                                    list.Add(new RegJunk { Category = "声音和应用程序事件",
                                                        Name = app + " / " + ev,
                                                        Detail = "声音文件不存在：" + wav, Hive = "HKCU",
                                                        ParentPath = appsPath + "\\" + app + "\\" + ev,
                                                        KeyName = ".Current", IsValue = false });
                                                }
                                            }
                                            catch { scanReadFails++; }
                                        }
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("Windows 服务")) {
                // 12) Windows 服务（ImagePath 程序不存在，仅用户态服务）
                try
                {
                    string svcPath = @"SYSTEM\CurrentControlSet\Services";
                    using (RegistryKey root = Reg.OpenKey("HKLM", svcPath, false))
                    {
                        if (root != null)
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        int type = 0;
                                        try { type = Convert.ToInt32(k.GetValue("Type")); } catch { scanReadFails++; }
                                        if (type != 16 && type != 32) continue;
                                        string img = Convert.ToString(k.GetValue("ImagePath"));
                                        string exe = ExtractExePath(img);
                                        if (exe == null || !exe.Contains("\\")) continue;
                                        if (exe.ToLowerInvariant().Contains("svchost")) continue;
                                        if (ExistsAlt(exe) || !JunkDriveReady(exe)) continue;
                                        list.Add(new RegJunk { Category = "Windows 服务", Name = sub,
                                            Detail = "服务程序不存在（默认不勾，确认服务已卸载再删）：" + exe, Hive = "HKLM",
                                            ParentPath = svcPath, KeyName = sub, IsValue = false,
                                            DefaultChecked = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                if (want("右键菜单项")) {
                // 13) 右键菜单项（命令程序不存在）
                string[][] shellRoots = new string[][] {
                    new string[] { "HKLM", @"SOFTWARE\Classes\*\shell" },
                    new string[] { "HKLM", @"SOFTWARE\Classes\Directory\shell" },
                    new string[] { "HKLM", @"SOFTWARE\Classes\Directory\Background\shell" },
                    new string[] { "HKLM", @"SOFTWARE\Classes\Drive\shell" },
                    new string[] { "HKCU", @"Software\Classes\*\shell" },
                    new string[] { "HKCU", @"Software\Classes\Directory\shell" },
                };
                foreach (string[] r in shellRoots)
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                        {
                            if (root == null) continue;
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey ck = root.OpenSubKey(sub + @"\command"))
                                    {
                                        if (ck == null) continue;
                                        string exe = ExtractExePath(Convert.ToString(ck.GetValue("")));
                                        if (exe == null || !exe.Contains("\\") || ExistsAlt(exe)
                                            || !JunkDriveReady(exe)) continue;
                                        list.Add(new RegJunk { Category = "右键菜单项", Name = sub,
                                            Detail = "菜单程序不存在：" + exe, Hive = r[0],
                                            ParentPath = r[1], KeyName = sub, IsValue = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                        }
                    }
                    catch { scanReadFails++; }
                }
                }
                if (want("映像文件执行")) {
                // 14) 映像文件执行（IFEO Debugger 值，需人工确认，只删 Debugger 值）
                try
                {
                    string ifeoPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
                    using (RegistryKey root = Reg.OpenKey("HKLM", ifeoPath, false))
                    {
                        if (root != null)
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string dbg = Convert.ToString(k.GetValue("Debugger"));
                                        if (string.IsNullOrEmpty(dbg)) continue;
                                        list.Add(new RegJunk { Category = "映像文件执行", Name = sub,
                                            Detail = "Debugger 值（合法调试器也可能使用，需人工确认）：" + dbg,
                                            Hive = "HKLM",
                                            ParentPath = ifeoPath + "\\" + sub,
                                            ValueName = "Debugger", IsValue = true,
                                            DefaultChecked = false });
                                    }
                                }
                                catch { scanReadFails++; }
                            }
                    }
                }
                catch { scanReadFails++; }
                }
                return list;
            };

            bool busy = false;
            string cleanResultPrefix = null;
            Button scanBtn = MakeButton("扫描", 0, 0);
            scanBtn.BackColor = Color.FromArgb(0, 120, 110); scanBtn.ForeColor = Color.White;
            Button checkAll = MakeButton("全选", 0, 0);
            Button cleanBtn = MakeButton("清理所选", 0, 0);
            cleanBtn.BackColor = Color.FromArgb(200, 60, 0); cleanBtn.ForeColor = Color.White;
            content.Controls.Add(scanBtn); content.Controls.Add(checkAll); content.Controls.Add(cleanBtn);

            Action doScan = null;
            doScan = delegate
            {
                if (busy || applying) return;
                if (!TryBeginLongTask("注册表扫描")) return;
                busy = true; scanBtn.Enabled = false; cleanBtn.Enabled = false; checkAll.Enabled = false;
                foreach (CheckBox cb in catBoxes) cb.Enabled = false;
                HashSet<string> wantCats = new HashSet<string>();
                foreach (CheckBox cb in catBoxes) if (cb.Checked) wantCats.Add(cb.Text);
                status.Text = "扫描中…";
                Thread th = new Thread(delegate()
                {
                    List<RegJunk> items = new List<RegJunk>();
                    string err = null;
                    try { items = scan(wantCats); }
                    catch (Exception ex) { err = ex.Message; }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                lv.BeginUpdate(); lv.Items.Clear(); lv.Groups.Clear();
                                Dictionary<string, ListViewGroup> groups = new Dictionary<string, ListViewGroup>();
                                Dictionary<string, int> catCounts = new Dictionary<string, int>();
                                foreach (RegJunk j in items)
                                {
                                    int cc; catCounts.TryGetValue(j.Category, out cc);
                                    catCounts[j.Category] = cc + 1;
                                }
                                foreach (RegJunk j in items)
                                {
                                    ListViewGroup grp;
                                    if (!groups.TryGetValue(j.Category, out grp))
                                    {
                                        grp = new ListViewGroup(j.Category + "（" + catCounts[j.Category] + " 项）");
                                        groups[j.Category] = grp;
                                        lv.Groups.Add(grp);
                                    }
                                    ListViewItem li = new ListViewItem(j.Name);
                                    li.Group = grp;
                                    li.SubItems.Add(j.Detail);
                                    li.SubItems.Add(j.Hive + @"\" + j.ParentPath + @"\"
                                        + (j.IsValue ? j.ValueName : j.KeyName));
                                    li.Checked = j.DefaultChecked;
                                    li.Tag = j;
                                    lv.Items.Add(li);
                                }
                                lv.EndUpdate();
                                bool allChecked = items.Count > 0;
                                foreach (ListViewItem li2 in lv.Items) if (!li2.Checked) allChecked = false;
                                checkAll.Text = allChecked ? "取消" : "全选";
                                status.Text = (cleanResultPrefix != null ? cleanResultPrefix + " " : "")
                                    + (err != null ? "扫描失败：" + err
                                    : items.Count == 0 && scanReadFails > 0
                                        ? "未发现失效残留，但有 " + scanReadFails + " 处无法读取，未确认干净。"
                                    : items.Count == 0 ? "没有发现失效残留，注册表很干净。"
                                    : "发现 " + items.Count + " 项失效残留（需人工确认项默认不勾），确认后点「清理所选」（自动备份 .reg）。"
                                        + (scanReadFails > 0 ? "另有 " + scanReadFails + " 处无法读取。" : ""));
                                cleanResultPrefix = null;
                                Logger.Log("注册表扫描完成，失效残留 " + items.Count + " 项");
                            }
                            finally
                            {
                                busy = false;
                                scanBtn.Enabled = true; cleanBtn.Enabled = true; checkAll.Enabled = true;
                                foreach (CheckBox cb in catBoxes) cb.Enabled = true;
                                EndLongTask();
                            }
                        });
                    }
                    catch (Exception ex) { Logger.Log("注册表扫描回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                });
                th.IsBackground = true; th.Start();
            };
            bool suppressChecked = false;
            lv.ItemChecked += delegate
            {
                if (busy || suppressChecked) return;
                bool all = lv.Items.Count > 0;
                foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                checkAll.Text = all ? "取消" : "全选";
            };
            scanBtn.Click += delegate { doScan(); };
            checkAll.Click += delegate
            {
                if (busy) return;
                bool all = lv.Items.Count > 0;
                foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                // 扫描结果可达数千项：批量勾选抑制逐项全表扫描
                suppressChecked = true;
                lv.BeginUpdate();
                try
                {
                    foreach (ListViewItem li in lv.Items)
                        if (li.Checked != !all) li.Checked = !all;
                }
                finally { lv.EndUpdate(); suppressChecked = false; }
                checkAll.Text = all ? "全选" : "取消";
            };
            cleanBtn.Click += delegate
            {
                if (busy || applying) return;
                List<RegJunk> sel = new List<RegJunk>();
                foreach (ListViewItem li in lv.Items)
                    if (li.Checked && li.Tag is RegJunk) sel.Add((RegJunk)li.Tag);
                if (sel.Count == 0) { status.Text = "先扫描并勾选要清理的项。"; return; }
                if (MessageBox.Show("将删除 " + sel.Count + " 项失效注册表残留。\n删除前自动导出 .reg 备份，可双击恢复。确定清理？",
                    "注册表清理", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                if (!TryBeginLongTask("注册表清理")) return;
                busy = true; scanBtn.Enabled = false; cleanBtn.Enabled = false; checkAll.Enabled = false;
                status.Text = "清理中（先备份）…";
                Thread th = new Thread(delegate()
                {
                    int ok = 0, fail = 0;
                    List<string> fails = new List<string>();
                    string backupDir = null;
                    string backupDirErr = null;
                    try
                    {
                        backupDir = Path.Combine(Path.GetDirectoryName(AppPaths.BackupDir),
                            "RegBackup", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                        Directory.CreateDirectory(backupDir);
                    }
                    catch (Exception ex) { backupDir = null; backupDirErr = ex.Message; }
                    int idx = 0;
                    // 系统键删不掉的先攒批，最后只起一次 SYSTEM 服务统一删，
                    // 不再每项单独等数秒；其余项快速跳过并报失败。
                    List<RegJunk> pendingSystem = new List<RegJunk>();
                    List<string> pendingDiag = new List<string>();
                    foreach (RegJunk j in sel)
                    {
                        idx++;
                        if (idx % 10 == 0 || idx == sel.Count)
                        {
                            int cur = idx, total = sel.Count;
                            try { BeginInvoke((MethodInvoker)delegate {
                                status.Text = "清理中 " + cur + " / " + total + " …"; }); }
                            catch { }
                        }
                        try
                        {
                            if (backupDir == null)
                                throw new Exception("备份目录创建失败，未删除：" + backupDirErr);
                            {
                                // 键名注入防护：引号/换行不进命令行
                                string fullPath = j.ParentPath + (j.IsValue ? "" : "\\" + j.KeyName);
                                if (fullPath.IndexOf('"') >= 0 || fullPath.IndexOf('\n') >= 0
                                    || fullPath.IndexOf('\r') >= 0)
                                    throw new Exception("注册表路径含非法字符，未删除");
                                string keyPath = (j.Hive == "HKLM" ? "HKLM\\"
                                    : "HKU\\" + Reg.Sys.UserSid + "\\") + fullPath;
                                string regFile = Path.Combine(backupDir, idx + ".reg");
                                string outText;
                                int ecode = Runner.Run("\"%SystemRoot%\\System32\\reg.exe\" export \"" + keyPath + "\" \""
                                    + regFile + "\" /y", out outText, 15);
                                if (ecode != 0 || !File.Exists(regFile) || new FileInfo(regFile).Length == 0)
                                    throw new Exception("备份导出失败（退出码 " + ecode + "），未删除");
                            }
                            if (j.IsValue)
                            {
                                Reg.DeleteValueForce(j.Hive, j.ParentPath, j.ValueName);
                                using (RegistryKey chk = Reg.OpenKey(j.Hive, j.ParentPath, false))
                                {
                                    if (chk != null && chk.GetValue(j.ValueName, null,
                                        RegistryValueOptions.DoNotExpandEnvironmentNames) != null)
                                        throw new Exception("删除后回读仍存在");
                                }
                                ok++;
                                Logger.Log("注册表清理删除 " + j.Category + " " + j.Name);
                            }
                            else
                            {
                                string diag;
                                if (Reg.TryDeleteSubKeyTreeForce(j.Hive, j.ParentPath, j.KeyName, out diag))
                                {
                                    ok++;
                                    Logger.Log("注册表清理删除 " + j.Category + " " + j.Name);
                                }
                                else
                                {
                                    pendingSystem.Add(j);
                                    pendingDiag.Add(diag);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            fails.Add(j.Name + "：" + ex.Message);
                            Logger.Log("注册表清理失败 " + j.Name + " : " + ex.Message);
                        }
                    }
                    if (pendingSystem.Count > 0)
                    {
                        try { BeginInvoke((MethodInvoker)delegate {
                            status.Text = "系统键 " + pendingSystem.Count + " 项批量清理中…"; }); }
                        catch { }
                        List<string[]> targets = new List<string[]>();
                        foreach (RegJunk j in pendingSystem)
                            targets.Add(new string[] { j.Hive, j.ParentPath, j.KeyName });
                        string sysDiag = Reg.DeleteSubKeyTreesViaSystem(targets);
                        for (int i = 0; i < pendingSystem.Count; i++)
                        {
                            RegJunk j = pendingSystem[i];
                            if (Reg.SubKeyGone(j.Hive, j.ParentPath, j.KeyName))
                            {
                                ok++;
                                Logger.Log("注册表清理删除(系统批) " + j.Category + " " + j.Name);
                            }
                            else
                            {
                                fail++;
                                fails.Add(j.Name + "：系统键删除失败（已快速跳过）"
                                    + pendingDiag[i] + " " + sysDiag);
                                Logger.Log("注册表清理失败 " + j.Name + " : " + pendingDiag[i] + " " + sysDiag);
                            }
                        }
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            busy = false;
                            scanBtn.Enabled = true; cleanBtn.Enabled = true; checkAll.Enabled = true;
                            EndLongTask();
                            if (fail > 0)
                                MessageBox.Show("删除 " + ok + " 项，失败 " + fail + " 项。\n\n"
                                    + string.Join("\n", fails.GetRange(0, Math.Min(30, fails.Count)).ToArray())
                                    + (fails.Count > 30 ? "\n…等共 " + fails.Count + " 项，详见日志" : ""),
                                    "注册表清理失败原因", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            cleanResultPrefix = "清理完成：删除 " + ok + " 项，失败 " + fail + " 项。"
                                + (fails.Count > 0 ? " " + string.Join("；", fails.ToArray()) : "");
                            status.Text = cleanResultPrefix
                                + (backupDir != null ? "备份在 " + backupDir : "");
                            if (ok > 0)
                                MarkRestartPending("注册表清理完成。注销或重启后完全生效。");
                            doScan();
                        });
                    }
                    catch (Exception ex) { Logger.Log("注册表清理回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                });
                th.IsBackground = true; th.Start();
            };

            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                int btnY = ch - 16 - BtnH;
                int statusY = btnY - 30;
                catPanel.Width = inner; catPanel.Height = 56;
                lv.Location = new Point(24, 156);
                lv.Width = inner;
                lv.Height = Math.Max(140, statusY - 8 - 156);
                lv.Columns[2].Width = Math.Max(140, inner - 300 - 340);
                status.Location = new Point(24, statusY);
                status.Width = inner;
                RightAlignButtons(cw - 24, btnY, scanBtn, checkAll, cleanBtn);
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }

        // ---------- 蓝屏分析 ----------
        static string BugCheckMeaning(string code)
        {
            switch ((code ?? "").ToLowerInvariant())
            {
                case "0x0000000a": return "IRQL_NOT_LESS_OR_EQUAL：驱动访问了不该访问的内存，多为驱动问题";
                case "0x0000001a": return "MEMORY_MANAGEMENT：内存管理错误，查内存条/超频/驱动";
                case "0x0000001e": return "KMODE_EXCEPTION_NOT_HANDLED：内核异常，多为驱动";
                case "0x0000003b": return "SYSTEM_SERVICE_EXCEPTION：系统服务异常，多为驱动/杀毒";
                case "0x00000050": return "PAGE_FAULT_IN_NONPAGED_AREA：内存/驱动/硬盘问题";
                case "0x0000007a": return "KERNEL_DATA_INPAGE_ERROR：读硬盘数据失败，查硬盘/线缆";
                case "0x0000007b": return "INACCESSIBLE_BOOT_DEVICE：启动盘驱动/接口模式问题";
                case "0x0000007e": return "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED：多为驱动";
                case "0x0000007f": return "UNEXPECTED_KERNEL_MODE_TRAP：硬件/内存/超频";
                case "0x0000009f": return "DRIVER_POWER_STATE_FAILURE：驱动电源状态，查睡眠唤醒相关驱动";
                case "0x000000c2": return "BAD_POOL_CALLER：驱动内存池错误";
                case "0x000000c4": return "DRIVER_VERIFIER_DETECTED_VIOLATION：驱动验证器检出驱动违规";
                case "0x000000c5": return "DRIVER_CORRUPTED_EXPOOL：驱动损坏内存池";
                case "0x000000d1": return "DRIVER_IRQL_NOT_LESS_OR_EQUAL：驱动问题（常见网卡/显卡驱动）";
                case "0x000000e2": return "MANUALLY_INITIATED_CRASH：手动触发的蓝屏";
                case "0x000000ef": return "CRITICAL_PROCESS_DIED：关键进程死亡，查系统文件/硬盘";
                case "0x000000f4": return "CRITICAL_OBJECT_TERMINATION：关键进程/线程终止，查硬盘/系统文件";
                case "0x00000101": return "CLOCK_WATCHDOG_TIMEOUT：CPU 核心无响应，查超频/主板/CPU";
                case "0x00000109": return "CRITICAL_STRUCTURE_CORRUPTION：内核结构损坏，查驱动/内存";
                case "0x00000116": return "VIDEO_TDR_FAILURE：显卡驱动超时，更新/回退显卡驱动";
                case "0x00000117": return "VIDEO_TDR_TIMEOUT_DETECTED：显卡驱动超时";
                case "0x00000119": return "VIDEO_SCHEDULER_INTERNAL_ERROR：显卡驱动/硬件";
                case "0x00000124": return "WHEA_UNCORRECTABLE_ERROR：硬件错误，查 CPU/内存/主板/电源/超频";
                case "0x00000133": return "DPC_WATCHDOG_VIOLATION：驱动延迟过高，常见存储/网卡驱动";
                case "0x00000139": return "KERNEL_SECURITY_CHECK_FAILURE：内核安全检查，查驱动/内存";
                case "0x00000154": return "UNEXPECTED_STORE_EXCEPTION：存储异常，查硬盘/驱动";
                case "0x0000017e": return "MICROCODE_REVISION_MISMATCH：CPU 微码问题，更新 BIOS";
                case "0x000001a2": return "WIN32K_POWER_WATCHDOG_TIMEOUT：显卡驱动电源问题";
                case "0x000001e8": return "INVALID_KERNEL_HANDLE：驱动句柄错误";
                case "0x000001ef": return "CRITICAL_PROCESS_DIED：关键进程死亡";
                case "0x0000021a": return "STATUS_SYSTEM_PROCESS_TERMINATED：系统进程终止";
                case "0x0000022a": return "MANUALLY_INITIATED_CRASH1：手动触发";
                default: return "未知代码，结合下方驱动文件与时间排查";
            }
        }
        void BuildBsodPage()
        {
            content.Controls.Add(MakeLabel("蓝屏分析", 24, 20, 16, true));
            Label desc = MakeLabel("读取蓝屏转储（Minidump）和系统事件日志，列出蓝屏时间、停止代码与含义，并从转储中提取出现最多的驱动文件供排查。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 28;
            content.Controls.Add(desc);
            ListView lv = new ListView();
            lv.Location = new Point(24, 92); lv.Width = 940; lv.Height = 200;
            lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Columns.Add("转储文件", 360);
            lv.Columns.Add("时间", 180);
            lv.Columns.Add("大小", 120);
            lv.Columns.Add("路径", 280);
            content.Controls.Add(lv);
            TextBox output = new TextBox();
            output.Multiline = true; output.ReadOnly = true;
            output.ScrollBars = ScrollBars.Vertical;
            output.WordWrap = false;
            output.Font = SharedFont("Consolas", 9.5f, false);
            output.Location = new Point(24, 300); output.Width = 940; output.Height = 200;
            content.Controls.Add(output);
            Label status = MakeLabel("", 24, 508, 10, false);
            status.AutoSize = false; status.Height = 22;
            content.Controls.Add(status);

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string dumpLoadError = null;
            Func<List<FileInfo>> loadDumps = delegate
            {
                List<FileInfo> list = new List<FileInfo>();
                dumpLoadError = null;
                try
                {
                    string dir = Path.Combine(winDir, "Minidump");
                    if (Directory.Exists(dir))
                        foreach (string f in Directory.GetFiles(dir, "*.dmp"))
                            list.Add(new FileInfo(f));
                }
                catch (Exception ex) { dumpLoadError = "Minidump 读取失败：" + ex.Message; }
                try
                {
                    string mem = Path.Combine(winDir, "MEMORY.DMP");
                    if (File.Exists(mem)) list.Add(new FileInfo(mem));
                }
                catch (Exception ex)
                { dumpLoadError = (dumpLoadError == null ? "" : dumpLoadError + "；") + "MEMORY.DMP 读取失败：" + ex.Message; }
                list.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });
                return list;
            };
            Action refresh = delegate
            {
                lv.BeginUpdate(); lv.Items.Clear();
                List<FileInfo> dumps = loadDumps();
                foreach (FileInfo fi in dumps)
                {
                    ListViewItem li = new ListViewItem(fi.Name);
                    li.SubItems.Add(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                    li.SubItems.Add(fi.Length >= 1048576
                        ? (fi.Length / 1048576.0).ToString("0.0") + " MB"
                        : (fi.Length / 1024) + " KB");
                    li.SubItems.Add(fi.FullName);
                    lv.Items.Add(li);
                }
                lv.EndUpdate();
                status.Text = dumpLoadError != null
                    ? dumpLoadError + "（未确认有无转储）仍可点「分析蓝屏」查事件日志。"
                    : dumps.Count > 0
                    ? "共 " + dumps.Count + " 个转储文件，点「分析蓝屏」查看停止代码与可疑驱动。"
                    : "没有找到蓝屏转储文件（可能没蓝屏过，或转储被清理/未开启）。仍可点「分析蓝屏」查事件日志。";
            };
            refresh();

            bool busy = false;
            Button analyze = MakeButton("分析蓝屏", 0, 0);
            analyze.BackColor = Color.FromArgb(0, 120, 110); analyze.ForeColor = Color.White;
            Button openFolder = MakeButton("打开转储文件夹", 0, 0);
            Button copyBtn = MakeButton("复制报告", 0, 0);
            Button refreshBtn = MakeButton("刷新", 0, 0);
            content.Controls.Add(analyze); content.Controls.Add(openFolder);
            content.Controls.Add(copyBtn); content.Controls.Add(refreshBtn);
            openFolder.Click += delegate
            {
                try { System.Diagnostics.Process.Start(SysExePath("explorer.exe"), "\"" + Path.Combine(winDir, "Minidump") + "\""); }
                catch (Exception ex) { status.Text = "打开转储文件夹失败：" + ex.Message; }
            };
            copyBtn.Click += delegate
            {
                if (output.Text.Length == 0) { status.Text = "暂无报告可复制，先点「分析蓝屏」。"; return; }
                try { Clipboard.SetText(output.Text); status.Text = "报告已复制。"; }
                catch (Exception ex) { status.Text = "复制报告失败：" + ex.Message; }
            };
            refreshBtn.Click += delegate { if (!busy && !applying) refresh(); };
            analyze.Click += delegate
            {
                if (busy || applying) return;
                if (!TryBeginLongTask("蓝屏分析")) return;
                busy = true;
                analyze.Enabled = false; refreshBtn.Enabled = false;
                status.Text = "分析中（读事件日志与转储）…";
                Thread th = new Thread(delegate()
                {
                    StringBuilder sb = new StringBuilder();
                    bool analyzeFailed = false;
                    try
                    {
                        sb.AppendLine("=== 蓝屏分析报告 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
                        string psOut;
                        int code = Runner.Run(
                            "\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                            + "try { Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-WER-SystemErrorReporting'; Id=1001} -MaxEvents 20 -ErrorAction Stop | "
                            + "ForEach-Object { $_.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss') + ' | ' + ($_.Message -replace '\\s+',' ') } } "
                            + "catch { if ($_.FullyQualifiedErrorId -like '*NoMatchingEventsFound*') { 'NOEVENTS' } else { 'READFAIL ' + $_.Exception.Message } }\"",
                            out psOut, 120);
                        sb.AppendLine();
                        sb.AppendLine("[事件日志蓝屏记录（最近 20 次）]");
                        if (code == 0 && !string.IsNullOrEmpty(psOut) && psOut.Trim().Length > 0
                            && psOut.IndexOf("NOEVENTS") < 0 && psOut.IndexOf("READFAIL") < 0)
                        {
                            foreach (string raw in psOut.Replace("\r\n", "\n").Split('\n'))
                            {
                                string line = raw.Trim();
                                if (line.Length == 0) continue;
                                sb.AppendLine(line);
                                System.Text.RegularExpressions.Match m =
                                    System.Text.RegularExpressions.Regex.Match(line, @"0x[0-9a-fA-F]{8}");
                                if (m.Success)
                                    sb.AppendLine("  停止代码 " + m.Value + "：" + BugCheckMeaning(m.Value));
                            }
                        }
                        else if (psOut != null && psOut.IndexOf("NOEVENTS") >= 0)
                            sb.AppendLine("（事件日志里没有蓝屏记录）");
                        else sb.AppendLine("（事件日志读取失败，退出码 " + code + "，未确认有无蓝屏记录）"
                            + (string.IsNullOrEmpty(psOut) ? "" : "：" + psOut.Trim()));

                        List<FileInfo> dumps = loadDumps();
                        sb.AppendLine();
                        sb.AppendLine("[转储文件 " + dumps.Count + " 个]");
                        foreach (FileInfo fi in dumps)
                            sb.AppendLine(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") + "  "
                                + fi.Name + "  " + (fi.Length / 1024) + " KB");
                        if (dumps.Count > 0)
                        {
                            // 从最新小转储提取 .sys 文件名出现次数（启发式排查，非精确堆栈）
                            FileInfo latest = dumps[0];
                            sb.AppendLine();
                            sb.AppendLine("[最新转储中出现最多的驱动文件：" + latest.Name + "]");
                            if (latest.Length > 64 * 1024 * 1024)
                                sb.AppendLine("（完整转储过大，跳过提取；可用 WinDbg 打开分析）");
                            else
                            {
                                Dictionary<string, int> freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                                byte[] data = File.ReadAllBytes(latest.FullName);
                                StringBuilder cur = new StringBuilder();
                                for (int i = 0; i < data.Length; i++)
                                {
                                    byte b = data[i];
                                    if (b >= 32 && b < 127)
                                    {
                                        if (cur.Length < 512) cur.Append((char)b);
                                    }
                                    else
                                    {
                                        if (cur.Length >= 5)
                                        {
                                            string s = cur.ToString();
                                            int idx = s.ToLowerInvariant().LastIndexOf(".sys");
                                            if (idx > 0)
                                            {
                                                int start = idx;
                                                while (start > 0 && (char.IsLetterOrDigit(s[start - 1])
                                                    || s[start - 1] == '_' || s[start - 1] == '-')) start--;
                                                string name = s.Substring(start, idx + 4 - start).ToLowerInvariant();
                                                int n;
                                                freq[name] = freq.TryGetValue(name, out n) ? n + 1 : 1;
                                            }
                                        }
                                        cur.Length = 0;
                                    }
                                }
                                List<KeyValuePair<string, int>> top = new List<KeyValuePair<string, int>>(freq);
                                top.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
                                    { return b.Value.CompareTo(a.Value); });
                                int shown = 0;
                                foreach (KeyValuePair<string, int> kv in top)
                                {
                                    if (shown >= 15) break;
                                    sb.AppendLine("  " + kv.Key + "  ×" + kv.Value);
                                    shown++;
                                }
                                if (shown == 0) sb.AppendLine("  （未提取到驱动文件名）");
                                sb.AppendLine("说明：次数多不等于元凶，优先怀疑第三方驱动（显卡/网卡/声卡/杀毒/虚拟化），");
                                sb.AppendLine("结合蓝屏前最近安装/更新的驱动与软件排查；精确分析需 WinDbg 打开转储看 !analyze -v。");
                            }
                        }
                        Logger.Log("蓝屏分析完成，转储 " + dumps.Count + " 个");
                    }
                    catch (Exception ex)
                    {
                        analyzeFailed = true;
                        sb.AppendLine("分析异常：" + ex.Message);
                        Logger.Log("蓝屏分析异常: " + ex.Message);
                    }
                    string text = sb.ToString();
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                output.Text = text;
                                status.Text = analyzeFailed ? "分析失败/部分完成，见报告。" : "分析完成。";
                            }
                            finally
                            {
                                busy = false;
                                analyze.Enabled = true; refreshBtn.Enabled = true;
                                EndLongTask();
                            }
                        });
                    }
                    catch (Exception ex) { Logger.Log("蓝屏分析回调失败: " + ex.Message); busy = false; EndLongTaskFromWorker(); }
                });
                th.IsBackground = true; th.Start();
            };

            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                int lvH = Math.Max(120, (ch - 92 - 40 - 16) * 2 / 5);
                lv.Location = new Point(24, 92);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[3].Width = Math.Max(140, inner - 360 - 180 - 120);
                int outY = 92 + lvH + 8;
                int btnY = ch - 16 - BtnH;
                int statusY = btnY - 30;
                int outH = Math.Max(80, statusY - 8 - outY);
                output.Location = new Point(24, outY);
                output.Width = inner; output.Height = outH;
                status.Location = new Point(24, statusY);
                status.Width = inner;
                RightAlignButtons(cw - 24, btnY,
                    analyze, openFolder, copyBtn, refreshBtn);
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }

        // ---------- 右键管理 ----------
        class CtxEntry
        {
            public string Name, Scope, Hive, ParentPath, KeyName, Kind;
            public bool Enabled;
        }
        static void CopyRegKey(RegistryKey src, RegistryKey dst)
        {
            try { dst.SetAccessControl(src.GetAccessControl()); } catch { }
            foreach (string vn in src.GetValueNames())
                dst.SetValue(vn, src.GetValue(vn, null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                    src.GetValueKind(vn));
            foreach (string sub in src.GetSubKeyNames())
            {
                using (RegistryKey s = src.OpenSubKey(sub))
                using (RegistryKey d = dst.CreateSubKey(sub))
                {
                    // 子键读不到就抛错中止：静默跳过会复制出残缺副本，
                    // 随后删原键造成菜单项数据丢失。
                    if (s == null || d == null)
                        throw new Exception("子键复制失败：" + sub);
                    CopyRegKey(s, d);
                }
            }
        }
        void BuildContextMenuPage()
        {
            content.Controls.Add(MakeLabel("右键管理", 24, 20, 16, true));
            Label desc = MakeLabel("文件/文件夹/桌面等右键菜单项。勾选后点禁用/启用：普通项用 LegacyDisable，扩展项改名停用，都可随时恢复，不删除。", 24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 28;
            content.Controls.Add(desc);
            ListView lv = new ListView();
            lv.Location = new Point(24, 92); lv.Width = 940; lv.Height = 420;
            lv.View = View.Details; lv.CheckBoxes = true; lv.FullRowSelect = true; lv.GridLines = true;
            lv.ShowGroups = true;
            lv.Columns.Add("菜单名称", 300);
            lv.Columns.Add("状态", 80);
            lv.Columns.Add("类型", 90);
            lv.Columns.Add("来源", 90);
            lv.Columns.Add("注册表位置", 380);
            content.Controls.Add(lv);

            string[][] scopes = new string[][] {
                new string[] { "文件", @"*" },
                new string[] { "文件夹", "Directory" },
                new string[] { "文件夹背景", @"Directory\Background" },
                new string[] { "桌面背景", "DesktopBackground" },
                new string[] { "驱动器", "Drive" },
                new string[] { "所有文件和文件夹", "AllFilesystemObjects" },
            };
            Func<List<CtxEntry>> load = delegate
            {
                List<CtxEntry> list = new List<CtxEntry>();
                foreach (string[] sc in scopes)
                {
                    foreach (string hive in new string[] { "HKLM", "HKCU" })
                    {
                        string basePath = (hive == "HKLM" ? @"SOFTWARE\Classes\" : @"Software\Classes\") + sc[1];
                        // shell 普通菜单项
                        try
                        {
                            using (RegistryKey root = Reg.OpenKey(hive, basePath + @"\shell", false))
                            {
                                if (root != null)
                                    foreach (string sub in root.GetSubKeyNames())
                                    {
                                        try
                                        {
                                            using (RegistryKey k = root.OpenSubKey(sub))
                                            {
                                                if (k == null) continue;
                                                string disp = Convert.ToString(k.GetValue("MUIVerb"));
                                                if (string.IsNullOrEmpty(disp) || disp.StartsWith("@"))
                                                    disp = Convert.ToString(k.GetValue(""));
                                                if (string.IsNullOrEmpty(disp) || disp.StartsWith("@")) disp = sub;
                                                list.Add(new CtxEntry {
                                                    Name = disp.Replace("&", ""), Scope = sc[0], Hive = hive,
                                                    ParentPath = basePath + @"\shell", KeyName = sub,
                                                    Kind = "菜单项", Enabled = k.GetValue("LegacyDisable") == null });
                                            }
                                        }
                                        catch { }
                                    }
                            }
                        }
                        catch { }
                        // shellex 扩展菜单项（键名带 - 前缀为已禁用）
                        try
                        {
                            using (RegistryKey root = Reg.OpenKey(hive, basePath + @"\shellex\ContextMenuHandlers", false))
                            {
                                if (root != null)
                                    foreach (string sub in root.GetSubKeyNames())
                                    {
                                        bool en = !sub.StartsWith("-");
                                        list.Add(new CtxEntry {
                                            Name = en ? sub : sub.Substring(1), Scope = sc[0], Hive = hive,
                                            ParentPath = basePath + @"\shellex\ContextMenuHandlers",
                                            KeyName = sub, Kind = "扩展项", Enabled = en });
                                    }
                            }
                        }
                        catch { }
                    }
                }
                list.Sort(delegate(CtxEntry a, CtxEntry b)
                {
                    int c = string.Compare(a.Scope, b.Scope, StringComparison.OrdinalIgnoreCase);
                    if (c != 0) return c;
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                return list;
            };
            Action refresh = delegate
            {
                lv.BeginUpdate();
                lv.Items.Clear(); lv.Groups.Clear();
                Dictionary<string, ListViewGroup> groups = new Dictionary<string, ListViewGroup>();
                foreach (CtxEntry e in load())
                {
                    ListViewGroup grp;
                    if (!groups.TryGetValue(e.Scope, out grp))
                    {
                        grp = new ListViewGroup(e.Scope + "右键");
                        groups[e.Scope] = grp;
                        lv.Groups.Add(grp);
                    }
                    ListViewItem li = new ListViewItem(e.Name);
                    li.Group = grp;
                    li.SubItems.Add(e.Enabled ? "启用" : "已禁用");
                    li.SubItems.Add(e.Kind);
                    li.SubItems.Add(e.Hive == "HKLM" ? "所有用户" : "当前用户");
                    li.SubItems.Add(e.Hive + @"\" + e.ParentPath + @"\" + e.KeyName);
                    li.Tag = e;
                    if (!e.Enabled) li.ForeColor = MintTheme.Muted;
                    lv.Items.Add(li);
                }
                lv.EndUpdate();
            };
            refresh();

            Action<bool> setEnabled = delegate(bool enable)
            {
                if (applying) return;
                int ok = 0, fail = 0, checkedCount = 0, noChange = 0;
                List<string> failures = new List<string>();
                foreach (ListViewItem li in lv.Items)
                {
                    if (!li.Checked || li.Tag == null) continue;
                    checkedCount++;
                    CtxEntry e = (CtxEntry)li.Tag;
                    if (e.Enabled == enable) { noChange++; continue; }
                    try
                    {
                        if (e.Kind == "菜单项")
                        {
                            using (RegistryKey k = Reg.OpenExisting(e.Hive, e.ParentPath + @"\" + e.KeyName))
                            {
                                if (k == null) throw new Exception("菜单项注册表键不存在（可能已被删除）");
                                if (enable) k.DeleteValue("LegacyDisable", false);
                                else k.SetValue("LegacyDisable", "");
                                bool disabled = k.GetValue("LegacyDisable") != null;
                                if (disabled == enable)
                                    throw new Exception("回读校验不一致");
                            }
                        }
                        else
                        {
                            if (enable && !e.KeyName.StartsWith("-"))
                                throw new Exception("扩展项名称异常（无禁用前缀）：" + e.KeyName);
                            if (!enable && e.KeyName.StartsWith("-"))
                                throw new Exception("扩展项已是禁用状态：" + e.KeyName);
                            string newName = enable ? e.KeyName.Substring(1) : "-" + e.KeyName;
                            if (!SafeNameSegment(newName)) throw new Exception("目标键名不合法：" + newName);
                            using (RegistryKey parent = Reg.OpenExisting(e.Hive, e.ParentPath))
                            {
                                if (parent == null) throw new Exception("打开注册表键失败");
                                using (RegistryKey exist = parent.OpenSubKey(newName))
                                {
                                    if (exist != null) throw new Exception("目标键已存在：" + newName);
                                }
                                using (RegistryKey src = parent.OpenSubKey(e.KeyName))
                                {
                                    if (src == null) throw new Exception("源键不存在：" + e.KeyName);
                                    using (RegistryKey dst = parent.CreateSubKey(newName))
                                    {
                                        if (dst == null) throw new Exception("打开注册表键失败");
                                        try { CopyRegKey(src, dst); }
                                        catch
                                        {
                                            try { parent.DeleteSubKeyTree(newName, false); } catch { }
                                            throw;
                                        }
                                    }
                                }
                                try
                                {
                                    parent.DeleteSubKeyTree(e.KeyName, false);
                                    using (RegistryKey chk = parent.OpenSubKey(e.KeyName))
                                        if (chk != null) throw new Exception("原键删除后仍存在");
                                }
                                catch (Exception delEx)
                                {
                                    // 原键删不掉：回滚删除新副本，不留启用+禁用两份
                                    try { parent.DeleteSubKeyTree(newName, false); }
                                    catch
                                    {
                                        throw new Exception(delEx.Message
                                            + "；回滚新副本也失败，现同时存在 " + e.KeyName
                                            + " 与 " + newName + "，请人工处理");
                                    }
                                    throw;
                                }
                            }
                        }
                        Logger.Log((enable ? "启用" : "禁用") + "右键菜单 " + e.Scope + " " + e.Name);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        failures.Add(e.Name + "：" + ex.Message);
                        Logger.Log("右键菜单修改失败 " + e.Name + " : " + ex.Message);
                    }
                }
                refresh();
                if (checkedCount == 0) { MessageBox.Show("先勾选右键菜单项。", "WinTune"); return; }
                string msg = (enable ? "已启用 " : "已禁用 ") + ok + " 项"
                    + (noChange > 0 ? "，无变化 " + noChange + " 项" : "")
                    + "，重新打开右键菜单生效。";
                if (fail > 0)
                    msg += "\n失败 " + fail + " 项：\n" + string.Join("\n", failures.ToArray());
                MessageBox.Show(msg, "WinTune");
                if (ok > 0)
                    MarkRestartPending("右键菜单修改完成。注销或重启后完全生效。");
            };

            Button disable = MakeButton("禁用所选", 0, 528);
            disable.BackColor = Color.FromArgb(0, 120, 110); disable.ForeColor = Color.White;
            disable.Click += delegate { setEnabled(false); };
            content.Controls.Add(disable);
            Button enableBtn = MakeButton("启用所选", 0, 528);
            enableBtn.Click += delegate { setEnabled(true); };
            content.Controls.Add(enableBtn);
            Button refreshBtn = MakeButton("刷新", 0, 528);
            refreshBtn.Click += delegate { if (!applying) refresh(); };
            content.Controls.Add(refreshBtn);

            Action layout = delegate
            {
                if (lv.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                int lvH = Math.Max(140, ch - 92 - 40 - 16);
                lv.Location = new Point(24, 92);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[4].Width = Math.Max(140, inner - 300 - 80 - 90 - 90);
                RightAlignButtons(24 + inner, 92 + lvH + 8, disable, enableBtn, refreshBtn);
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }

        // 卸载后残留清理：只找与软件名/发布者精确同名的安装目录、
        // AppData/ProgramData 文件夹和 Software 注册表键，列出后由用户勾选确认才删。
        void OfferLeftoverCleanup(List<string[]> doneApps)
        {
            List<string[]> cands = new List<string[]>(); // 类型, 路径, 说明
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string, string, bool> add = delegate(string kind, string path, string note, bool defCheck)
            {
                if (string.IsNullOrEmpty(path)) return;
                string key = kind + "|" + path;
                if (!seen.Add(key)) return;
                cands.Add(new string[] { kind, path, note, defCheck ? "1" : "0" });
            };
            string[] bases = new string[] {
                DesktopLocalAppData(),
                DesktopAppData(),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) };
            foreach (string[] a in doneApps)
            {
                string name = (a[0] ?? "").Trim();
                string pub = (a[2] ?? "").Trim();
                if (!SafeNameSegment(name)) name = "";
                if (!SafeNameSegment(pub)) pub = "";
                if (a.Length > 7 && !string.IsNullOrEmpty(a[7]))
                {
                    string loc = a[7].Trim().Trim('"');
                    string locNorm = "";
                    try { locNorm = Path.GetFullPath(loc).TrimEnd('\\'); } catch { }
                    string[] sharedDirs = new string[] {
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
                    bool shared = locNorm.Length <= 3;
                    string winDir0 = Environment.GetFolderPath(
                        Environment.SpecialFolder.Windows).TrimEnd('\\');
                    if (locNorm.StartsWith(winDir0 + "\\", StringComparison.OrdinalIgnoreCase))
                        shared = true; // 系统目录内不作为残留删除候选
                    foreach (string sd in sharedDirs)
                        if (!string.IsNullOrEmpty(sd) && string.Equals(locNorm,
                            sd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) shared = true;
                    // 安装目录可能是共享目录，默认不勾选，用户确认后手动勾
                    if (!shared && Directory.Exists(locNorm))
                        add("文件夹", locNorm, name + " 安装目录残留（确认是该软件独占目录再勾）", false);
                }
                // 通用名（Microsoft/Google/Temp 等）同名文件夹多为
                // 多个软件共享，默认不勾选，防删掉其它软件数据。
                bool genericName = false;
                foreach (string g in new string[] { "Microsoft", "Google", "Windows",
                    "Temp", "Cache", "Data", "Update", "Common", "Shared", "System",
                    "Tencent", "Adobe", "Intel", "NVIDIA", "AMD", "Apple", "Mozilla" })
                    if (string.Equals(name, g, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(pub, g, StringComparison.OrdinalIgnoreCase))
                        genericName = true;
                if (name.Length >= 3)
                {
                    foreach (string b in bases)
                    {
                        if (string.IsNullOrEmpty(b)) continue;
                        string d1 = Path.Combine(b, name);
                        if (Directory.Exists(d1))
                            add("文件夹", d1, name + " 数据文件夹"
                                + (genericName ? "（通用名，可能多软件共享，确认再勾）" : ""),
                                !genericName);
                        if (pub.Length >= 2)
                        {
                            string d2 = Path.Combine(b, pub, name);
                            if (Directory.Exists(d2)) add("文件夹", d2, name + " 数据文件夹", !genericName);
                        }
                    }
                }
                if (name.Length >= 3 && !pub.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
                {
                    string[] hives = new string[] { "HKCU", "HKLM" };
                    foreach (string hive in hives)
                    {
                        string[] paths = pub.Length >= 2
                            ? new string[] { @"Software\" + pub + @"\" + name, @"Software\" + name }
                            : new string[] { @"Software\" + name };
                        foreach (string rp in paths)
                        {
                            try
                            {
                                using (RegistryKey k = Reg.OpenKey(hive, rp, false))
                                {
                                    if (k != null) add("注册表", hive + @"\" + rp, name + " 注册表残留",
                                        name.Length >= 3 && !string.Equals(name, "Microsoft",
                                            StringComparison.OrdinalIgnoreCase));
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            if (cands.Count == 0)
            {
                Logger.Log("卸载残留扫描：未发现同名残留");
                return;
            }
            using (Form f = new Form())
            {
                f.Text = "清理卸载残留";
                f.Width = 860; f.Height = 520;
                f.MinimumSize = new Size(680, 420);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                Label desc = MakeLabel("发现以下同名残留（安装目录 / 数据文件夹 / 注册表键）。勾选要删除的，删除不可恢复，确认不再需要再删。", 24, 16, 10, false);
                desc.AutoSize = false; desc.Height = 40;
                f.Controls.Add(desc);
                ListView lv = new ListView();
                lv.Location = new Point(24, 62);
                lv.View = View.Details; lv.CheckBoxes = true;
                lv.FullRowSelect = true; lv.GridLines = true;
                lv.Columns.Add("类型", 80);
                lv.Columns.Add("路径", 560);
                lv.Columns.Add("说明", 180);
                foreach (string[] c in cands)
                {
                    ListViewItem li = new ListViewItem(c[0]);
                    li.SubItems.Add(c[1]); li.SubItems.Add(c[2]);
                    li.Checked = c.Length > 3 && c[3] == "1"; li.Tag = c;
                    lv.Items.Add(li);
                }
                f.Controls.Add(lv);
                Button del = MakeButton("删除所选残留", 0, 0);
                del.BackColor = Color.FromArgb(200, 60, 0); del.ForeColor = Color.White;
                Button skip = MakeButton("不清理", 0, 0);
                skip.DialogResult = DialogResult.Cancel;
                f.Controls.Add(del); f.Controls.Add(skip);
                f.CancelButton = skip;
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner;
                    lv.Width = inner;
                    lv.Height = Math.Max(120, ch - 62 - BtnH - 32);
                    lv.Columns[1].Width = Math.Max(200, inner - 80 - 180);
                    RightAlignButtons(24 + inner, ch - 16 - BtnH, del, skip);
                };
                f.Resize += delegate { layout(); };
                bool delBusy = false;
                GuardDialogClose(f, delegate { return delBusy; }, null);
                del.Click += delegate
                {
                    if (delBusy) return;
                    List<string[]> selCands = new List<string[]>();
                    foreach (ListViewItem li0 in lv.Items)
                        if (li0.Checked) selCands.Add((string[])li0.Tag);
                    if (selCands.Count == 0) return;
                    delBusy = true; del.Enabled = false; skip.Enabled = false; lv.Enabled = false;
                    Thread delTh = new Thread(delegate()
                    {
                    int okN = 0, failN = 0;
                    List<string> fails = new List<string>();
                    foreach (string[] c in selCands)
                    {
                        try
                        {
                            if (c[0] == "文件夹")
                            {
                                DeleteTreeSafe(c[1]);
                            }
                            else
                            {
                                int bs = c[1].IndexOf('\\');
                                string hive = c[1].Substring(0, bs);
                                string rp = c[1].Substring(bs + 1);
                                int last = rp.LastIndexOf('\\');
                                using (RegistryKey parent = Reg.OpenExisting(hive, rp.Substring(0, last)))
                                {
                                    if (parent == null)
                                    {
                                        // 父键不存在 = 目标已不存在；打开失败会抛错计失败
                                        using (RegistryKey chk = Reg.OpenKey(hive, rp, false))
                                            if (chk != null) throw new Exception("注册表残留仍存在（父键打开失败）");
                                    }
                                    else parent.DeleteSubKeyTree(rp.Substring(last + 1), false);
                                }
                                using (RegistryKey chk2 = Reg.OpenKey(hive, rp, false))
                                    if (chk2 != null) throw new Exception("注册表残留删除后仍存在");
                            }
                            if (c[0] == "文件夹" && Directory.Exists(c[1]))
                                throw new Exception("删除后仍存在");
                            okN++;
                            Logger.Log("删除卸载残留 " + c[0] + " " + c[1]);
                        }
                        catch (Exception ex)
                        {
                            failN++;
                            fails.Add(c[1] + "：" + ex.Message);
                            Logger.Log("删除卸载残留失败 " + c[1] + " : " + ex.Message);
                        }
                    }
                    try
                    {
                        f.BeginInvoke((MethodInvoker)delegate
                        {
                            delBusy = false;
                            MessageBox.Show(f, "残留清理完成：删除 " + okN + " 项，失败 " + failN + " 项。"
                                + (fails.Count > 0 ? "\n" + string.Join("\n", fails.ToArray()) : ""),
                                "清理卸载残留");
                            if (okN > 0)
                                MarkRestartPending("卸载残留清理完成。注销或重启后完全生效。");
                            f.DialogResult = DialogResult.OK;
                            f.Close();
                        });
                    }
                    catch { delBusy = false; }
                    });
                    delTh.IsBackground = true; delTh.Start();
                };
                MintTheme.Apply(f);
                layout();
                f.ShowDialog(this);
            }
        }



        // 软件分类（按名称/发布者关键词归类，卸载列表分组用）
        static string AppCategory(string name, string publisher)
        {
            // 分类原则：默认用户软件；只有明确是运行库/驱动/系统组件才分出去。
            // 只按软件名称判断（发布者仅用于微软系统组件），避免发布者名误伤：
            // 如 OpenVPN 发布者含 Technologies、TAP-Windows 名称含 Windows。
            string n = (name ?? "").ToLowerInvariant();
            string pub = (publisher ?? "").ToLowerInvariant();
            Func<string[], bool> has = delegate(string[] kws)
            {
                foreach (string kw in kws) if (n.Contains(kw)) return true;
                return false;
            };
            // 1) 运行库/公用组件
            if (has(new string[] {
                "visual c++", "vcredist", ".net framework", ".net runtime", ".net core",
                "asp.net", "directx", "webview2", "xna framework", "silverlight",
                "java runtime", "java(tm)", "jre ", "jdk ", "openjdk",
                "运行库", "运行时", "redistributable", "runtime library",
                "microsoft edge webview", "windows desktop runtime", "dotnet" }))
                return "运行库/公用组件";
            // 2) 驱动/硬件：名称明确是驱动、显卡/声卡/网卡等硬件组件
            if (has(new string[] {
                "driver", "驱动", "graphics", "显卡", "display audio", "hd audio",
                "high definition audio", "audio driver", "声卡", "网卡", "network adapter",
                "ethernet", "wi-fi", "wireless", "bluetooth", "蓝牙", "chipset", "芯片组",
                "tap-windows", "tap adapter", "wintun", "vpn adapter", "虚拟网卡",
                "printer driver", "打印机驱动", "scanner", "扫描仪",
                "nvidia", "geforce", "radeon", "amd software", "amd chipset",
                "intel graphics", "intel(r) graphics", "intel display", "intel audio",
                "intel chipset", "intel network", "intel wireless", "intel bluetooth",
                "realtek", "qualcomm", "broadcom", "mediatek", "联发科",
                "synaptics", "elan touchpad", "触摸板", "fingerprint", "指纹",
                "card reader", "读卡器", "usb driver", "serial driver", "串口驱动",
                "主板", "motherboard", "bios", "firmware", "固件",
                "logitech gaming", "razer synapse", "corsair icue" }))
                return "驱动/硬件";
            // 3) 微软/系统组件：发布者微软 + 名称是系统组件（应用类已在默认用户软件）
            bool msPub = pub.Contains("microsoft") || pub.Contains("微软");
            if (msPub && has(new string[] {
                "microsoft windows", "windows sdk", "windows kits", "windows driver kit",
                "windows assessment", "windows deployment", "windows update",
                "microsoft update health", "update health tools", "pc health check",
                "microsoft edge update", "microsoft visual studio installer",
                "visual studio installer", "microsoft .net", "microsoft asp.net",
                "microsoft silverlight", "microsoft xna", "microsoft sql server compact",
                "sql server compact", "microsoft system clr", "system clr types",
                "microsoft report viewer", "microsoft vss", "windows mobile device",
                "windows live", "windows essentials", "microsoft security essentials",
                "windows defender", "microsoft defender", "windows firewall",
                "系统组件", "系统更新", "更新助手" }))
                return "微软/系统组件";
            if (msPub && (n.StartsWith("microsoft windows") || n.StartsWith("windows ")))
                return "微软/系统组件";
            // 4) 其余全部是用户自己安装的软件/工具（含 Office、Edge、OpenVPN、QQ、微信等）
            return "用户软件";
        }
        static int AppCategoryOrder(string cat)
        {
            string[] order = new string[] { "用户软件", "驱动/硬件", "运行库/公用组件", "微软/系统组件" };
            int i = Array.IndexOf(order, cat);
            return i < 0 ? order.Length : i;
        }
        // ---------- 软件卸载扩展管理（安装监视/商店/公用组件/补丁/浏览器扩展） ----------
        void ShowUninstallManager(string kind)
        {
            string title = kind + "管理";
            string descText = "";
            string actionText = "卸载所选";
            string[] cols = new string[] { "名称", "版本/说明", "发布者/位置" };
            if (kind == "安装监视") { descText = "先点「保存快照」记录当前已装软件；装完新软件后再打开这里，列表显示快照后新增的软件，可勾选卸载。"; actionText = "卸载所选新增"; }
            else if (kind == "应用商店组件") descText = "Microsoft Store 应用（当前用户）。勾选后卸载，系统关键组件不在此列。";
            else if (kind == "公用组件") descText = "VC++ 运行库、.NET、DirectX 等程序公用组件。很多软件依赖它们，卸载前确认不再需要。";
            else if (kind == "系统补丁") descText = "已安装的 Windows 更新补丁（KB）。卸载补丁可能降低安全性且需重启。";
            else if (kind == "浏览器扩展") descText = "Chrome/Edge 扩展。删除前请先关闭对应浏览器，否则可能删不干净或被浏览器恢复。";

            using (Form f = new Form())
            {
                f.Text = title;
                f.Width = 920; f.Height = 620;
                f.MinimumSize = new Size(760, 500);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                Label titleL = MakeLabel(title, 24, 16, 16, true);
                f.Controls.Add(titleL);
                Label desc = MakeLabel(descText, 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 40;
                f.Controls.Add(desc);
                ListView lv = new ListView();
                lv.Location = new Point(24, 92);
                lv.View = View.Details; lv.CheckBoxes = true;
                lv.FullRowSelect = true; lv.GridLines = true;
                lv.Columns.Add(cols[0], 380);
                lv.Columns.Add(cols[1], 200);
                lv.Columns.Add(cols[2], 280);
                f.Controls.Add(lv);
                Label status = MakeLabel("读取中…", 24, 0, 10, false);
                status.AutoSize = false; status.Height = 22;
                f.Controls.Add(status);
                // 初始位置先放右下，避免布局前在左上角被标题遮挡闪现
                Button snapshot = MakeButton("保存快照", 420, 520);
                snapshot.Visible = kind == "安装监视";
                Button action = MakeButton(actionText, 582, 520);
                action.BackColor = Color.FromArgb(200, 60, 0); action.ForeColor = Color.White;
                Button close = MakeButton("关闭", 744, 520);
                close.DialogResult = DialogResult.Cancel;
                f.Controls.Add(snapshot); f.Controls.Add(action); f.Controls.Add(close);
                f.CancelButton = close;
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner;
                    int btnY = ch - 16 - BtnH;
                    status.Location = new Point(24, btnY - 30);
                    status.Width = inner;
                    lv.Width = inner;
                    lv.Height = Math.Max(140, btnY - 30 - 8 - 92);
                    lv.Columns[2].Width = Math.Max(140, inner - 380 - 200);
                    if (snapshot.Visible) RightAlignButtons(24 + inner, btnY, snapshot, action, close);
                    else RightAlignButtons(24 + inner, btnY, action, close);
                };
                f.Resize += delegate { layout(); };

                bool busy = false;
                bool noSnapshot = false;
                GuardDialogClose(f, delegate { return busy; },
                    delegate { status.Text = "任务进行中，完成后才能关闭此窗口…"; });
                Func<List<string[]>> load = delegate
                {
                    List<string[]> list = new List<string[]>();
                    if (kind == "应用商店组件")
                    {
                        string outText;
                        int code = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                            + "$ErrorActionPreference='Stop'; Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage } | "
                            + "ForEach-Object { $_.Name + '|' + $_.Version + '|' + $_.Publisher + '|' + $_.PackageFullName }\"",
                            out outText, 180);
                        if (code != 0) throw new Exception("读取应用商店组件失败（退出码 " + code + "）");
                        foreach (string line in (outText ?? "").Replace("\r\n", "\n").Split('\n'))
                        {
                            string[] parts = line.Trim().Split('|');
                            if (parts.Length == 4 && parts[0].Length > 0) list.Add(parts);
                        }
                    }
                    else if (kind == "系统补丁")
                    {
                        string outText;
                        int code = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                            + "$ErrorActionPreference='Stop'; Get-HotFix | ForEach-Object { $_.HotFixID + '|' + $_.Description + '|' + $_.InstalledOn }\"",
                            out outText, 180);
                        if (code != 0) throw new Exception("读取系统补丁失败（退出码 " + code + "）");
                        foreach (string line in (outText ?? "").Replace("\r\n", "\n").Split('\n'))
                        {
                            string[] parts = line.Trim().Split('|');
                            if (parts.Length >= 2 && parts[0].StartsWith("KB"))
                                list.Add(new string[] { parts[0], parts[1], parts.Length > 2 ? parts[2] : "", parts[0] });
                        }
                    }
                    else if (kind == "浏览器扩展")
                    {
                        string local = DesktopLocalAppData();
                        string[][] browsers = new string[][] {
                            new string[] { "Chrome", Path.Combine(local, @"Google\Chrome\User Data") },
                            new string[] { "Edge", Path.Combine(local, @"Microsoft\Edge\User Data") },
                        };
                        foreach (string[] br in browsers)
                        {
                            try
                            {
                                if (!Directory.Exists(br[1])) continue;
                                foreach (string profile in Directory.GetDirectories(br[1]))
                                {
                                    if (IsReparse(profile)) continue;
                                    string extDir = Path.Combine(profile, "Extensions");
                                    if (!Directory.Exists(extDir)) continue;
                                    foreach (string idDir in Directory.GetDirectories(extDir))
                                    {
                                        if (IsReparse(idDir)) continue;
                                        string id = Path.GetFileName(idDir);
                                        if (id.Length < 20) continue;
                                        string name = id, ver = "";
                                        try
                                        {
                                            foreach (string vDir in Directory.GetDirectories(idDir))
                                            {
                                                ver = Path.GetFileName(vDir);
                                                string manifest = Path.Combine(vDir, "manifest.json");
                                                if (File.Exists(manifest))
                                                {
                                                    string json = File.ReadAllText(manifest);
                                                    System.Text.RegularExpressions.Match m =
                                                        System.Text.RegularExpressions.Regex.Match(json,
                                                            "\"name\"\\s*:\\s*\"([^\"]+)\"");
                                                    if (m.Success && !m.Groups[1].Value.StartsWith("__MSG"))
                                                        name = m.Groups[1].Value;
                                                }
                                            }
                                        }
                                        catch { }
                                        list.Add(new string[] { name, ver,
                                            br[0] + " / " + Path.GetFileName(profile), idDir });
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    else
                    {
                        // 公用组件 / 安装监视：读卸载注册表
                        string[][] roots = new string[][] {
                            new string[] { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" },
                            new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" },
                            new string[] { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Uninstall" },
                        };
                        HashSet<string> snap = null;
                        noSnapshot = false;
                        if (kind == "安装监视")
                        {
                            snap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            string snapFile = Path.Combine(Path.GetDirectoryName(AppPaths.BackupDir), "install-snapshot.txt");
                            if (File.Exists(snapFile))
                                foreach (string s in File.ReadAllLines(snapFile)) snap.Add(s.Trim());
                            else noSnapshot = true;
                        }
                        string[] keywords = new string[] { "Visual C++", "Microsoft .NET", ".NET Runtime",
                            ".NET Framework", "DirectX", "Java", "WebView2", "Windows SDK", "运行时", "运行库" };
                        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string[] r in roots)
                        {
                            try
                            {
                                using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                                {
                                    if (root == null) continue;
                                    foreach (string sub in root.GetSubKeyNames())
                                    {
                                        try
                                        {
                                            using (RegistryKey k = root.OpenSubKey(sub))
                                            {
                                                if (k == null) continue;
                                                string name = Convert.ToString(k.GetValue("DisplayName"));
                                                string cmd = Convert.ToString(k.GetValue("UninstallString"));
                                                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(cmd)) continue;
                                                string ver0 = Convert.ToString(k.GetValue("DisplayVersion"));
                                                string pub0 = Convert.ToString(k.GetValue("Publisher"));
                                                if (!seen.Add((name + "|" + ver0 + "|" + pub0).ToLowerInvariant())) continue;
                                                if (kind == "公用组件")
                                                {
                                                    bool hit = false;
                                                    foreach (string kw in keywords)
                                                        if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
                                                    if (!hit) continue;
                                                }
                                                else if (noSnapshot) continue;
                                                else if (snap != null && snap.Contains(name)) continue;
                                                list.Add(new string[] { name, ver0, pub0, cmd,
                                                    r[0], r[1], sub });
                                            }
                                        }
                                        catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    list.Sort(delegate(string[] a, string[] b) { return string.Compare(a[0], b[0], true); });
                    return list;
                };
                Action doLoad = null;
                doLoad = delegate
                {
                    if (busy) return;
                    busy = true; action.Enabled = false; snapshot.Enabled = false;
                    status.Text = "读取中…";
                    Thread th = new Thread(delegate()
                    {
                        List<string[]> items = new List<string[]>();
                        string err = null;
                        try { items = load(); }
                        catch (Exception ex) { err = ex.Message; }
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                lv.BeginUpdate(); lv.Items.Clear();
                                foreach (string[] a in items)
                                {
                                    ListViewItem li = new ListViewItem(a[0]);
                                    li.SubItems.Add(a.Length > 1 ? a[1] : "");
                                    li.SubItems.Add(a.Length > 2 ? a[2] : "");
                                    li.Tag = a;
                                    lv.Items.Add(li);
                                }
                                lv.EndUpdate();
                                status.Text = err != null ? "读取失败：" + err + "（列表未更新为真实结果）"
                                    : kind == "安装监视" && noSnapshot
                                        ? "尚未保存快照，先点「保存快照」记录当前软件，装完新软件后再打开查看新增。"
                                    : kind == "安装监视" && items.Count == 0
                                        ? "没有新增软件。"
                                        : "共 " + items.Count + " 项，勾选后点「" + actionText + "」。";
                                busy = false; action.Enabled = true; snapshot.Enabled = true;
                            });
                        }
                        catch { }
                    });
                    th.IsBackground = true; th.Start();
                };
                snapshot.Click += delegate
                {
                    if (busy) return;
                    try
                    {
                        // 快照存全部已装软件名（不经列表筛选）
                        HashSet<string> nameSet = new HashSet<string>();
                        List<string> names = new List<string>();
                        string[][] roots = new string[][] {
                            new string[] { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" },
                            new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" },
                            new string[] { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Uninstall" },
                        };
                        foreach (string[] r in roots)
                        {
                            try
                            {
                                using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                                {
                                    if (root == null) continue;
                                    foreach (string sub in root.GetSubKeyNames())
                                    {
                                        try
                                        {
                                            using (RegistryKey k = root.OpenSubKey(sub))
                                            {
                                                string name = k == null ? "" : Convert.ToString(k.GetValue("DisplayName"));
                                                if (!string.IsNullOrEmpty(name) && nameSet.Add(name)) names.Add(name);
                                            }
                                        }
                                        catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                        string snapFile = Path.Combine(Path.GetDirectoryName(AppPaths.BackupDir), "install-snapshot.txt");
                        Directory.CreateDirectory(Path.GetDirectoryName(snapFile));
                        string snapTmp = snapFile + ".tmp-" + Guid.NewGuid().ToString("N");
                        File.WriteAllLines(snapTmp, names.ToArray());
                        if (File.Exists(snapFile)) File.Replace(snapTmp, snapFile, null);
                        else File.Move(snapTmp, snapFile);
                        Logger.Log("安装监视快照已保存，共 " + names.Count + " 个软件");
                        status.Text = "快照已保存（" + names.Count + " 个软件）。装完新软件后重新打开本页查看新增。";
                        doLoad();
                    }
                    catch (Exception ex) { status.Text = "保存快照失败：" + ex.Message; }
                };
                action.Click += delegate
                {
                    if (busy) return;
                    List<string[]> sel = new List<string[]>();
                    foreach (ListViewItem li in lv.Items)
                        if (li.Checked && li.Tag is string[]) sel.Add((string[])li.Tag);
                    if (sel.Count == 0) { status.Text = "先勾选要卸载的项。"; return; }
                    StringBuilder confirm = new StringBuilder();
                    confirm.AppendLine("将卸载以下 " + sel.Count + " 项：");
                    for (int ci = 0; ci < sel.Count && ci < 30; ci++)
                        confirm.AppendLine("· " + sel[ci][0]);
                    if (sel.Count > 30) confirm.AppendLine("· …等共 " + sel.Count + " 项");
                    confirm.AppendLine();
                    confirm.AppendLine("确定继续？");
                    if (MessageBox.Show(f, confirm.ToString(), title,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    if (!TryBeginLongTask(title)) return;
                    busy = true; action.Enabled = false; snapshot.Enabled = false; lv.Enabled = false;
                    status.Text = "卸载中…";
                    Thread th = new Thread(delegate()
                    {
                        int ok = 0, fail = 0, uncertain = 0;
                        List<string> fails = new List<string>();
                        foreach (string[] a in sel)
                        {
                            try
                            {
                                string outText; int code;
                                if (kind == "应用商店组件")
                                {
                                    if (!System.Text.RegularExpressions.Regex.IsMatch(a[3], @"^[A-Za-z0-9._\-]+$"))
                                        throw new Exception("包名不合法");
                                    code = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                                        + "$ErrorActionPreference='Stop'; Remove-AppxPackage -Package '" + a[3] + "'\"", out outText, 300);
                                }
                                else if (kind == "系统补丁")
                                {
                                    string kb = a[3].Replace("KB", "").Replace("kb", "");
                                    if (!System.Text.RegularExpressions.Regex.IsMatch(kb, @"^\d+$"))
                                        throw new Exception("KB 编号不合法");
                                    code = Runner.Run("\"%SystemRoot%\\System32\\wusa.exe\" /uninstall /kb:" + kb + " /quiet /norestart",
                                        out outText, 1800);
                                }
                                else if (kind == "浏览器扩展")
                                {
                                    DeleteTreeSafe(a[3]);
                                    if (Directory.Exists(a[3])) throw new Exception("扩展目录删除后仍存在");
                                    code = 0; outText = "";
                                }
                                else
                                {
                                    using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(
                                        new System.Diagnostics.ProcessStartInfo(SysExePath("cmd.exe"), "/c " + a[3])
                                        { UseShellExecute = false, CreateNoWindow = true }))
                                    {
                                        if (proc == null) throw new Exception("卸载程序启动失败");
                                        if (!proc.WaitForExit(1800000))
                                        {
                                            KillProcessTree(proc);
                                            throw new Exception("卸载程序超过 30 分钟未结束，已终止进程树");
                                        }
                                        code = proc.ExitCode;
                                    }
                                    outText = "";
                                }
                                bool codeOk = code == 0 || code == 3010 || code == 1641;
                                // 复查是否真的消失，不凭退出码假报成功
                                bool? still = null;
                                try
                                {
                                    if (kind == "应用商店组件")
                                    {
                                        string o2;
                                        int c2 = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                                            + "if(Get-AppxPackage -Package '" + a[3] + "'){exit 1}else{exit 0}\"",
                                            out o2, 120);
                                        still = c2 == 1 ? true : c2 == 0 ? false : (bool?)null;
                                    }
                                    else if (kind == "系统补丁")
                                    {
                                        string o2;
                                        int c2 = Runner.Run("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \""
                                            + "if(Get-HotFix -Id '" + a[3] + "' -ErrorAction SilentlyContinue){exit 1}else{exit 0}\"",
                                            out o2, 120);
                                        still = c2 == 1 ? true : c2 == 0 ? false : (bool?)null;
                                    }
                                    else if (kind == "浏览器扩展")
                                        still = Directory.Exists(a[3]);
                                    else if (a.Length > 6)
                                    {
                                        for (int w = 0; w < 15; w++)
                                        {
                                            using (RegistryKey k = Reg.OpenKey(a[4], a[5] + "\\" + a[6], false))
                                                still = k != null && !string.IsNullOrEmpty(
                                                    Convert.ToString(k.GetValue("DisplayName")));
                                            if (still != true || !codeOk) break;
                                            Thread.Sleep(2000);
                                        }
                                    }
                                }
                                catch { still = null; }
                                if (still == false && codeOk) ok++;
                                else if (still == false && !codeOk)
                                { ok++; fails.Add(a[0] + "：退出码 " + code + " 但已消失，按已卸载计"); }
                                else if (still == true && (code == 3010 || code == 1641))
                                { ok++; fails.Add(a[0] + "：成功需重启，重启后刷新复查"); }
                                else if (still == true && codeOk)
                                { uncertain++; fails.Add(a[0] + "：退出码 0 但仍存在，未确认卸载"); }
                                else if (still == null && codeOk)
                                { uncertain++; fails.Add(a[0] + "：退出码 0 但复查失败，未确认卸载"); }
                                else { fail++; fails.Add(a[0] + "：退出码 " + code); }
                                Logger.Log(title + "卸载 " + a[0] + " 退出码 " + code
                                    + " 复查仍存在=" + (still == null ? "未知" : still.ToString()));
                            }
                            catch (Exception ex)
                            {
                                fail++; fails.Add(a[0] + "：" + ex.Message);
                                Logger.Log(title + "卸载失败 " + a[0] + " : " + ex.Message);
                            }
                        }
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                busy = false; action.Enabled = true; snapshot.Enabled = true; lv.Enabled = true;
                                EndLongTask();
                                status.Text = "卸载完成：成功 " + ok + " 项，未确认 " + uncertain + " 项，失败 " + fail + " 项。"
                                    + (fails.Count > 0 ? " " + string.Join("；", fails.ToArray()) : "");
                                if (ok > 0)
                                    MarkRestartPending(title + "卸载完成。注销或重启后完全移除。");
                                doLoad();
                            });
                        }
                        catch { EndLongTaskFromWorker(); }
                    });
                    th.IsBackground = true; th.Start();
                };
                MintTheme.Apply(f);
                layout();
                // DPI 缩放后 ClientSize 才定，Shown 时再布局一次确保按钮靠右
                f.Shown += delegate { layout(); doLoad(); };
                f.ShowDialog(this);
            }
        }

        // ---------- 软件卸载 ----------
        void BuildUninstallPage()
        {
            TableLayoutPanel page = new TableLayoutPanel();
            page.Dock = DockStyle.Fill;
            page.ColumnCount = 1; page.RowCount = 3;
            // 列宽必须百分比：不设时按内容自适应，内容宽于窗口会把靠右按钮推出右边缘。
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Margin = new Padding(0); page.Padding = new Padding(0);
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            content.Controls.Add(page);

            Panel bar = new Panel(); bar.Dock = DockStyle.Fill;
            // 搜索占位提示在框内，无框外标签；圆角等高 32
            MintSearchPanel searchWrap = new MintSearchPanel();
            searchWrap.Location = new Point(12, 44);
            searchWrap.Width = 280; searchWrap.Height = BtnH;
            TextBox search = new TextBox();
            search.BorderStyle = BorderStyle.None;
            search.BackColor = MintTheme.Salt;
            SetPlaceholder(search, "搜索软件名称");
            search.Location = new Point(6,
                Math.Max(0, (BtnH - search.PreferredHeight) / 2));
            search.Width = 280 - 12;
            searchWrap.Controls.Add(search);
            searchWrap.Click += delegate { search.Focus(); };
            bar.Controls.Add(searchWrap);
            string[] mgrNames = new string[] { "安装监视", "应用商店组件", "公用组件", "系统补丁", "浏览器扩展" };
            List<Button> mgrButtons = new List<Button>();
            for (int mi = 0; mi < mgrNames.Length; mi++)
            {
                Button mb = MakeButton(mgrNames[mi], 0, 44);
                mb.Width = 104;
                string mgr = mgrNames[mi];
                mb.Click += delegate { if (!applying) ShowUninstallManager(mgr); };
                bar.Controls.Add(mb);
                mgrButtons.Add(mb);
            }
            Action layoutBar = delegate
            {
                int right = bar.ClientSize.Width - 12;
                if (right <= 0) return;
                RightAlignButtons(12, right, 44, mgrButtons.ToArray());
                // 搜索框填按钮组左侧剩余宽：最小窗口下固定 280 会与
                // 按钮组重叠约 46px，按剩余宽缩窄（下限 140），
                // 窗口放大后恢复 280。
                int btnLeft = mgrButtons.Count > 0 ? mgrButtons[0].Left : right;
                searchWrap.Width = Math.Max(140,
                    Math.Min(280, btnLeft - 12 - searchWrap.Left));
                search.Width = Math.Max(40, searchWrap.ClientSize.Width - 12);
            };
            bar.Resize += delegate { layoutBar(); };
            layoutBar();
            page.Controls.Add(bar, 0, 0);

            ListView lv = new ListView();
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.CheckBoxes = true;
            lv.FullRowSelect = true;
            lv.GridLines = true;
            lv.ShowGroups = true;
            lv.Columns.Add("软件名称", 380);
            lv.Columns.Add("分类", 130);
            lv.Columns.Add("版本", 120);
            lv.Columns.Add("发布者", 220);
            // 发布者列拉满剩余宽度，不留右侧空白栏
            lv.Resize += delegate
            {
                int w = lv.ClientSize.Width - 380 - 130 - 120
                    - SystemInformation.VerticalScrollBarWidth - 4;
                if (w > 120) lv.Columns[3].Width = w;
            };
            page.Controls.Add(lv, 0, 1);

            // 条目: 名称/版本/发布者/卸载命令/注册表 hive/路径/子键名，
            // 后三项供卸载后复查注册表项是否真的消失
            Func<List<string[]>> loadApps = delegate
            {
                List<string[]> list = new List<string[]>();
                string[][] roots = new string[][] {
                    new string[] { "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" },
                    new string[] { "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" },
                    new string[] { "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Uninstall" },
                };
                HashSet<string> seen = new HashSet<string>();
                foreach (string[] r in roots)
                {
                    try
                    {
                        using (RegistryKey root = Reg.OpenKey(r[0], r[1], false))
                        {
                            if (root == null) continue;
                            foreach (string sub in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (RegistryKey k = root.OpenSubKey(sub))
                                    {
                                        if (k == null) continue;
                                        string name = Convert.ToString(k.GetValue("DisplayName"));
                                        string cmd = Convert.ToString(k.GetValue("UninstallString"));
                                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(cmd)) continue;
                                        if (Convert.ToString(k.GetValue("SystemComponent")) == "1") continue;
                                        string version = Convert.ToString(k.GetValue("DisplayVersion"));
                                        string publisher = Convert.ToString(k.GetValue("Publisher"));
                                        // 去重键：名称+版本+发布者（同名不同版本/发布者不误去重）
                                        string dedupKey = (name + "|" + version + "|" + publisher)
                                            .ToLowerInvariant();
                                        if (!seen.Add(dedupKey)) continue;
                                        string installLoc = Convert.ToString(k.GetValue("InstallLocation"));
                                        // 分类/排序序在加载时算好存入，搜索重建
                                        // 不再逐比较重算分类（原比较器每比一次
                                        // 算两遍 AppCategory 并分配关键词数组）。
                                        string cat = AppCategory(name, publisher);
                                        list.Add(new string[] { name, version, publisher, cmd, r[0], r[1], sub, installLoc,
                                            cat, AppCategoryOrder(cat).ToString() });
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
                list.Sort(delegate(string[] a, string[] b)
                {
                    int c = int.Parse(a[9]).CompareTo(int.Parse(b[9]));
                    if (c != 0) return c;
                    return string.Compare(a[0], b[0], true);
                });
                return list;
            };
            // 后台加载：三处 Uninstall 注册表枚举不卡切页，列表先出
            // 占位，读完回填。刷新按钮重建页面重新加载。
            List<string[]> apps = new List<string[]>();
            bool appsLoaded = false;
            string appsLoadError = null;
            // 复查：卸载注册表项是否仍在（读失败按仍在处理，不假报已卸载）
            Func<string[], bool> stillRegistered = delegate(string[] a)
            {
                try
                {
                    using (RegistryKey k = Reg.OpenKey(a[4], a[5] + "\\" + a[6], false))
                    {
                        if (k == null) return false;
                        return !string.IsNullOrEmpty(Convert.ToString(k.GetValue("DisplayName")));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("卸载复查注册表失败 " + a[0] + " : " + ex.Message);
                    return true;
                }
            };

            HashSet<string> checkedApps = new HashSet<string>();
            Label hint = null;
            Action fill = delegate
            {
                foreach (ListViewItem old in lv.Items)
                {
                    string[] oa = old.Tag as string[];
                    if (oa == null || oa.Length < 7) continue;
                    string k0 = oa[4] + "|" + oa[5] + "|" + oa[6];
                    if (old.Checked) checkedApps.Add(k0); else checkedApps.Remove(k0);
                }
                string kw = search.Text.Trim();
                lv.BeginUpdate();
                try { lv.Items.Clear(); lv.Groups.Clear();
                Dictionary<string, ListViewGroup> groups = new Dictionary<string, ListViewGroup>();
                List<ListViewItem> rows = new List<ListViewItem>();
                foreach (string[] a in apps)
                {
                    string cat = a.Length > 8 ? a[8] : AppCategory(a[0], a[2]);
                    if (kw.Length > 0 && a[0].IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0
                        && cat.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    ListViewGroup grp;
                    if (!groups.TryGetValue(cat, out grp))
                    {
                        grp = new ListViewGroup(cat);
                        groups[cat] = grp;
                        lv.Groups.Add(grp);
                    }
                    ListViewItem li = new ListViewItem(a[0]);
                    li.Group = grp;
                    li.SubItems.Add(cat); li.SubItems.Add(a[1]); li.SubItems.Add(a[2]);
                    li.Tag = a;
                    li.Checked = checkedApps.Contains(a[4] + "|" + a[5] + "|" + a[6]);
                    rows.Add(li);
                }
                lv.Items.AddRange(rows.ToArray());
                }
                finally { lv.EndUpdate(); }
                if (hint != null && !hint.IsDisposed)
                    hint.Text = appsLoadError != null
                        ? "软件列表读取失败：" + appsLoadError + "（未确认已装软件）"
                        : !appsLoaded
                        ? "正在读取已安装软件列表…"
                        : kw.Length > 0
                        ? "筛选 " + lv.Items.Count + " / 共 " + apps.Count
                            + " 个软件（已勾选 " + checkedApps.Count + " 个，搜索不丢勾选）。"
                        : "共 " + apps.Count + " 个软件。勾选后点卸载，会依次运行各自的卸载程序。";
            };
            // 搜索防抖 200ms：连续输入不逐键全量重建列表。
            System.Windows.Forms.Timer searchDebounce =
                new System.Windows.Forms.Timer();
            searchDebounce.Interval = 200;
            searchDebounce.Tick += delegate
            {
                searchDebounce.Stop();
                if (!lv.IsDisposed && !applying) fill();
            };
            lv.Disposed += delegate { searchDebounce.Stop(); searchDebounce.Dispose(); };
            search.TextChanged += delegate
            {
                if (applying) return;
                searchDebounce.Stop(); searchDebounce.Start();
            };
            fill();
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                List<string[]> loaded = null;
                try { loaded = loadApps(); }
                catch (Exception ex) { appsLoadError = ex.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (lv.IsDisposed) return;
                        if (loaded != null) apps = loaded;
                        appsLoaded = true;
                        fill();
                    });
                }
                catch { }
            });

            Panel bottom = new Panel(); bottom.Dock = DockStyle.Fill;
            hint = MakeLabel("正在读取已安装软件列表…", 12, 16, 9.5f, false);
            bottom.Controls.Add(hint);
            bool uninstallBusy = false;
            Button refresh = MakeButton("刷新", 0, 10);
            refresh.Click += delegate { if (!uninstallBusy && !applying) ShowModule("软件卸载"); };
            bottom.Controls.Add(refresh);
            Button uninstall = MakeButton("卸载所选", 0, 10);
            uninstall.BackColor = Color.FromArgb(200, 60, 0); uninstall.ForeColor = Color.White;
            uninstall.Click += delegate
            {
                if (uninstallBusy) return;
                // 同步当前可见勾选，再按全部已勾选（含搜索隐藏的）卸载，
                // 与提示的已勾选数一致，不漏卸也不误以为已卸。
                foreach (ListViewItem li in lv.Items)
                {
                    string[] oa = li.Tag as string[];
                    if (oa == null || oa.Length < 7) continue;
                    string k0 = oa[4] + "|" + oa[5] + "|" + oa[6];
                    if (li.Checked) checkedApps.Add(k0); else checkedApps.Remove(k0);
                }
                List<string[]> sel = new List<string[]>();
                foreach (string[] a in apps)
                    if (checkedApps.Contains(a[4] + "|" + a[5] + "|" + a[6])) sel.Add(a);
                if (sel.Count == 0) { hint.Text = "先勾选要卸载的软件。"; return; }
                string listMsg = "将依次卸载以下 " + sel.Count + " 个软件（逐个运行、等上一个结束再下一个）：\n";
                for (int ci = 0; ci < sel.Count && ci < 30; ci++)
                {
                    string[] a = sel[ci];
                    listMsg += "· " + a[0]
                        + (a[1].Length > 0 ? " " + a[1] : "")
                        + (a[2].Length > 0 ? "（" + a[2] + "）" : "") + "\n";
                }
                if (sel.Count > 30) listMsg += "· …等共 " + sel.Count + " 个\n";
                listMsg += "\n卸载程序可能弹出确认窗口，请按提示操作。确定继续？";
                if (MessageBox.Show(listMsg, "确认卸载",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!TryBeginLongTask("软件卸载")) return;
                uninstallBusy = true;
                // 忙时禁搜索框（含外框点击聚焦）/列表/按钮，防中途改筛选
                uninstall.Enabled = false; refresh.Enabled = false; lv.Enabled = false;
                search.Enabled = false; searchWrap.Enabled = false;
                hint.Text = "卸载中…";
                Thread th = new Thread(delegate()
                {
                    int ok = 0, fail = 0, uncertain = 0;
                    bool needReboot = false;
                    List<string> failures = new List<string>();
                    List<string> notes = new List<string>();
                    List<string[]> doneApps = new List<string[]>();
                    try
                    {
                    foreach (string[] a in sel)
                    {
                        try
                        {
                            string appName = a[0];
                            Logger.Log("卸载软件 " + appName);
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                { hint.Text = "卸载中：" + appName + "（等待卸载程序结束）"; });
                            }
                            catch { }
                            int exitCode = -1;
                            using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(
                                new System.Diagnostics.ProcessStartInfo(SysExePath("cmd.exe"), "/c " + a[3])
                                { UseShellExecute = false, CreateNoWindow = true }))
                            {
                                if (proc == null) throw new Exception("卸载程序启动失败");
                                // 串行等待但设上限：卸载程序挂死不能无限
                                // 锁住整页/关窗，60 分钟超时终止进程树。
                                if (!proc.WaitForExit(60 * 60 * 1000))
                                {
                                    KillProcessTree(proc);
                                    throw new Exception("卸载程序超过 60 分钟未结束，已终止进程树");
                                }
                                exitCode = proc.ExitCode;
                            }
                            Logger.Log("卸载结束 " + a[0] + " 退出码 " + exitCode);
                            // 3010=成功需重启 1641=成功且已发起重启，都算成功
                            bool codeOk = exitCode == 0 || exitCode == 3010 || exitCode == 1641;
                            if (exitCode == 3010 || exitCode == 1641) needReboot = true;
                            // 复查注册表：引导程序常先返回 0、子进程还在卸，
                            // 项仍在时最多等 30 秒再判定，不凭退出码假报成功
                            bool still = stillRegistered(a);
                            if (still && codeOk)
                            {
                                try
                                {
                                    BeginInvoke((MethodInvoker)delegate
                                    { hint.Text = "复查中：" + appName + "（等待卸载子进程完成）"; });
                                }
                                catch { }
                                for (int w = 0; w < 15 && still; w++)
                                {
                                    Thread.Sleep(2000);
                                    still = stillRegistered(a);
                                }
                            }
                            if (!still && codeOk) { ok++; doneApps.Add(a); }
                            else if (!still && !codeOk)
                            {
                                ok++; doneApps.Add(a);
                                notes.Add(a[0] + "：退出码 " + exitCode + "，但注册表项已消失，按已卸载计");
                                Logger.Log("卸载复查 " + a[0] + " 退出码 " + exitCode + " 但注册表项已消失");
                            }
                            else if (still && (exitCode == 3010 || exitCode == 1641))
                            {
                                ok++;
                                notes.Add(a[0] + "：退出码 " + exitCode
                                    + "（成功需重启），注册表项重启后应消失，请重启后刷新复查");
                            }
                            else if (still && codeOk)
                            {
                                uncertain++;
                                failures.Add(a[0] + "：退出码 0 但注册表项仍存在（可能取消、卸载未完成或残留），未确认卸载");
                                Logger.Log("卸载未确认 " + a[0] + " 退出码 0 但注册表项仍存在");
                            }
                            else
                            {
                                fail++;
                                failures.Add(a[0] + "：退出码 " + exitCode
                                    + "（可能取消或卸载失败），注册表项仍存在");
                            }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            failures.Add(a[0] + "：" + ex.Message);
                            Logger.Log("卸载失败 " + a[0] + " : " + ex.Message);
                        }
                    }
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        failures.Add("卸载异常中断：" + ex.Message);
                        Logger.Log("软件卸载异常: " + ex.Message);
                    }
                    finally
                    {
                        // 完成后按注册表重读列表复查，不留已卸软件的假行
                        List<string[]> fresh = null;
                        try { fresh = loadApps(); }
                        catch (Exception ex) { Logger.Log("卸载后重读软件列表失败: " + ex.Message); }
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                string msg = "";
                                try
                                {
                                    if (fresh != null) { apps = fresh; fill(); }
                                    hint.Text = "卸载完成：成功 " + ok + " 个，未确认 " + uncertain
                                        + " 个，失败/取消 " + fail + " 个。共 " + apps.Count + " 个软件。"
                                        + (needReboot ? "有软件需要重启后完全移除。" : "");
                                    msg = "卸载完成：成功 " + ok + " 个，未确认 " + uncertain
                                        + " 个，失败/取消 " + fail + " 个。"
                                        + (needReboot ? "\n有软件需要重启后完全移除。" : "");
                                    if (notes.Count > 0)
                                        msg += "\n" + string.Join("\n", notes.ToArray());
                                    if (failures.Count > 0)
                                        msg += "\n" + string.Join("\n", failures.ToArray());
                                    msg += "\n列表已按注册表刷新。";
                                }
                                finally
                                {
                                    uninstallBusy = false;
                                    uninstall.Enabled = true; refresh.Enabled = true; lv.Enabled = true;
                                    search.Enabled = true; searchWrap.Enabled = true;
                                    EndLongTask();
                                }
                                MessageBox.Show(msg, "卸载结果");
                                if (doneApps.Count > 0) OfferLeftoverCleanup(doneApps);
                                if (ok > 0)
                                    MarkRestartPending(needReboot
                                        ? "软件卸载完成，有软件需要重启后完全移除。"
                                        : "软件卸载完成。注销或重启后完全生效。");
                            });
                        }
                        catch (Exception ex) { Logger.Log("软件卸载回调失败: " + ex.Message); uninstallBusy = false; EndLongTaskFromWorker(); }
                    }
                });
                th.IsBackground = true;
                th.Start();
            };
            bottom.Controls.Add(uninstall);
            // 两按钮等大、整组靠右对齐，缩放时重排。
            Action layoutBottom = delegate
            {
                int y = Math.Max(0, (bottom.ClientSize.Height - BtnH) / 2);
                int right = bottom.ClientSize.Width - 12;
                RightAlignButtons(12, right, y, refresh, uninstall);
                hint.Width = Math.Max(80, refresh.Left - 24);
                hint.AutoSize = false; hint.Height = 32;
            };
            bottom.Resize += delegate { layoutBottom(); };
            layoutBottom();
            page.Controls.Add(bottom, 0, 2);
        }

        // ---------- Windows 工具（扫描本机实际存在的系统工具） ----------
        class WinToolEntry
        {
            public string Name;   // 显示名
            public string File;   // 启动文件（.lnk 快捷方式或 exe）；"::run" = 运行对话框
            public string Args;   // 启动参数（.msc 经 mmc.exe 打开）
            public string Check;  // 实际目标路径（提示用）
        }

        // x86=true 取 SysWOW64（32 位工具），否则 System32；
        // 本程序若以 32 位运行在 64 位系统上，用 Sysnative 绕过重定向拿 64 位工具。
        static string SysDir(bool x86)
        {
            string root = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(root)) root = @"C:\Windows";
            if (x86)
                return Path.Combine(root, Environment.Is64BitOperatingSystem ? "SysWOW64" : "System32");
            return Path.Combine(root,
                Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
                    ? "Sysnative" : "System32");
        }

        static string FirstExisting(params string[] paths)
        {
            foreach (string p in paths)
            {
                try { if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p; }
                catch { }
            }
            return null;
        }

        static WinToolEntry ExeTool(string name, params string[] candidates)
        {
            WinToolEntry e = new WinToolEntry();
            e.Name = name;
            e.File = FirstExisting(candidates);
            e.Check = e.File ?? (candidates.Length > 0 ? candidates[0] : "");
            return e;
        }

        static WinToolEntry MscTool(string name, string mscName)
        {
            WinToolEntry e = new WinToolEntry();
            e.Name = name;
            string msc = Path.Combine(SysDir(false), mscName);
            e.Check = msc;
            if (File.Exists(msc))
            {
                e.File = Path.Combine(SysDir(false), "mmc.exe");
                e.Args = "\"" + msc + "\"";
            }
            return e;
        }

        // 开始菜单快捷方式文件名在部分系统上是英文，映射成中文显示名
        // （同时与下方探测项同名去重）。
        static readonly Dictionary<string, string> WinToolZhNames =
            new Dictionary<string, string>
        {
            { "iscsi initiator", "iSCSI 发起程序" },
            { "odbc data sources (32-bit)", "ODBC 数据源（32 位）" },
            { "odbc data sources (64-bit)", "ODBC 数据源（64 位）" },
            { "windows powershell", "Windows PowerShell 5.1" },
            { "windows powershell (x86)", "Windows PowerShell 5.1（x86）" },
            { "windows powershell ise", "Windows PowerShell ISE 5.1" },
            { "windows powershell ise (x86)", "Windows PowerShell ISE 5.1（x86）" },
            { "windows memory diagnostic", "Windows 内存诊断" },
            { "memory diagnostics tool", "Windows 内存诊断" },
            { "event viewer", "事件查看器" },
            { "task manager", "任务管理器" },
            { "task scheduler", "任务计划程序" },
            { "command prompt", "命令提示符" },
            { "character map", "字符映射表" },
            { "performance monitor", "性能监视器" },
            { "recovery drive", "恢复驱动器" },
            { "print management", "打印管理" },
            { "control panel", "控制面板" },
            { "services", "服务" },
            { "local security policy", "本地安全策略" },
            { "registry editor", "注册表编辑器" },
            { "defragment and optimize drives", "碎片整理和优化驱动器" },
            { "disk cleanup", "磁盘清理" },
            { "system information", "系统信息" },
            { "system configuration", "系统配置" },
            { "component services", "组件服务" },
            { "computer management", "计算机管理" },
            { "resource monitor", "资源监视器" },
            { "remote desktop connection", "远程桌面连接" },
            { "windows defender firewall with advanced security", "高级安全 Windows Defender 防火墙" },
            { "device manager", "设备管理器" },
            { "disk management", "磁盘管理" },
            { "group policy editor", "组策略编辑器" },
            { "local users and groups", "本地用户和组" },
            { "windows media player legacy", "Windows Media Player Legacy" },
        };

        static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s)
                if (c >= '\u4e00' && c <= '\u9fff') return true;
            return false;
        }

        static Type wshType;
        static object wshShell;
        // 解析 .lnk 目标（WScript.Shell），失败返回 null；args 输出快捷方式参数。
        // Shell COM 实例复用：原每 .lnk 新建一个，扫描几十个快捷方式
        // 逐个建/释 COM 对象是工具页切页卡顿主因。
        static string ResolveLnkTarget(string lnk, out string args)
        {
            args = "";
            try
            {
                if (wshShell == null)
                {
                    wshType = Type.GetTypeFromProgID("WScript.Shell");
                    wshShell = Activator.CreateInstance(wshType);
                }
                Type shell = wshType;
                object ws = wshShell;
                object sc = null;
                try
                {
                    sc = shell.InvokeMember("CreateShortcut",
                        System.Reflection.BindingFlags.InvokeMethod, null, ws,
                        new object[] { lnk });
                    Type sct = sc.GetType();
                    object target = sct.InvokeMember("TargetPath",
                        System.Reflection.BindingFlags.GetProperty, null, sc, null);
                    object a = sct.InvokeMember("Arguments",
                        System.Reflection.BindingFlags.GetProperty, null, sc, null);
                    args = Convert.ToString(a) ?? "";
                    string t = Convert.ToString(target);
                    if (string.IsNullOrEmpty(t)) return null;
                    return Environment.ExpandEnvironmentVariables(t);
                }
                finally
                {
                    if (sc != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(sc);
                    // ws 复用不释放（进程退出自动回收）
                }
            }
            catch { return null; }
        }

        // 去重键：路径小写，Sysnative 归一为 System32（与快捷方式目标对齐）。
        static string WinToolKey(string path, string args)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Replace('/', '\\').ToLowerInvariant();
            p = p.Replace(@"\sysnative\", @"\system32\");
            return p + "|" + (args ?? "").Trim().ToLowerInvariant();
        }

        // 扫描当前系统实际存在的 Windows 工具：
        // 1) 开始菜单「Windows 工具 / 管理工具」文件夹里的快捷方式（本机有什么显示什么）；
        // 2) System32 常见工具探测补齐（快捷方式里没有的，如控制面板、运行）；
        // 只保留目标文件真实存在的，按名称排序。
        static List<WinToolEntry> winToolsCache;
        static List<WinToolEntry> ScanWinTools()
        {
            // 工具集一次运行内基本不变：缓存扫描结果，切回页面不重扫
            // 开始菜单/COM 解析。重启软件即刷新。
            if (winToolsCache != null) return winToolsCache;
            List<WinToolEntry> tools = new List<WinToolEntry>();
            HashSet<string> seenNames = new HashSet<string>();
            HashSet<string> seenTargets = new HashSet<string>();

            string[] bases = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            };
            string[] folders = new string[]
            {
                "Windows 工具", "Windows Tools",
                "Windows 管理工具", "Windows Administrative Tools",
                "管理工具", "Administrative Tools", "Windows 系统工具",
            };
            foreach (string baseDir in bases)
            {
                if (string.IsNullOrEmpty(baseDir)) continue;
                foreach (string folder in folders)
                {
                    string dir = Path.Combine(baseDir, folder);
                    string[] lnks;
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        List<string> lnkList = new List<string>();
                        foreach (string fp in EnumerateFilesRecursive(dir, null))
                            if (fp.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) lnkList.Add(fp);
                        lnks = lnkList.ToArray();
                    }
                    catch { continue; }
                    foreach (string lnk in lnks)
                    {
                        string raw = Path.GetFileNameWithoutExtension(lnk);
                        string name = raw;
                        string zh;
                        bool mapped = WinToolZhNames.TryGetValue(raw.ToLowerInvariant(), out zh);
                        if (mapped) name = zh;
                        // 只有英文名且无中文映射的工具不显示（如 dfrgui、RecoveryDrive、
                        // Security Configuration Management）；有中文映射的保留，
                        // 被隐藏的目标仍可由下方中文名探测项补齐。
                        if (!mapped && !HasCjk(raw)) continue;
                        if (seenNames.Contains(name.ToLowerInvariant())) continue;
                        string args;
                        string target = ResolveLnkTarget(lnk, out args);
                        // 目标未解析/已不存在的快捷方式不算本机有的工具，跳过
                        if (string.IsNullOrEmpty(target)
                            || (!File.Exists(target) && !Directory.Exists(target)))
                            continue;
                        // 快捷方式目标只认系统/程序目录：用户开始菜单里
                        // 被放入的同名 .lnk 指向别处时不冒充系统工具
                        // 以管理员权限启动。
                        string tFull;
                        try { tFull = Path.GetFullPath(target); } catch { continue; }
                        bool trusted = false;
                        foreach (string td in new string[] {
                            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                            if (!string.IsNullOrEmpty(td) && tFull.StartsWith(
                                td.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                                trusted = true;
                        if (!trusted) continue;
                        string key = WinToolKey(target, args);
                        if (key.Length > 1 && seenTargets.Contains(key)) continue;
                        WinToolEntry e = new WinToolEntry();
                        e.Name = name;
                        e.File = lnk; // 直接启动快捷方式，保留其参数/工作目录
                        e.Check = target + (string.IsNullOrEmpty(args) ? "" : " " + args);
                        tools.Add(e);
                        seenNames.Add(name.ToLowerInvariant());
                        if (key.Length > 1) seenTargets.Add(key);
                    }
                }
            }

            string sys = SysDir(false), wow = SysDir(true);
            string root = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(root)) root = @"C:\Windows";
            string pf = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(pf)) pf = Environment.GetEnvironmentVariable("ProgramFiles");
            string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            if (string.IsNullOrEmpty(pf86)) pf86 = pf;
            string ps = @"WindowsPowerShell\v1.0\powershell.exe";
            string ise = @"WindowsPowerShell\v1.0\powershell_ise.exe";

            List<WinToolEntry> probes = new List<WinToolEntry>();
            probes.Add(ExeTool("iSCSI 发起程序", Path.Combine(sys, "iscsicpl.exe")));
            probes.Add(ExeTool("ODBC 数据源（32 位）", Path.Combine(wow, "odbcad32.exe")));
            if (Environment.Is64BitOperatingSystem)
                probes.Add(ExeTool("ODBC 数据源（64 位）", Path.Combine(sys, "odbcad32.exe")));
            probes.Add(ExeTool("Windows Media Player Legacy",
                Path.Combine(pf86, @"Windows Media Player\wmplayer.exe"),
                Path.Combine(pf, @"Windows Media Player\wmplayer.exe")));
            probes.Add(ExeTool("Windows PowerShell 5.1", Path.Combine(sys, ps)));
            probes.Add(ExeTool("Windows PowerShell 5.1（x86）", Path.Combine(wow, ps)));
            probes.Add(ExeTool("Windows PowerShell ISE 5.1", Path.Combine(sys, ise)));
            probes.Add(ExeTool("Windows PowerShell ISE 5.1（x86）", Path.Combine(wow, ise)));
            probes.Add(ExeTool("Windows 内存诊断", Path.Combine(sys, "mdsched.exe")));
            probes.Add(MscTool("事件查看器", "eventvwr.msc"));
            probes.Add(ExeTool("任务管理器", Path.Combine(sys, "taskmgr.exe")));
            probes.Add(MscTool("任务计划程序", "taskschd.msc"));
            probes.Add(ExeTool("命令提示符", Path.Combine(sys, "cmd.exe")));
            probes.Add(ExeTool("字符映射表", Path.Combine(sys, "charmap.exe")));
            probes.Add(MscTool("性能监视器", "perfmon.msc"));
            probes.Add(ExeTool("恢复驱动器", Path.Combine(sys, "RecoveryDrive.exe")));
            probes.Add(MscTool("打印管理", "printmanagement.msc"));
            probes.Add(ExeTool("控制面板", Path.Combine(sys, "control.exe")));
            probes.Add(MscTool("服务", "services.msc"));
            probes.Add(MscTool("本地安全策略", "secpol.msc"));
            probes.Add(ExeTool("注册表编辑器",
                Path.Combine(root, "regedit.exe"), Path.Combine(sys, "regedit.exe")));
            probes.Add(ExeTool("碎片整理和优化驱动器", Path.Combine(sys, "dfrgui.exe")));
            probes.Add(ExeTool("磁盘清理", Path.Combine(sys, "cleanmgr.exe")));
            probes.Add(ExeTool("系统信息", Path.Combine(sys, "msinfo32.exe")));
            probes.Add(ExeTool("系统配置", Path.Combine(sys, "msconfig.exe")));
            probes.Add(MscTool("组件服务", "comexp.msc"));
            probes.Add(MscTool("计算机管理", "compmgmt.msc"));
            probes.Add(ExeTool("资源监视器", Path.Combine(sys, "resmon.exe")));
            probes.Add(MscTool("设备管理器", "devmgmt.msc"));
            probes.Add(MscTool("磁盘管理", "diskmgmt.msc"));
            probes.Add(MscTool("组策略编辑器", "gpedit.msc"));
            probes.Add(MscTool("本地用户和组", "lusrmgr.msc"));
            probes.Add(ExeTool("远程桌面连接", Path.Combine(sys, "mstsc.exe")));
            probes.Add(MscTool("高级安全 Windows Defender 防火墙", "wf.msc"));

            foreach (WinToolEntry e in probes)
            {
                if (e.File == null) continue; // 本机没有就不显示
                if (seenNames.Contains(e.Name.ToLowerInvariant())) continue;
                // .msc 以 msc 路径为目标键，exe 以 exe 路径为目标键，与快捷方式去重
                string key = WinToolKey(e.Check, "");
                if (key.Length > 1 && seenTargets.Contains(key)) continue;
                tools.Add(e);
                seenNames.Add(e.Name.ToLowerInvariant());
                if (key.Length > 1) seenTargets.Add(key);
            }

            if (!seenNames.Contains("运行"))
            {
                WinToolEntry run = new WinToolEntry();
                run.Name = "运行"; run.File = "::run"; run.Check = "Shell 运行对话框";
                tools.Add(run);
            }

            tools.Sort(delegate(WinToolEntry a, WinToolEntry b)
            {
                return string.Compare(a.Name, b.Name,
                    System.Globalization.CultureInfo.CurrentCulture,
                    System.Globalization.CompareOptions.IgnoreCase);
            });
            winToolsCache = tools;
            return tools;
        }

        void LaunchWinTool(WinToolEntry e, Label status)
        {
            try
            {
                if (e.File == "::run")
                {
                    // 运行对话框：Shell.Application.FileRun
                    Type shell = Type.GetTypeFromProgID("Shell.Application");
                    object app = Activator.CreateInstance(shell);
                    try
                    {
                        shell.InvokeMember("FileRun",
                            System.Reflection.BindingFlags.InvokeMethod, null, app, null);
                    }
                    finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(app); }
                }
                else
                {
                    if (!File.Exists(e.File))
                        throw new Exception("工具文件不存在：" + e.File);
                    System.Diagnostics.ProcessStartInfo psi =
                        new System.Diagnostics.ProcessStartInfo(e.File, e.Args ?? "");
                    psi.UseShellExecute = true;
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
                        psi.WorkingDirectory = home;
                    System.Diagnostics.Process.Start(psi);
                }
                Logger.Log("Windows 工具启动 " + e.Name);
                if (status != null) status.Text = "已启动：" + e.Name;
            }
            catch (Exception ex)
            {
                Logger.Log("Windows 工具启动失败 " + e.Name + " : " + ex.Message);
                if (status != null) status.Text = "启动失败：" + e.Name + "（" + ex.Message + "）";
                MessageBox.Show("启动「" + e.Name + "」失败：" + ex.Message, "WinTune",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // 长名称自动缩小字号（10 -> 8），配合换行保证不截断。
        static Font FitToolFont(string text, int width, int height)
        {
            for (float size = 10f; size >= 8f; size -= 0.5f)
            {
                Font f = SharedFont(size, false);
                Size s = TextRenderer.MeasureText(text, f,
                    new Size(Math.Max(10, width - 16), 0),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                if (s.Height <= height - 8) return f;
            }
            return SharedFont(8f, false);
        }

        // ---------- 网速测试（独立菜单页，倒数第 4）----------
        // 内网诊断 / 外网诊断 / 内网测速（填对端 IP，对端开 WinTune
        // 服务端）/ 外网测速（选地区节点 + 单线/多线）。结果显示在本页
        // 并写入日志；后台采集，页面不冻结。按钮等大 150×32 靠右，
        // 选择/输入控件同高 32，薄荷主题由 MintTheme.Apply 统一上色。
        void BuildSpeedPage()
        {
            content.Controls.Add(MakeLabel("网速测试", 24, 20, 16, true));
            Label desc = MakeLabel(
                "内网测速：另一台电脑在本页点「开启内网测速服务端」，本机填它的 IP 测局域网吞吐；不填只查网卡协商速率/网关/设备连通。\r\n"
                + "外网测速：选地区节点与单线/多线测下载/上传（国内为高校测速站，自动就近最接近宽带标称）。结果同时写入日志。",
                24, 52, 10, false);
            desc.AutoSize = false; desc.Height = 40;
            content.Controls.Add(desc);

            // 顶部选择行：标签与字段同宽左对齐（弱化色），字段统一圆角
            // 薄荷描边外框（MintSearchPanel），高 32 与按钮等高、间距 12；
            // 服务端按钮 150×32 靠右，与下方按钮组同风格。字段宽度随窗口
            // 按比例分配（见 layout），窄窗口不重叠。
            Label nodeLabel = MakeLabel("外网节点（地区）", 24, 100, 9.5f, false);
            Label threadLabel = MakeLabel("单线 / 多线", 336, 100, 9.5f, false);
            Label targetLabel = MakeLabel("内网目标（对端 IP，可带端口）", 498, 100, 9.5f, false);
            foreach (Label lb in new Label[] { nodeLabel, threadLabel, targetLabel })
            {
                lb.AutoSize = false;
                lb.Height = 18;
                lb.TextAlign = ContentAlignment.MiddleLeft;
                lb.Tag = "muted";
                content.Controls.Add(lb);
            }

            MintDropDown nodeBox = new MintDropDown();
            nodeBox.Font = SharedFont(10f, false);
            nodeBox.BackColor = MintTheme.Salt;
            nodeBox.ForeColor = MintTheme.Ink;
            foreach (NetDiag.SpeedNode node in NetDiag.SpeedNodes)
                nodeBox.Items.Add(node.Name);
            nodeBox.SelectedIndex = 0;

            MintDropDown threadBox = new MintDropDown();
            threadBox.Font = SharedFont(10f, false);
            threadBox.BackColor = MintTheme.Salt;
            threadBox.ForeColor = MintTheme.Ink;
            threadBox.Items.Add("单线（1 线程）");
            threadBox.Items.Add("多线（4 线程）");
            threadBox.Items.Add("多线（8 线程）");
            threadBox.SelectedIndex = 1;

            TextBox targetBox = new TextBox();
            targetBox.BorderStyle = BorderStyle.None;
            targetBox.Font = SharedFont(10f, false);
            targetBox.BackColor = MintTheme.Salt;
            targetBox.ForeColor = MintTheme.Ink;
            SetPlaceholder(targetBox, "如 192.168.1.10");

            // 内嵌控件在圆角外框内留左右内边距、上下居中；外框宽高由 layout 定。
            Func<Control, MintSearchPanel> wrapField = delegate(Control field)
            {
                MintSearchPanel wrap = new MintSearchPanel();
                wrap.Height = BtnH;
                wrap.Cursor = field is TextBox ? Cursors.IBeam : Cursors.Hand;
                wrap.Controls.Add(field);
                Action fit = delegate
                {
                    int fh = field is TextBox
                        ? ((TextBox)field).PreferredHeight : Math.Max(20, wrap.ClientSize.Height - 8);
                    field.Location = new Point(10,
                        Math.Max(0, (wrap.ClientSize.Height - fh) / 2));
                    field.Width = Math.Max(40, wrap.ClientSize.Width - 20);
                    field.Height = fh;
                };
                wrap.Resize += delegate { fit(); };
                fit();
                content.Controls.Add(wrap);
                return wrap;
            };
            MintSearchPanel nodeWrap = wrapField(nodeBox);
            MintSearchPanel threadWrap = wrapField(threadBox);
            MintSearchPanel targetWrap = wrapField(targetBox);

            Button serverBtn = MakeButton(
                LanSpeedServer.IsRunning ? "关闭内网测速服务端" : "开启内网测速服务端", 0, 122);
            content.Controls.Add(serverBtn);

            TextBox result = new TextBox();
            result.Multiline = true; result.ReadOnly = true;
            result.ScrollBars = ScrollBars.Both;
            result.Font = SharedFont("Consolas", 10f, false);
            result.Text = "点上方按钮开始：内网诊断 / 外网诊断 / 内网测速 / 外网测速。\r\n"
                + LanSpeedServer.StatusText() + "。";
            content.Controls.Add(result);

            Label status = MakeLabel("", 24, 0, 9.5f, false);
            content.Controls.Add(status);

            Button lanDiagBtn = MakeButton("内网诊断", 0, 166);
            Button wanDiagBtn = MakeButton("外网诊断", 0, 166);
            Button lanSpeedBtn = MakeButton("内网测速", 0, 166);
            Button wanSpeedBtn = MakeButton("外网测速", 0, 166);
            wanSpeedBtn.BackColor = Color.FromArgb(0, 120, 110);
            wanSpeedBtn.ForeColor = Color.White;
            content.Controls.Add(lanDiagBtn);
            content.Controls.Add(wanDiagBtn);
            content.Controls.Add(lanSpeedBtn);
            content.Controls.Add(wanSpeedBtn);

            Control[] inputs = new Control[]
            {
                nodeBox, threadBox, targetBox, serverBtn,
                lanDiagBtn, wanDiagBtn, lanSpeedBtn, wanSpeedBtn,
                nodeWrap, threadWrap, targetWrap
            };
            Action<string, Func<string>> run = delegate(string title, Func<string> collect)
            {
                if (!TryBeginLongTask(title)) return;
                foreach (Control c in inputs) c.Enabled = false;
                status.Text = title + "进行中…";
                result.Text = title + "进行中，请稍候…";
                Logger.Log(title + "开始");
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string text = null;
                    string error = null;
                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    try { text = collect(); }
                    catch (Exception ex) { error = ex.Message; }
                    finally
                    {
                        sw.Stop();
                        double secs = sw.Elapsed.TotalSeconds;
                        string elapsed = secs >= 60
                            ? ((int)secs / 60) + " 分 " + ((int)secs % 60) + " 秒"
                            : secs.ToString("0.0") + " 秒";
                        // 失败判定：异常，或结果含明确失败标记。诊断类有
                        // 异常项不等于任务失败，状态文案分开写，不一律「完成」
                        bool failed = error != null;
                        bool hasIssue = false;
                        if (!failed && text != null)
                        {
                            hasIssue = text.IndexOf("✗", StringComparison.Ordinal) >= 0;
                            if (title.IndexOf("测速", StringComparison.Ordinal) >= 0
                                && (text.IndexOf("测速失败", StringComparison.Ordinal) >= 0
                                    || text.IndexOf("都失败", StringComparison.Ordinal) >= 0
                                    || text.IndexOf("端口连不上", StringComparison.Ordinal) >= 0
                                    || text.IndexOf("节点都不可用", StringComparison.Ordinal) >= 0))
                                failed = true;
                        }
                        string shown = error != null
                            ? title + "失败：" + error + "\r\n耗时 " + elapsed + "。"
                            : text + "\r\n耗时 " + elapsed + "。";
                        // 落日志：异常记全文；其余记结论+耗时（NetDiag 内部
                        // 已记结果全文，这里补状态与计时，不重复刷屏）
                        if (error != null)
                            Logger.Log(title + "失败，耗时 " + elapsed + "：" + error);
                        else
                            Logger.Log(title + (failed ? "失败" : hasIssue ? "完成（有异常项）" : "完成")
                                + "，耗时 " + elapsed);
                        string statusText = error != null
                            ? title + "失败 " + DateTime.Now.ToString("HH:mm:ss")
                                + "，耗时 " + elapsed + "，已写入日志。"
                            : title + (failed ? "失败" : hasIssue ? "完成（有异常项，见结果）" : "完成")
                                + " " + DateTime.Now.ToString("HH:mm:ss")
                                + "，耗时 " + elapsed + "，结果已写入日志。";
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                try
                                {
                                    if (!result.IsDisposed)
                                    {
                                        result.Text = shown;
                                        status.Text = statusText;
                                    }
                                }
                                finally
                                {
                                    foreach (Control c in inputs)
                                        if (!c.IsDisposed) c.Enabled = true;
                                    EndLongTask();
                                }
                            });
                        }
                        catch (Exception ex) { Logger.Log(title + "回调失败: " + ex.Message); EndLongTaskFromWorker(); }
                    }
                });
            };
            Func<int> threads = delegate
            {
                return threadBox.SelectedIndex == 0 ? 1
                    : threadBox.SelectedIndex == 2 ? 8 : 4;
            };
            lanDiagBtn.Click += delegate
            { run("内网诊断", delegate { return NetDiag.LanDiagnose(); }); };
            wanDiagBtn.Click += delegate
            { run("外网诊断", delegate { return NetDiag.WanDiagnose(); }); };
            lanSpeedBtn.Click += delegate
            {
                string target = targetBox.Text;
                int t = threads();
                run("内网测速", delegate { return NetDiag.LanSpeedTest(target, t); });
            };
            wanSpeedBtn.Click += delegate
            {
                int node = nodeBox.SelectedIndex;
                int t = threads();
                run("外网测速", delegate { return NetDiag.SpeedTest(node, t); });
            };
            serverBtn.Click += delegate
            {
                if (applying) return;
                try
                {
                    string msg = LanSpeedServer.IsRunning
                        ? LanSpeedServer.Stop() : LanSpeedServer.Start();
                    serverBtn.Text = LanSpeedServer.IsRunning
                        ? "关闭内网测速服务端" : "开启内网测速服务端";
                    status.Text = msg;
                    result.Text = msg + "\r\n本机 IP 见「内网测速」结果的网卡列表，"
                        + "或在首页/网络状态查看；对端填本机 IP 后点「内网测速」。";
                    Logger.Log("内网测速服务端切换：" + msg);
                }
                catch (Exception ex)
                {
                    status.Text = "内网测速服务端操作失败：" + ex.Message;
                    result.Text = "内网测速服务端操作失败：" + ex.Message;
                    Logger.Log("内网测速服务端操作失败: " + ex.Message);
                }
            };

            Action layout = delegate
            {
                if (result.Parent != content) return;
                int cw = content.ClientSize.Width, ch = content.ClientSize.Height;
                if (cw <= 0) cw = 988;
                if (ch <= 0) ch = 714;
                int inner = Math.Max(320, cw - 48);
                desc.Width = inner;
                // 内/外各排一行，每行 4 个控件等大（同宽、高 BtnH=32）、
                // 间距 12、整行靠右对齐（右边缘齐平）：
                // 外网行：节点 + 单线/多线 + 外网诊断 + 外网测速
                // 内网行：内网目标 + 开启服务端 + 内网诊断 + 内网测速
                // 标签与对应字段同 x 同宽。除不尽的余数留在行首，
                // 四控件严格同宽。
                int fieldW = Math.Max(90, (inner - 36) / 4);
                int rowX = 24 + inner - (fieldW * 4 + 36);
                int fx = rowX;
                nodeWrap.Location = new Point(fx, 122);
                nodeWrap.Size = new Size(fieldW, BtnH);
                nodeLabel.Location = new Point(fx, 100); nodeLabel.Width = fieldW;
                fx += fieldW + 12;
                threadWrap.Location = new Point(fx, 122);
                threadWrap.Size = new Size(fieldW, BtnH);
                threadLabel.Location = new Point(fx, 100); threadLabel.Width = fieldW;
                fx += fieldW + 12;
                wanDiagBtn.Location = new Point(fx, 122);
                wanDiagBtn.Size = new Size(fieldW, BtnH);
                fx += fieldW + 12;
                wanSpeedBtn.Location = new Point(fx, 122);
                wanSpeedBtn.Size = new Size(fieldW, BtnH);
                fx = rowX;
                targetWrap.Location = new Point(fx, 188);
                targetWrap.Size = new Size(fieldW, BtnH);
                targetLabel.Location = new Point(fx, 166); targetLabel.Width = fieldW;
                fx += fieldW + 12;
                serverBtn.Location = new Point(fx, 188);
                serverBtn.Size = new Size(fieldW, BtnH);
                serverBtn.Font = FitToolFont(serverBtn.Text, fieldW, BtnH);
                fx += fieldW + 12;
                lanDiagBtn.Location = new Point(fx, 188);
                lanDiagBtn.Size = new Size(fieldW, BtnH);
                fx += fieldW + 12;
                lanSpeedBtn.Location = new Point(fx, 188);
                lanSpeedBtn.Size = new Size(fieldW, BtnH);
                result.Location = new Point(24, 232);
                result.Width = inner;
                result.Height = Math.Max(60, ch - 232 - 44);
                status.Location = new Point(24,
                    Math.Min(ch - 28, 232 + result.Height + 10));
                status.Width = inner;
            };
            contentLayout = layout; // 单槽位，ShowModule 切页先清，处理器不累积
            layout();
        }

        void BuildWinToolsPage()
        {
            List<WinToolEntry> tools = ScanWinTools();

            TableLayoutPanel page = new TableLayoutPanel();
            page.Dock = DockStyle.Fill;
            page.ColumnCount = 1; page.RowCount = 3;
            // 列宽必须百分比：不设时按内容自适应，内容宽于窗口会把靠右按钮推出右边缘。
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Margin = new Padding(0); page.Padding = new Padding(0);
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            content.Controls.Add(page);

            Panel head = new Panel(); head.Dock = DockStyle.Fill;
            head.Controls.Add(MakeLabel("Windows 工具", 24, 12, 16, true));
            Label desc = MakeLabel(
                "已扫描本机 Windows 工具，只显示当前系统实际存在的工具，点击按钮直接启动。\r\n"
                + "内存诊断打开后会询问是否立即重启；命令提示符/PowerShell 随本程序以管理员权限打开。",
                24, 48, 9.5f, false);
            desc.AutoSize = false;
            desc.Size = new Size(900, 40);
            head.Controls.Add(desc);
            page.Controls.Add(head, 0, 0);

            FlowLayoutPanel flow = new FlowLayoutPanel();
            flow.Dock = DockStyle.Fill;
            flow.AutoScroll = true;
            flow.WrapContents = true;
            flow.Padding = new Padding(18, 10, 18, 10);
            page.Controls.Add(flow, 0, 1);

            Label status = MakeLabel("共 " + tools.Count + " 个工具", 24, 6, 9.5f, false);
            Panel foot = new Panel(); foot.Dock = DockStyle.Fill;
            foot.Controls.Add(status);
            page.Controls.Add(foot, 0, 2);

            ToolTip tip = new ToolTip();
            List<Button> buttons = new List<Button>();
            flow.SuspendLayout();
            foreach (WinToolEntry e in tools)
            {
                WinToolEntry entry = e;
                // 网格按钮例外于统一尺寸：等宽等高由下方 layout 按容器平分。
                Button b = MakeButton(entry.Name, 0, 0);
                b.Width = 232; b.Height = 52;
                b.Margin = new Padding(6);
                MintButton mb = b as MintButton;
                if (mb != null) mb.WrapText = true;
                b.Font = FitToolFont(entry.Name, 232, 52);
                tip.SetToolTip(b, entry.Check);
                b.Click += delegate { LaunchWinTool(entry, status); };
                flow.Controls.Add(b);
                buttons.Add(b);
            }
            if (buttons.Count == 0)
                flow.Controls.Add(MakeLabel("未扫描到 Windows 工具。", 6, 6, 10f, false));
            flow.ResumeLayout(false);

            // 所有按钮等宽等高：按容器宽度算列数，平分宽度（窗口缩放时重排）。
            bool sizing = false;
            EventHandler layout = delegate
            {
                if (sizing || buttons.Count == 0) return;
                // ClientSize 已扣除原生垂直滚动条宽度，按钮按可见宽度平分。
                int avail = flow.ClientSize.Width - flow.Padding.Horizontal;
                if (avail < 160) return;
                int cols = Math.Max(1, avail / 244);
                int w = avail / cols - 12; // 减去按钮左右 Margin
                if (w < 120) return;
                sizing = true;
                // 批量改宽挂起布局：原每按钮改宽触发整表 Flow 重排，
                // 拖窗口 O(n²)；挂起后只在恢复时排一次。
                flow.SuspendLayout();
                try
                {
                    foreach (Button b in buttons)
                    {
                        if (b.Width != w)
                        {
                            b.Width = w;
                            b.Height = 52;
                            // FitToolFont 返回共享缓存字体，禁止 Dispose，
                            // 否则其它共用该字体的控件绘制会失效。
                            b.Font = FitToolFont(b.Text, w, 52);
                        }
                    }
                }
                finally { flow.ResumeLayout(true); sizing = false; }
            };
            flow.Resize += layout;
            layout(flow, EventArgs.Empty);
        }
    }
}
