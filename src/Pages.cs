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
        static void RightAlignButtons(int rightEdge, int y, params Button[] buttons)
        {
            int x = rightEdge;
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                if (buttons[i] == null) continue;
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

        // 超时杀进程树：只 Kill cmd.exe 会留下 sfc/dism 子进程继续跑。
        static void KillProcessTree(System.Diagnostics.Process proc)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo("taskkill.exe",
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

        class UserFolder
        {
            public string Name, Guid, RegName;
            public UserFolder(string name, string guid, string regName)
            { Name = name; Guid = guid; RegName = regName; }
        }
        static readonly UserFolder[] Folders = new UserFolder[] {
            new UserFolder("桌面", "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", "Desktop"),
            new UserFolder("文档", "{FDD39AD0-238F-46AF-ADB4-6C85480369C7}", "Personal"),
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
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), f.Name);
        }
        static string MigrateStateFile
        { get { return Path.Combine(AppPaths.BackupDir, "migrate-state.txt"); } }
        // 返回是否落盘成功：调用方据此中止迁移/计数，状态写不进去
        // 还继续移动文件，崩溃后就无从继续/回滚。临时文件+替换，
        // 不留半写的状态文件。
        static bool SaveMigrateState(List<string> lines)
        {
            try
            {
                string dir = Path.GetDirectoryName(MigrateStateFile);
                Directory.CreateDirectory(dir);
                string tmp = MigrateStateFile + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllLines(tmp, lines.ToArray(), Encoding.UTF8);
                    if (File.Exists(MigrateStateFile)) File.Replace(tmp, MigrateStateFile, null);
                    else File.Move(tmp, MigrateStateFile);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log("保存迁移状态失败: " + ex.Message);
                return false;
            }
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
                if (!Path.IsPathRooted(path)) { error = "不是完整路径（需带盘符）"; return false; }
                string full = Path.GetFullPath(path);
                string root = Path.GetPathRoot(full);
                string rest = full.Substring(root.Length);
                foreach (string seg in rest.Split('\\'))
                {
                    if (seg.Length == 0) continue;
                    if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || seg.EndsWith(".") || seg.EndsWith(" "))
                    { error = "目录名不合法：" + seg; return false; }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // 同步已知文件夹指向：Known Folder API + User Shell Folders/Shell Folders 注册表。
        static bool SyncKnownFolder(UserFolder f, string dst)
        {
            bool apiOk = SetKnownFolder(f, dst);
            Reg.Write(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", f.Guid, "STRING", dst, null), dst);
            Reg.Write(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", f.RegName, "STRING", dst, null), dst);
            Reg.Write(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", f.Guid, "STRING", dst, null), dst);
            Reg.Write(new RegEntry("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", f.RegName, "STRING", dst, null), dst);
            // 回读校验：写了不等于生效（策略改写/权限），回读不是
            // 目标路径就抛错计失败，不报「已切换指向」的假成功。
            string back = Reg.Read(new RegEntry("HKCU",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                f.RegName, "STRING", null, null));
            if (!string.Equals((back ?? "").TrimEnd('\\'), dst.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
                throw new Exception("已知文件夹指向回读不一致（当前 "
                    + (string.IsNullOrEmpty(back) ? "<空>" : back) + "，应为 " + dst + "）");
            return apiOk;
        }

        class MoveResult
        {
            public int Moved, Failed, Backups, HashChecked, HashOk;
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
        // onProgress(已枚举文件数) 每目录回调一次，调用方节流刷 UI
        static List<string> EnumerateFilesRecursive(string root, List<string> errors,
            Action<int> onProgress)
        {
            List<string> files = new List<string>();
            if (!Directory.Exists(root)) return files;
            Stack<string> stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try { files.AddRange(Directory.GetFiles(dir)); }
                catch (Exception ex)
                {
                    if (errors != null) errors.Add("无法读取目录 " + dir + "：" + ex.Message);
                }
                try
                {
                    foreach (string sub in Directory.GetDirectories(dir)) stack.Push(sub);
                }
                catch (Exception ex)
                {
                    if (errors != null) errors.Add("无法列子目录 " + dir + "：" + ex.Message);
                }
                if (onProgress != null) onProgress(files.Count);
            }
            return files;
        }

        // 移动一棵目录树：目标同名文件先改名备份（.wintune-bak-时间戳）不直接覆盖；
        // 单文件失败计数并记清单，不中断其余文件。files 为 null 时现场枚举。
        // 源目录不存在计失败（不建空目标冒充迁移成功）；
        // 移动后大小/哈希校验失败不把坏文件留在目标位置冒充好文件：
        // 先移回源位置，移不回则改名 .wintune-bad-时间戳 隔离并报路径；
        // onFile 只在文件真正成功后回调，进度只算成功文件。
        static MoveResult MoveTree(string src, string dst, List<string> files,
            Dictionary<string, string> hashes, List<string> errors,
            Action<string, long> onFile)
        {
            MoveResult r = new MoveResult();
            if (!Directory.Exists(src))
            {
                r.Failed++;
                if (errors != null) errors.Add("源目录不存在，未移动：" + src);
                Logger.Log("迁移源目录不存在 " + src);
                return r;
            }
            Directory.CreateDirectory(dst);
            if (files == null)
            {
                List<string> enumErrors = new List<string>();
                files = EnumerateFilesRecursive(src, enumErrors);
                if (enumErrors.Count > 0)
                {
                    // 枚举不完整：已枚举到的照常移，但整目录计失败，
                    // 调用方不切换指向，未枚举到的文件留在源处。
                    r.Failed += enumErrors.Count;
                    if (errors != null) errors.AddRange(enumErrors);
                    foreach (string e in enumErrors) Logger.Log("迁移枚举不完整 " + e);
                }
            }
            string srcTrim = src.TrimEnd('\\');
            foreach (string fp in files)
            {
                long size = 0;
                try { size = new FileInfo(fp).Length; } catch { }
                string dest = null, bak = null;
                bool moved = false;
                try
                {
                    string rel = fp.Substring(srcTrim.Length).TrimStart('\\');
                    dest = Path.Combine(dst, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    if (File.Exists(dest))
                    {
                        bak = dest + ".wintune-bak-"
                            + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        int n = 1;
                        while (File.Exists(bak)) bak = dest + ".wintune-bak-"
                            + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (n++);
                        File.Move(dest, bak);
                        r.Backups++;
                        Logger.Log("迁移同名文件改名备份 " + dest + " -> " + bak);
                    }
                    File.Move(fp, dest);
                    moved = true;
                    if (new FileInfo(dest).Length != size)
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
                                if (bak != null && File.Exists(bak) && !File.Exists(dest))
                                {
                                    try { File.Move(bak, dest); r.Backups--; }
                                    catch { extra += "；目标原文件备份保留在 " + bak; }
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
                        else if (!moved && bak != null && File.Exists(bak))
                            extra = "，目标原文件备份在 " + bak;
                    }
                    if (errors != null) errors.Add(fp + " : " + ex.Message + extra + "（可能被占用/权限不足）");
                    Logger.Log("迁移文件失败 " + fp + " : " + ex.Message + extra);
                }
            }
            // 清理源空目录（自深到浅；逐目录判断，读不了的跳过保留）
            try
            {
                if (Directory.Exists(src))
                {
                    List<string> dirs = new List<string>();
                    Stack<string> stack = new Stack<string>();
                    stack.Push(src);
                    while (stack.Count > 0)
                    {
                        string dir = stack.Pop();
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(dir))
                            { dirs.Add(sub); stack.Push(sub); }
                        }
                        catch { }
                    }
                    dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    foreach (string d in dirs)
                    {
                        try
                        {
                            if (Directory.GetFiles(d).Length == 0 && Directory.GetDirectories(d).Length == 0)
                                Directory.Delete(d);
                        }
                        catch { }
                    }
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

            Dictionary<string, string> customDst = new Dictionary<string, string>();
            // dstOf 只在 UI 线程调用；非法路径不抛异常，显示提示（迁移时再正式校验）
            Func<UserFolder, string> dstOf = delegate(UserFolder f)
            {
                string custom;
                if (customDst.TryGetValue(f.Name, out custom)) return custom;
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
            Button customBtn = MakeButton("自定义所选目标", 0, 0);
            Button resumeBtn = MakeButton("继续未完成迁移", 0, 0);
            Button rollbackBtn = MakeButton("回滚上次迁移", 0, 0);
            content.Controls.Add(migrate); content.Controls.Add(refreshBtn);
            content.Controls.Add(customBtn); content.Controls.Add(resumeBtn);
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
                // 五按钮整组靠右，间距 12，右缘与列表对齐
                RightAlignButtons(24 + inner, y, migrate, refreshBtn, customBtn, resumeBtn, rollbackBtn);
                y += 40;
                progress.Location = new Point(24, y); progress.Width = inner;
                y += 28;
                progressLabel.Location = new Point(24, y); progressLabel.Width = inner;
                y += 26;
                verifyBox.Location = new Point(24, y);
                verifyBox.Width = inner; verifyBox.Height = verifyH;
            };
            content.Resize += delegate { layout(); };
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
            target.TextChanged += delegate { refresh(); };
            refreshBtn.Click += delegate { if (!applying) refresh(); };
            refresh();

            // 进行中禁用整页入口：迁移/刷新/自定义/继续/回滚/浏览/目标框/列表/勾选
            bool busy = false;
            Action<bool> setBusy = delegate(bool b)
            {
                busy = b;
                migrate.Enabled = !b; refreshBtn.Enabled = !b; customBtn.Enabled = !b;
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
                                ScanPath(srcC, ref fc, ref bc, scanErrors);
                                if (scanErrors.Count > 0)
                                    msg += "\n警告：" + f.Name + " 有 " + scanErrors.Count
                                        + " 处目录无法读取，空间估算可能偏低；迁移时将计失败且不切换指向。";
                            }
                            needBytes += bc;
                            string dstC = dstMap[f.Name];
                            try
                            {
                                if (Directory.Exists(dstC) && Directory.GetFileSystemEntries(dstC).Length > 0)
                                    msg += "\n冲突提示：" + f.Name + " 目标已存在且非空（" + dstC + "），同名文件先改名备份（.wintune-bak-时间戳）再移入，不直接覆盖。";
                            }
                            catch (Exception ex)
                            {
                                msg += "\n警告：" + f.Name + " 目标目录无法读取（" + ex.Message + "），迁移时可能失败。";
                            }
                            string oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                            if ((!string.IsNullOrEmpty(oneDrive) && srcC.StartsWith(oneDrive, StringComparison.OrdinalIgnoreCase))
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
                        if (fatal == null)
                        {
                            Directory.CreateDirectory(root);
                            string probe = Path.Combine(root,
                                ".wintune-write-test-" + Guid.NewGuid().ToString("N"));
                            File.WriteAllText(probe, "ok"); File.Delete(probe);
                        }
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
                                    foreach (UserFolder f in sel)
                                        stateLines.Add(f.Name + "|" + srcMap[f.Name] + "|" + dstMap[f.Name] + "|pending");
                                    if (!SaveMigrateState(stateLines))
                                        throw new Exception("保存迁移状态失败，已中止（未移动任何文件）");

                                    long totalBytes = 0; int totalFiles = 0;
                                    Dictionary<string, List<string>> plan = new Dictionary<string, List<string>>();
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
                                                files = EnumerateFilesRecursive(src0, enumErrors);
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
                                    foreach (UserFolder f in sel)
                                    {
                                        if (abortRest) break;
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
                                                    });
                                            }
                                            else Directory.CreateDirectory(dst);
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
                                            report.Add(f.Name + "：迁移失败 " + ex.Message + "，未切换指向。");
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
                                        });
                                    }
                                    catch (Exception ex) { Logger.Log("迁移完成回调失败: " + ex.Message); }
                                }
                            });
                            worker.IsBackground = true;
                            worker.Start();
                        });
                    }
                    catch (Exception ex) { Logger.Log("迁移预检回调失败: " + ex.Message); }
                });
                precheck.IsBackground = true;
                precheck.Start();
            };

            customBtn.Click += delegate
            {
                if (busy) return;
                if (lv.SelectedItems.Count == 0)
                { MessageBox.Show("先在列表里选中一个目录（单目录自定义目标）。", "WinTune"); return; }
                UserFolder f = (UserFolder)lv.SelectedItems[0].Tag;
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "选择「" + f.Name + "」的迁移目标目录";
                    if (d.ShowDialog() == DialogResult.OK)
                    {
                        string err;
                        if (!ValidTargetPath(d.SelectedPath, out err))
                        { MessageBox.Show("目标路径不合法：" + err + "。", "WinTune"); return; }
                        customDst[f.Name] = d.SelectedPath;
                        refresh();
                    }
                }
            };

            // 继续 / 回滚共用：后台线程移动 + 同步注册表 + 成功清状态文件 + 按实际失败数报告
            Action<bool> runStateOp = delegate(bool rollback)
            {
                if (busy) return;
                if (!File.Exists(MigrateStateFile))
                { MessageBox.Show(rollback ? "没有可回滚的迁移记录。" : "没有未完成的迁移任务。", "WinTune"); return; }
                string[] lines;
                try { lines = File.ReadAllLines(MigrateStateFile); }
                catch (Exception ex) { MessageBox.Show("读取迁移记录失败：" + ex.Message, "WinTune"); return; }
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
                    bool process = rollback
                        ? (parts[3] == "done" || parts[3] == "partial")
                        : (parts[3] != "done");
                    if (!process)
                    {
                        skipped++;
                        if (!rollback) keepLines.Add(line); // 已完成项保留，供之后回滚
                        continue;
                    }
                    entries.Add(new string[] { parts[0], parts[1], parts[2], parts[3] });
                    listMsg += "· " + parts[0] + "：" + (rollback ? parts[2] + " → " + parts[1]
                        : parts[1] + " → " + parts[2]) + "\n";
                }
                if (entries.Count == 0)
                {
                    MessageBox.Show(rollback
                        ? "没有可回滚的已迁移目录（未迁移的记录不回滚）。"
                        : "没有需要继续的目录（均已完成）。", "WinTune");
                    return;
                }
                string confirm = (rollback
                    ? "把下列目录移回原路径并恢复位置设置？同名文件先改名备份。\n"
                    : "继续迁移下列目录？同名文件先改名备份，有失败文件时不切换指向。\n") + listMsg;
                if (MessageBox.Show(confirm, rollback ? "确认回滚" : "确认继续迁移",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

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
                            if (!string.Equals(from.TrimEnd('\\'), to.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                                // 源不存在由 MoveTree 计失败，不建空目录冒充成功
                                mr = MoveTree(from, to, null, null, errors, null);
                            else Directory.CreateDirectory(to);
                            movedFiles += mr.Moved; failedFiles += mr.Failed; backups += mr.Backups;
                            if (mr.Failed > 0)
                            {
                                fail++;
                                report.Add(e[0] + "：移动 " + mr.Moved + " 个，失败 " + mr.Failed
                                    + " 个，未切换指向。");
                                remain.Add(e[0] + "|" + e[1] + "|" + e[2] + "|partial");
                            }
                            else
                            {
                                bool apiOk = SyncKnownFolder(f, to);
                                Logger.Log((rollback ? "迁移回滚" : "继续迁移") + "完成 " + e[0]
                                    + " -> " + to + (apiOk ? "（API 成功）" : "（API 失败，已回退注册表）"));
                                ok++;
                                report.Add(e[0] + "：移动 " + mr.Moved + " 个文件，失败 0 个，同名备份 "
                                    + mr.Backups + " 个，已同步指向。");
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
                    // 成功后清状态文件（继续/回滚均然）；有失败或异常记录时
                    // 保留未完成/已完成记录供重试或回滚。状态处理失败计失败，
                    // 不报全成功。
                    try
                    {
                        if (fail == 0 && malformed == 0)
                        {
                            if (File.Exists(MigrateStateFile)) File.Delete(MigrateStateFile);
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
                        });
                    }
                    catch (Exception ex) { Logger.Log("迁移状态操作完成回调失败: " + ex.Message); }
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
                    foreach (ManagementObject mo in searcher.Get())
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
                    foreach (ManagementObject mo in searcher.Get())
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

        void LaunchDiskTool(string file, string args, string name)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo(file, args);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Logger.Log("磁盘优化入口 " + name + " " + file + " " + args);
            }
            catch (Exception ex)
            {
                Logger.Log("磁盘优化入口启动失败 " + name + ": " + ex.Message);
                MessageBox.Show(name + " 启动失败：" + ex.Message, "WinTune");
            }
        }

        void BuildDiskBar(Panel bar)
        {
            ListView lv = new ListView();
            lv.Location = new Point(12, 8); lv.Width = 940; lv.Height = 116;
            lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Font = new Font("Microsoft YaHei UI", 9.5f);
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
            Button defrag = MakeButton("碎片整理和优化驱动器", 174, 132);
            Button clean = MakeButton("磁盘清理", 336, 132);
            Button chkdsk = MakeButton("chkdsk 检查", 498, 132);
            bar.Controls.Add(refresh); bar.Controls.Add(defrag);
            bar.Controls.Add(clean); bar.Controls.Add(chkdsk);

            Label note = MakeLabel("选中磁盘后「磁盘清理 / chkdsk 检查」针对该盘，未选为系统盘；chkdsk 为在线扫描，只查不修、不重启。SSD 用优化驱动器做 TRIM，不要碎片整理。下方勾选=优化，点「应用」才执行。", 12, 170, 8.5f, false);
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
                RightAlignButtons(12 + w, 132, refresh, defrag, clean, chkdsk);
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
                                refresh.Enabled = true; defrag.Enabled = true;
                                clean.Enabled = true; chkdsk.Enabled = true;
                                lv.Enabled = true;
                            }
                        }
                    };
                    t.Start();
                    return;
                }
                refresh.Enabled = true; defrag.Enabled = true;
                clean.Enabled = true; chkdsk.Enabled = true;
                lv.Enabled = true;
            };
            Action load = delegate
            {
                if (loading) return;
                loading = true;
                refresh.Enabled = false; defrag.Enabled = false;
                clean.Enabled = false; chkdsk.Enabled = false;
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
                    catch (Exception ex) { Logger.Log("磁盘信息回调失败: " + ex.Message); }
                });
                th.IsBackground = true; th.Start();
            };
            refresh.Click += delegate { load(); };
            defrag.Click += delegate { if (!loading && !applying) LaunchDiskTool("dfrgui.exe", "", "碎片整理和优化驱动器"); };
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
                if (!loading && !applying)
                    LaunchDiskTool("cleanmgr.exe", "/d " + selectedLetter(), "磁盘清理");
            };
            chkdsk.Click += delegate
            {
                if (!loading && !applying)
                    LaunchDiskTool("cmd.exe", "/k chkdsk " + selectedLetter() + ": /scan", "chkdsk 检查");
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
            output.Font = new Font("Consolas", 9.5f);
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
                { "SFC 扫描修复", "sfc.exe /scannow", "60" },
                { "DISM 检查健康", "dism.exe /online /cleanup-image /checkhealth", "30" },
                { "DISM 扫描健康", "dism.exe /online /cleanup-image /scanhealth", "60" },
                { "DISM 修复映像", "dism.exe /online /cleanup-image /restorehealth", "120" },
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
                                new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + cmd);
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
                                });
                            }
                            catch (Exception ex) { Logger.Log("系统修复完成回调失败: " + ex.Message); }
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
                        bool dllOk = false;
                        foreach (string dll in oldDlls[ver])
                            if (File.Exists(Path.Combine(sys32, dll))
                                || File.Exists(Path.Combine(sysWow, dll))) dllOk = true;
                        if (hits.Count > 0 && dllOk)
                        {
                            healthy++;
                            sb.AppendLine("VC++ " + ver + "：已安装且关键 DLL 存在（"
                                + string.Join("；", hits.ToArray()) + "）");
                        }
                        else if (hits.Count > 0 && !dllOk)
                        {
                            incomplete++;
                            sb.AppendLine("VC++ " + ver + "：卸载列表有登记但关键 DLL 缺失（损坏/残留，建议重装）："
                                + string.Join("；", hits.ToArray()));
                        }
                        else if (hits.Count == 0 && dllOk)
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
            content.Resize += delegate { layout(); };
            layout();
        }

        // ---------- 驱动卸载（第三方驱动包 pnputil） ----------
        class DriverPkg
        {
            public string Published, Original, Provider, ClassName, Version, Signer;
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
                else if (key == "Signer Name" || key == "签名者名称") cur.Signer = val;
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
                int c = string.Compare(a.Provider ?? "", b.Provider ?? "",
                    StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.Original ?? "", b.Original ?? "",
                    StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        void ShowDriverUninstallDialog(Label mainStatus, TextBox mainOutput)
        {
            using (Form f = new Form())
            {
                f.Text = "驱动卸载（第三方驱动）";
                f.Width = 920; f.Height = 640;
                f.MinimumSize = new Size(760, 520);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = new Font("Microsoft YaHei UI", 9.5f);
                f.MinimizeBox = false; f.MaximizeBox = false;

                Label title = MakeLabel("驱动卸载", 24, 16, 16, true);
                f.Controls.Add(title);
                Label desc = MakeLabel("只列第三方驱动包（oem*.inf），系统/Microsoft 驱动不列。勾选后点「卸载所选」；删除后对应设备可能无法工作，请确认不再需要，建议先建还原点。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 40;
                f.Controls.Add(desc);

                ListView lv = new ListView();
                lv.Location = new Point(24, 92);
                lv.View = View.Details; lv.CheckBoxes = true;
                lv.FullRowSelect = true; lv.GridLines = true;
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

                TextBox log = new TextBox();
                log.Multiline = true; log.ReadOnly = true;
                log.ScrollBars = ScrollBars.Both;
                log.Font = new Font("Consolas", 9.5f);
                f.Controls.Add(log);

                Label status = MakeLabel("读取驱动列表中…", 24, 0, 10, false);
                status.AutoSize = false; status.Height = 22;
                f.Controls.Add(status);

                Button refresh = MakeButton("刷新列表", 0, 0);
                Button checkAll = MakeButton("全选", 0, 0);
                Button uninstall = MakeButton("卸载所选", 0, 0);
                uninstall.BackColor = Color.FromArgb(0, 120, 110);
                uninstall.ForeColor = Color.White;
                Button close = MakeButton("关闭", 0, 0);
                close.DialogResult = DialogResult.Cancel;
                f.Controls.Add(refresh); f.Controls.Add(checkAll);
                f.Controls.Add(uninstall); f.Controls.Add(close);
                f.CancelButton = close;
                List<Button> dlgButtons = new List<Button> { refresh, checkAll, uninstall, close };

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
                    int forceY = logY - 30;
                    lv.Width = inner;
                    lv.Height = Math.Max(120, forceY - 8 - 92);
                    lv.Columns[0].Width = Math.Max(140, inner - 210 - 120 - 190 - 100);
                    force.Location = new Point(24, forceY);
                    log.Location = new Point(24, logY);
                    log.Width = inner; log.Height = logH;
                    status.Location = new Point(24, statusY);
                    status.Width = inner;
                    RightAlignButtons(24 + inner, btnY, refresh, checkAll, uninstall, close);
                };
                f.Resize += delegate { layout(); };

                bool busy = false;
                Action setBusy = delegate
                {
                    foreach (Button b in dlgButtons) b.Enabled = !busy;
                    lv.Enabled = !busy; force.Enabled = !busy;
                };
                // 枚举/卸载进行中拦截关窗（X/Alt+F4/Esc 都走 FormClosing），
                // 否则 worker 回调写已释放控件、驱动删一半不知结果
                f.FormClosing += delegate(object sender, FormClosingEventArgs e)
                {
                    if (!busy) return;
                    e.Cancel = true;
                    status.Text = "任务进行中，完成后才能关闭此窗口…";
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
                };
                lv.ItemChecked += delegate { updateCheckAll(); };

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
                            code = Runner.Run("pnputil /enum-drivers", out outText, 120);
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
                                        if (code == 0)
                                        {
                                            lv.BeginUpdate();
                                            try
                                            {
                                                lv.Items.Clear();
                                                foreach (DriverPkg d in pkgs)
                                                {
                                                    ListViewItem li = new ListViewItem(d.Original ?? "");
                                                    li.SubItems.Add(d.Provider ?? "");
                                                    li.SubItems.Add(d.ClassName ?? "");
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
                            catch (Exception ex) { Logger.Log("驱动枚举回调失败: " + ex.Message); }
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
                        for (int i = 0; i < sel.Count; i++)
                        {
                            DriverPkg d = sel[i];
                            string cmd = "pnputil /delete-driver " + d.Published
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
                                    // 释放全局锁后再刷新列表（刷新会重新占锁）
                                    doRefresh();
                                });
                            }
                            catch (Exception ex) { Logger.Log("驱动卸载回调失败: " + ex.Message); }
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
            public int ScannedFiles;
            public long ScannedBytes;
            public int ScanErrors; // 无法读取的目录数：>0 时数字只是下限，未确认干净
            public CleanCat(string n, string note, bool def, params string[] paths)
            { Name = n; Note = note; DefaultCheck = def; Paths = paths; }
        }

        // 回收站用系统接口清空（逐文件删 $Recycle.Bin 会留下元数据/权限问题）
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        static string[] ExpandPaths(string[] raw)
        {
            return ExpandPaths(raw, null);
        }
        // 通配展开失败（目录无权限等）记 errors，不吞成「没有文件」
        static string[] ExpandPaths(string[] raw, List<string> errors)
        {
            List<string> list = new List<string>();
            foreach (string r in raw)
            {
                string p = Environment.ExpandEnvironmentVariables(r);
                if (p.IndexOf('*') >= 0)
                {
                    try
                    {
                        string dir = Path.GetDirectoryName(p);
                        string pat = Path.GetFileName(p);
                        if (Directory.Exists(dir))
                            list.AddRange(Directory.GetFiles(dir, pat));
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

        static void ScanPath(string path, ref int files, ref long bytes)
        {
            ScanPath(path, ref files, ref bytes, null, null);
        }
        // 逐目录扫描：读不了的目录记 errors 继续其余目录，
        // 调用方据 errors 标注「未确认干净」，不把下限当确切值。
        // 路径不存在不算错误（该分类本机没有，如未装浏览器）。
        static void ScanPath(string path, ref int files, ref long bytes,
            List<string> errors, Action<int> onProgress)
        {
            try
            {
                if (File.Exists(path))
                {
                    files++;
                    try { bytes += new FileInfo(path).Length; }
                    catch (Exception ex)
                    { if (errors != null) errors.Add("无法读取大小 " + path + "：" + ex.Message); }
                    return;
                }
                if (!Directory.Exists(path)) return;
                List<string> found = EnumerateFilesRecursive(path, errors, onProgress);
                foreach (string fp in found)
                {
                    files++;
                    try { bytes += new FileInfo(fp).Length; }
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
            clean.Enabled = false;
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
                RightAlignButtons(24 + inner, y, scan, clean, checkAll);
                y += 40;
                bar.Location = new Point(24, y); bar.Width = inner;
                y += 28;
                status.Location = new Point(24, y); status.Width = inner;
            };
            content.Resize += delegate { layout(); };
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
                            c.Scanned = true; c.ScannedFiles = files; c.ScannedBytes = bytes;
                            c.ScanErrors = errors.Count;
                            totalScanErrors += errors.Count;
                            foreach (string e in errors) Logger.Log("垃圾扫描无法读取 " + c.Name + " " + e);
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
                        catch (Exception ex) { Logger.Log("垃圾扫描回调失败: " + ex.Message); }
                    }
                });
                th.IsBackground = true; th.Start();
            };

            clean.Click += delegate
            {
                if (busy) return;
                List<CleanCat> sel = new List<CleanCat>();
                foreach (ListViewItem li in lv.Items) if (li.Checked) sel.Add((CleanCat)li.Tag);
                if (sel.Count == 0) { MessageBox.Show("先勾选要清理的分类。", "WinTune"); return; }
                if (MessageBox.Show("清理所选 " + sel.Count + " 个分类（预计可释放约 "
                    + FormatBytes(checkedBytes()) + "，只算勾选分类）？占用/权限不足的文件自动跳过。",
                    "确认清理", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!TryBeginLongTask("垃圾清理")) return;
                busy = true;
                scan.Enabled = false; clean.Enabled = false; checkAll.Enabled = false; lv.Enabled = false;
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
                            int code = Runner.Run("ipconfig.exe /flushdns", out output, 60);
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
                            int hr = SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
                            int remainF = 0; long remainB = 0;
                            List<string> remainErrors = new List<string>();
                            foreach (string p in ExpandPaths(c.Paths, remainErrors))
                                ScanPath(p, ref remainF, ref remainB, remainErrors);
                            // $Recycle.Bin 里 desktop.ini 是元数据，清空后仍在，
                            // 不算残留；其余文件才是未清空的证据
                            int realRemain = 0;
                            foreach (string p in ExpandPaths(c.Paths, null))
                                if (Directory.Exists(p))
                                    foreach (string fp in EnumerateFilesRecursive(p, null))
                                        if (!string.Equals(Path.GetFileName(fp), "desktop.ini",
                                            StringComparison.OrdinalIgnoreCase)) realRemain++;
                            bytes = Math.Max(0, before - remainB);
                            if (hr != 0)
                            {
                                fail++;
                                notes.Add("清空回收站失败 HRESULT=0x" + hr.ToString("X8"));
                                Logger.Log("清空回收站失败 HRESULT=0x" + hr.ToString("X8"));
                            }
                            else if (realRemain > 0 || remainErrors.Count > 0)
                            {
                                // 接口报成功但仍有残留/读不了：不报已清空
                                skip += Math.Max(1, realRemain);
                                notes.Add("回收站仍有 " + realRemain + " 个文件"
                                    + (remainErrors.Count > 0 ? "、" + remainErrors.Count + " 处无法读取" : "")
                                    + "，未确认清空");
                            }
                            else ok++;
                        }
                        else
                        {
                            // 先逐目录枚举目标：读不了的目录计跳过并注明，
                            // 不把枚举失败当「已干净」
                            List<string> targets = new List<string>();
                            List<string> enumErrors = new List<string>();
                            foreach (string p in ExpandPaths(c.Paths, enumErrors))
                            {
                                if (File.Exists(p)) targets.Add(p);
                                else if (Directory.Exists(p))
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
                                foreach (string e in enumErrors)
                                    Logger.Log("垃圾清理枚举无法读取 " + c.Name + " " + e);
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
                                    Runner.Run("sc.exe query WSearch", out qOut, 30);
                                    bool wasRunning = qOut != null
                                        && (qOut.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0
                                            || qOut.IndexOf("START_PENDING", StringComparison.OrdinalIgnoreCase) >= 0);
                                    if (wasRunning)
                                    {
                                        string stopOut;
                                        int stopCode = Runner.Run("net.exe stop WSearch /y", out stopOut, 120);
                                        if (stopCode == 0) searchStopped = true;
                                        else
                                        {
                                            fail++;
                                            notes.Add("停止 WSearch 失败（退出码 " + stopCode + "），索引文件可能删不掉");
                                            Logger.Log("停止 WSearch 失败 退出码 " + stopCode + " " + stopOut);
                                        }
                                    }
                                }
                                for (int ti = 0; ti < targets.Count; ti++)
                                {
                                    string fp = targets[ti];
                                    long size = 0;
                                    try { size = new FileInfo(fp).Length; } catch { }
                                    try
                                    {
                                        File.SetAttributes(fp, FileAttributes.Normal);
                                        File.Delete(fp);
                                        if (File.Exists(fp)) throw new IOException("删除后文件仍存在");
                                        ok++; bytes += size;
                                    }
                                    catch (UnauthorizedAccessException) { skip++; }
                                    catch (IOException) { skip++; }
                                    catch { fail++; }
                                    if (targets.Count > 0)
                                        showCleanProgress("清理中：" + c.Name + "（" + (ti + 1)
                                            + "/" + targets.Count + "）",
                                            (catIdx * 100 + (ti + 1) * 100 / targets.Count) / sel.Count,
                                            false);
                                }
                            }
                            finally
                            {
                                if (searchStopped)
                                {
                                    string startOut;
                                    int startCode = Runner.Run("sc.exe start WSearch", out startOut, 120);
                                    bool running = false;
                                    for (int w = 0; w < 10 && startCode == 0; w++)
                                    {
                                        string qOut;
                                        Runner.Run("sc.exe query WSearch", out qOut, 30);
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
                        c.Scanned = true; c.ScannedFiles = remainFiles; c.ScannedBytes = remainBytes;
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
                            });
                        }
                        catch (Exception ex) { Logger.Log("垃圾清理回调失败: " + ex.Message); }
                    }
                });
                th.IsBackground = true; th.Start();
            };
        }

        // ---------- 启动管理 ----------
        class StartupEntry
        {
            public string Name, Command, Hive, RunPath, ApprovedPath;
            public bool Enabled;
        }

        List<StartupEntry> LoadStartup()
        {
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
                    {
                        if (k == null) continue;
                        foreach (string name in k.GetValueNames())
                        {
                            StartupEntry e = new StartupEntry();
                            e.Name = name;
                            e.Command = Convert.ToString(k.GetValue(name));
                            e.Hive = sources[i, 0];
                            e.RunPath = sources[i, 1];
                            e.ApprovedPath = sources[i, 2];
                            e.Enabled = true;
                            try
                            {
                                using (RegistryKey a = Reg.OpenKey(e.Hive, e.ApprovedPath, false))
                                {
                                    if (a != null)
                                    {
                                        byte[] b = a.GetValue(name) as byte[];
                                        if (b != null && b.Length > 0 && (b[0] & 1) == 1) e.Enabled = false;
                                    }
                                }
                            }
                            catch { }
                            list.Add(e);
                        }
                    }
                }
                catch { }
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

            Action refresh = delegate
            {
                lv.Items.Clear();
                foreach (StartupEntry e in LoadStartup())
                {
                    ListViewItem li = new ListViewItem(e.Name);
                    li.SubItems.Add(e.Enabled ? "启用" : "已禁用");
                    li.SubItems.Add(e.Hive);
                    li.SubItems.Add(e.Command);
                    li.Tag = e;
                    if (!e.Enabled) li.ForeColor = MintTheme.Muted;
                    lv.Items.Add(li);
                }
                if (lv.Items.Count == 0)
                {
                    ListViewItem li = new ListViewItem("（没有注册表自启动项）");
                    li.SubItems.Add(""); li.SubItems.Add(""); li.SubItems.Add("");
                    lv.Items.Add(li);
                }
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
                try { System.Diagnostics.Process.Start("explorer.exe", "shell:startup"); } catch { }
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
                int lvH = Math.Max(140, ch - 92 - 40 - 16);
                lv.Location = new Point(24, 92);
                lv.Width = inner; lv.Height = lvH;
                lv.Columns[3].Width = Math.Max(140, inner - 220 - 80 - 90);
                RightAlignButtons(24 + inner, 92 + lvH + 8,
                    disable, enableBtn, refreshBtn, openFolder);
            };
            content.Resize += delegate { layout(); };
            layout();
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
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            content.Controls.Add(page);

            Panel bar = new Panel(); bar.Dock = DockStyle.Fill;
            // 搜索占位提示在框内，无框外标签；圆角等高 32
            MintSearchPanel searchWrap = new MintSearchPanel();
            searchWrap.Location = new Point(12, 6);
            searchWrap.Width = 320; searchWrap.Height = BtnH;
            TextBox search = new TextBox();
            search.BorderStyle = BorderStyle.None;
            search.BackColor = MintTheme.Salt;
            SetPlaceholder(search, "搜索软件名称");
            search.Location = new Point(6,
                Math.Max(0, (BtnH - search.PreferredHeight) / 2));
            search.Width = 320 - 12;
            searchWrap.Controls.Add(search);
            searchWrap.Click += delegate { search.Focus(); };
            bar.Controls.Add(searchWrap);
            page.Controls.Add(bar, 0, 0);

            ListView lv = new ListView();
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.CheckBoxes = true;
            lv.FullRowSelect = true;
            lv.GridLines = true;
            lv.Columns.Add("软件名称", 420);
            lv.Columns.Add("版本", 120);
            lv.Columns.Add("发布者", 260);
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
                                        list.Add(new string[] { name, version, publisher, cmd, r[0], r[1], sub });
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
                list.Sort(delegate(string[] a, string[] b) { return string.Compare(a[0], b[0], true); });
                return list;
            };
            List<string[]> apps = loadApps();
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

            Action fill = delegate
            {
                lv.BeginUpdate(); lv.Items.Clear();
                string kw = search.Text.Trim();
                foreach (string[] a in apps)
                {
                    if (kw.Length > 0 && a[0].IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    ListViewItem li = new ListViewItem(a[0]);
                    li.SubItems.Add(a[1]); li.SubItems.Add(a[2]);
                    li.Tag = a;
                    lv.Items.Add(li);
                }
                lv.EndUpdate();
            };
            search.TextChanged += delegate { if (!applying) fill(); };
            fill();

            Panel bottom = new Panel(); bottom.Dock = DockStyle.Fill;
            Label hint = MakeLabel("共 " + apps.Count + " 个软件。勾选后点卸载，会依次运行各自的卸载程序。", 12, 16, 9.5f, false);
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
                List<string[]> sel = new List<string[]>();
                foreach (ListViewItem li in lv.Items) if (li.Checked) sel.Add((string[])li.Tag);
                if (sel.Count == 0) { hint.Text = "先勾选要卸载的软件。"; return; }
                string listMsg = "将依次卸载以下 " + sel.Count + " 个软件（逐个运行、等上一个结束再下一个）：\n";
                foreach (string[] a in sel)
                    listMsg += "· " + a[0]
                        + (a[1].Length > 0 ? " " + a[1] : "")
                        + (a[2].Length > 0 ? "（" + a[2] + "）" : "") + "\n";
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
                                new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + a[3])
                                { UseShellExecute = false, CreateNoWindow = true }))
                            {
                                if (proc == null) throw new Exception("卸载程序启动失败");
                                proc.WaitForExit(); // 串行：等当前卸载结束再下一个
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
                            if (!still && codeOk) ok++;
                            else if (!still && !codeOk)
                            {
                                ok++;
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
                            });
                        }
                        catch (Exception ex) { Logger.Log("软件卸载回调失败: " + ex.Message); }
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
                uninstall.Location = new Point(right - BtnW, y);
                refresh.Location = new Point(uninstall.Left - 12 - BtnW, y);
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

        // 解析 .lnk 目标（WScript.Shell），失败返回 null；args 输出快捷方式参数。
        static string ResolveLnkTarget(string lnk, out string args)
        {
            args = "";
            try
            {
                Type shell = Type.GetTypeFromProgID("WScript.Shell");
                object ws = Activator.CreateInstance(shell);
                object sc = shell.InvokeMember("CreateShortcut",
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
        static List<WinToolEntry> ScanWinTools()
        {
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
                        lnks = Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories);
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
                        // 目标已不存在的快捷方式不算本机有的工具，跳过
                        if (!string.IsNullOrEmpty(target)
                            && !File.Exists(target) && !Directory.Exists(target))
                            continue;
                        string key = WinToolKey(target, args);
                        if (key.Length > 1 && seenTargets.Contains(key)) continue;
                        WinToolEntry e = new WinToolEntry();
                        e.Name = name;
                        e.File = lnk; // 直接启动快捷方式，保留其参数/工作目录
                        e.Check = string.IsNullOrEmpty(target) ? lnk
                            : target + (string.IsNullOrEmpty(args) ? "" : " " + args);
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
                    shell.InvokeMember("FileRun",
                        System.Reflection.BindingFlags.InvokeMethod, null, app, null);
                }
                else
                {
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
                Font f = new Font("Microsoft YaHei UI", size);
                Size s = TextRenderer.MeasureText(text, f,
                    new Size(Math.Max(10, width - 16), 0),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                if (s.Height <= height - 8) return f;
                f.Dispose();
            }
            return new Font("Microsoft YaHei UI", 8f);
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
            nodeBox.Font = new Font("Microsoft YaHei UI", 10f);
            nodeBox.BackColor = MintTheme.Salt;
            nodeBox.ForeColor = MintTheme.Ink;
            foreach (NetDiag.SpeedNode node in NetDiag.SpeedNodes)
                nodeBox.Items.Add(node.Name);
            nodeBox.SelectedIndex = 0;

            MintDropDown threadBox = new MintDropDown();
            threadBox.Font = new Font("Microsoft YaHei UI", 10f);
            threadBox.BackColor = MintTheme.Salt;
            threadBox.ForeColor = MintTheme.Ink;
            threadBox.Items.Add("单线（1 线程）");
            threadBox.Items.Add("多线（4 线程）");
            threadBox.Items.Add("多线（8 线程）");
            threadBox.SelectedIndex = 1;

            TextBox targetBox = new TextBox();
            targetBox.BorderStyle = BorderStyle.None;
            targetBox.Font = new Font("Microsoft YaHei UI", 10f);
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
            result.Font = new Font("Consolas", 10f);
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
                lanDiagBtn, wanDiagBtn, lanSpeedBtn, wanSpeedBtn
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
                        catch (Exception ex) { Logger.Log(title + "回调失败: " + ex.Message); }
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
                fx += fieldW + 12;
                lanDiagBtn.Location = new Point(fx, 188);
                lanDiagBtn.Size = new Size(fieldW, BtnH);
                fx += fieldW + 12;
                lanSpeedBtn.Location = new Point(fx, 188);
                lanSpeedBtn.Size = new Size(fieldW, BtnH);
                result.Location = new Point(24, 232);
                result.Width = inner;
                result.Height = Math.Max(120, ch - 232 - 44);
                status.Location = new Point(24, 232 + result.Height + 10);
                status.Width = inner;
            };
            content.Resize += delegate { layout(); };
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
                try
                {
                    foreach (Button b in buttons)
                    {
                        if (b.Width != w)
                        {
                            b.Width = w;
                            b.Height = 52;
                            Font old = b.Font;
                            b.Font = FitToolFont(b.Text, w, 52);
                            if (old != null) old.Dispose();
                        }
                    }
                }
                finally { sizing = false; }
            };
            flow.Resize += layout;
            layout(flow, EventArgs.Empty);
        }
    }
}
