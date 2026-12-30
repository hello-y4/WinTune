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
        static void SaveMigrateState(List<string> lines)
        {
            try { File.WriteAllLines(MigrateStateFile, lines.ToArray(), Encoding.UTF8); }
            catch (Exception ex) { Logger.Log("保存迁移状态失败: " + ex.Message); }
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
            return apiOk;
        }

        class MoveResult
        {
            public int Moved, Failed, Backups, HashChecked, HashOk;
            public long MovedBytes;
        }

        // 移动一棵目录树：目标同名文件先改名备份（.wintune-bak-时间戳）不直接覆盖；
        // 单文件失败计数并记清单，不中断其余文件。files 为 null 时现场枚举。
        static MoveResult MoveTree(string src, string dst, List<string> files,
            Dictionary<string, string> hashes, List<string> errors,
            Action<string, long> onFile)
        {
            MoveResult r = new MoveResult();
            Directory.CreateDirectory(dst);
            if (files == null)
            {
                files = new List<string>();
                if (Directory.Exists(src))
                    files.AddRange(Directory.GetFiles(src, "*", SearchOption.AllDirectories));
            }
            string srcTrim = src.TrimEnd('\\');
            foreach (string fp in files)
            {
                long size = 0;
                try { size = new FileInfo(fp).Length; } catch { }
                try
                {
                    string rel = fp.Substring(srcTrim.Length).TrimStart('\\');
                    string dest = Path.Combine(dst, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    if (File.Exists(dest))
                    {
                        string bak = dest + ".wintune-bak-"
                            + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        int n = 1;
                        while (File.Exists(bak)) bak = dest + ".wintune-bak-"
                            + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (n++);
                        File.Move(dest, bak);
                        r.Backups++;
                        Logger.Log("迁移同名文件改名备份 " + dest + " -> " + bak);
                    }
                    File.Move(fp, dest);
                    if (new FileInfo(dest).Length != size)
                        throw new Exception("移动后大小不一致");
                    if (hashes != null && hashes.ContainsKey(fp))
                    {
                        r.HashChecked++;
                        if (Sha256File(dest) == hashes[fp]) r.HashOk++;
                        else throw new Exception("哈希校验不一致");
                    }
                    r.Moved++; r.MovedBytes += size;
                }
                catch (Exception ex)
                {
                    r.Failed++;
                    if (errors != null) errors.Add(fp + " : " + ex.Message + "（可能被占用/权限不足）");
                    Logger.Log("迁移文件失败 " + fp + " : " + ex.Message);
                }
                if (onFile != null) onFile(fp, size);
            }
            // 清理源空目录（自深到浅）
            try
            {
                if (Directory.Exists(src))
                {
                    string[] dirs = Directory.GetDirectories(src, "*", SearchOption.AllDirectories);
                    Array.Sort(dirs, delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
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
            refreshBtn.Click += delegate { refresh(); };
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
                string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                string msg = "将迁移 " + sel.Count + " 个目录到 " + root + "：\n";
                foreach (UserFolder f in sel) msg += "· " + f.Name + "：" + srcMap[f.Name] + " → " + dstMap[f.Name] + "\n";
                if (string.Equals(Path.GetPathRoot(root), sysDrive, StringComparison.OrdinalIgnoreCase))
                    msg += "\n注意：目标仍在系统盘，不释放 C 盘空间。";
                // ---- 迁移前检查：空间/权限/冲突/磁盘格式/OneDrive ----
                long needBytes = 0;
                foreach (UserFolder f in sel)
                {
                    string srcC = srcMap[f.Name];
                    int fc = 0; long bc = 0;
                    if (doMove && Directory.Exists(srcC)) ScanPath(srcC, ref fc, ref bc);
                    needBytes += bc;
                    string dstC = dstMap[f.Name];
                    try
                    {
                        if (Directory.Exists(dstC) && Directory.GetFileSystemEntries(dstC).Length > 0)
                            msg += "\n冲突提示：" + f.Name + " 目标已存在且非空（" + dstC + "），同名文件先改名备份（.wintune-bak-时间戳）再移入，不直接覆盖。";
                    }
                    catch { }
                    string oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                    if ((!string.IsNullOrEmpty(oneDrive) && srcC.StartsWith(oneDrive, StringComparison.OrdinalIgnoreCase))
                        || srcC.IndexOf("\\OneDrive\\", StringComparison.OrdinalIgnoreCase) >= 0)
                        msg += "\nOneDrive 提示：" + f.Name + " 当前在 OneDrive 同步目录内，迁移后同步关系会变化，请先确认 OneDrive 设置。";
                }
                try
                {
                    DriveInfo drive = new DriveInfo(Path.GetPathRoot(root));
                    if (drive.IsReady)
                    {
                        msg += "\n目标盘可用空间 " + FormatBytes(drive.AvailableFreeSpace)
                            + "，预计需迁移 " + FormatBytes(needBytes) + "，文件系统 " + drive.DriveFormat + "。";
                        if (drive.AvailableFreeSpace < needBytes)
                        { MessageBox.Show("目标盘空间不足：可用 " + FormatBytes(drive.AvailableFreeSpace) + "，需 " + FormatBytes(needBytes) + "。", "WinTune"); return; }
                        if (string.Equals(drive.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase))
                            msg += "\n注意：目标盘是 FAT32，不支持单个大于 4GB 文件与权限设置，建议用 NTFS。";
                    }
                    Directory.CreateDirectory(root);
                    string probe = Path.Combine(root, ".wintune-write-test");
                    File.WriteAllText(probe, "ok"); File.Delete(probe);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("目标目录权限检查失败：" + ex.Message, "WinTune"); return;
                }
                msg += "\n迁移前自动备份注册表原值。有文件失败时不切换该目录指向，可稍后继续迁移。确定继续？";
                if (MessageBox.Show(msg, "确认迁移", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

                // backup registry originals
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
                string backupFile = Backup.NewBackupFile("migrate");
                Backup.Save(Backup.Capture(fake), backupFile, "目录迁移前备份");
                List<string> stateLines = new List<string>();
                foreach (UserFolder f in sel)
                    stateLines.Add(f.Name + "|" + srcMap[f.Name] + "|" + dstMap[f.Name] + "|pending");
                SaveMigrateState(stateLines);

                setBusy(true);
                progress.Value = 0; verifyBox.Text = "校验结果：迁移中…";
                Thread worker = new Thread(delegate()
                {
                    int ok = 0, fail = 0;
                    List<string> report = new List<string>();
                    List<string> errorList = new List<string>();
                    long totalBytes = 0; int totalFiles = 0;
                    Dictionary<string, List<string>> plan = new Dictionary<string, List<string>>();
                    Dictionary<string, string> planError = new Dictionary<string, string>();
                    foreach (UserFolder f in sel)
                    {
                        List<string> files = new List<string>();
                        string src0 = srcMap[f.Name];
                        if (doMove && Directory.Exists(src0))
                        {
                            try
                            {
                                foreach (string fp in Directory.GetFiles(src0, "*", SearchOption.AllDirectories))
                                {
                                    files.Add(fp); totalFiles++;
                                    try { totalBytes += new FileInfo(fp).Length; } catch { }
                                }
                            }
                            catch (Exception ex)
                            {
                                // 枚举失败（子目录无权限等）不能当空目录
                                // 成功并切换指向：记失败，源文件保留。
                                planError[f.Name] = ex.Message;
                                errorList.Add(f.Name + "：枚举源目录失败 " + ex.Message);
                            }
                        }
                        plan[f.Name] = files;
                    }
                    long doneBytes = 0; int doneFiles = 0;
                    DateTime lastProgress = DateTime.MinValue;
                    Action<string> showProgress = delegate(string current)
                    {
                        int pct = totalBytes > 0 ? (int)(doneBytes * 100 / totalBytes)
                            : (totalFiles > 0 ? doneFiles * 100 / totalFiles : 100);
                        if (pct > 100) pct = 100;
                        if (pct < 100 && (DateTime.Now - lastProgress).TotalMilliseconds < 100)
                            return;
                        lastProgress = DateTime.Now;
                        int p2 = pct, df = doneFiles; long db = doneBytes;
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                progress.Value = p2;
                                progressLabel.Text = "迁移进度：" + p2 + "%（" + df + "/" + totalFiles
                                    + " 个文件，" + FormatBytes(db) + "/" + FormatBytes(totalBytes) + "）当前：" + current;
                            });
                        }
                        catch { }
                    };
                    showProgress("准备中");
                    foreach (UserFolder f in sel)
                    {
                        string src = srcMap[f.Name];
                        string dst = dstMap[f.Name];
                        try
                        {
                            MoveResult mr = new MoveResult();
                            if (planError.ContainsKey(f.Name))
                                throw new Exception("枚举源目录失败，未移动、未切换指向：" + planError[f.Name]);
                            if (doMove && Directory.Exists(src)
                                && !string.Equals(src.TrimEnd('\\'), dst.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            {
                                List<string> files = plan[f.Name];
                                Dictionary<string, string> hashes = new Dictionary<string, string>();
                                int step = files.Count > 20 ? files.Count / 20 : 1;
                                for (int i = 0; i < files.Count; i += step)
                                {
                                    try { hashes[files[i]] = Sha256File(files[i]); } catch { }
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
                                // 有失败文件：不切换已知文件夹指向，源文件保留，可继续迁移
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
                            report.Add(line);
                            Logger.Log("迁移目录 " + f.Name + " " + src + " -> " + dst + "；" + line);
                            for (int si = 0; si < stateLines.Count; si++)
                                if (stateLines[si].StartsWith(f.Name + "|"))
                                    stateLines[si] = f.Name + "|" + src + "|" + dst + "|" + (mr.Failed > 0 ? "partial" : "done");
                            SaveMigrateState(stateLines);
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            report.Add(f.Name + "：迁移失败 " + ex.Message + "，未切换指向。");
                            errorList.Add(f.Name + "：" + ex.Message);
                            for (int si = 0; si < stateLines.Count; si++)
                                if (stateLines[si].StartsWith(f.Name + "|"))
                                    stateLines[si] = f.Name + "|" + src + "|" + dst + "|failed";
                            SaveMigrateState(stateLines);
                            Logger.Log("迁移失败 " + f.Name + " : " + ex.Message);
                        }
                    }
                    string reportText = string.Join("\r\n", report.ToArray());
                    if (errorList.Count > 0)
                        reportText += "\r\n错误清单（" + errorList.Count + " 条）：\r\n" + string.Join("\r\n", errorList.ToArray());
                    Logger.Log("迁移校验结果：\r\n" + reportText);
                    int ok2 = ok, fail2 = fail;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            progress.Value = 100;
                            progressLabel.Text = "迁移进度：处理完成（成功 " + ok2 + " 个目录，失败/未完成 " + fail2 + " 个）";
                            verifyBox.Text = "校验结果：\r\n" + reportText;
                            setBusy(false);
                            refresh();
                            string note = fail2 > 0
                                ? "\n\n有 " + fail2 + " 个目录存在失败文件，未切换其已知文件夹指向，源文件保留在原位置；关闭占用程序后点「继续未完成迁移」重试。"
                                : "";
                            MessageBox.Show("迁移完成：成功 " + ok2 + " 个目录，失败/未完成 " + fail2 + " 个。" + note
                                + "\n\n校验结果：\n" + reportText + "\n\n备份：" + backupFile
                                + "\n注销或重启资源管理器后完全生效。", "结果");
                        });
                    }
                    catch { }
                });
                worker.IsBackground = true;
                worker.Start();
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

                setBusy(true);
                progress.Value = 0;
                progressLabel.Text = rollback ? "回滚中…" : "继续迁移中…";
                Thread worker = new Thread(delegate()
                {
                    int ok = 0, fail = 0, movedFiles = 0, failedFiles = 0, backups = 0;
                    List<string> report = new List<string>();
                    List<string> errors = new List<string>();
                    List<string> remain = new List<string>(keepLines);
                    if (keepLines.Count > 0 && rollback) { /* 异常记录保留待人工处理 */ }
                    foreach (string[] e in entries)
                    {
                        UserFolder f = null;
                        foreach (UserFolder uf in Folders) if (uf.Name == e[0]) f = uf;
                        string from = rollback ? e[2] : e[1];
                        string to = rollback ? e[1] : e[2];
                        try
                        {
                            MoveResult mr = new MoveResult();
                            if (Directory.Exists(from)
                                && !string.Equals(from.TrimEnd('\\'), to.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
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
                    // 保留未完成/已完成记录供重试或回滚。
                    bool cleared = false;
                    try
                    {
                        if (fail == 0 && malformed == 0)
                        {
                            if (File.Exists(MigrateStateFile)) File.Delete(MigrateStateFile);
                            cleared = true;
                        }
                        else SaveMigrateState(remain);
                    }
                    catch (Exception ex) { errors.Add("状态文件处理失败：" + ex.Message); }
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
                            progress.Value = fail == 0 ? 100 : 0;
                            progressLabel.Text = (rollback ? "回滚" : "继续迁移")
                                + "完成：成功 " + ok + " 个目录，失败 " + fail + " 个";
                            verifyBox.Text = "校验结果：\r\n" + reportText;
                            setBusy(false);
                            refresh();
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
                    catch { }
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

            Action load = delegate
            {
                refresh.Enabled = false;
                lv.Items.Clear();
                lv.Items.Add(new ListViewItem(new string[] { "读取中…", "", "", "", "", "", "", "" }));
                Thread th = new Thread(delegate()
                {
                    List<string[]> rows = CollectDiskRows();
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (lv.IsDisposed) return;
                            lv.BeginUpdate();
                            lv.Items.Clear();
                            foreach (string[] r in rows)
                            {
                                ListViewItem li = new ListViewItem(r[0]);
                                for (int i = 1; i < r.Length; i++) li.SubItems.Add(r[i]);
                                li.Tag = r[0].TrimEnd(':');
                                lv.Items.Add(li);
                            }
                            if (rows.Count == 0)
                                lv.Items.Add(new ListViewItem(new string[] { "未找到磁盘", "", "", "", "", "", "", "" }));
                            lv.EndUpdate();
                            refresh.Enabled = true;
                        });
                    }
                    catch { }
                });
                th.IsBackground = true; th.Start();
            };
            refresh.Click += delegate { load(); };
            defrag.Click += delegate { LaunchDiskTool("dfrgui.exe", "", "碎片整理和优化驱动器"); };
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
                LaunchDiskTool("cleanmgr.exe", "/d " + selectedLetter(), "磁盘清理");
            };
            chkdsk.Click += delegate
            {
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
            Action enableButtons = delegate
            {
                foreach (Button bb in buttons) bb.Enabled = true;
            };
            string[,] jobs = new string[,] {
                { "SFC 扫描修复", "sfc.exe /scannow" },
                { "DISM 检查健康", "dism.exe /online /cleanup-image /checkhealth" },
                { "DISM 扫描健康", "dism.exe /online /cleanup-image /scanhealth" },
                { "DISM 修复映像", "dism.exe /online /cleanup-image /restorehealth" },
            };
            for (int i = 0; i < jobs.GetLength(0); i++)
            {
                string name = jobs[i, 0], cmd = jobs[i, 1];
                Button b = MakeButton(name, 0, 152);
                buttons.Add(b);
                b.Click += delegate
                {
                    foreach (Button bb in buttons) bb.Enabled = false;
                    resetBar100();
                    bar.Style = ProgressBarStyle.Marquee;
                    status.Text = "运行中：" + name + "（" + cmd + "）";
                    output.Text = "";
                    Logger.Log("系统修复开始 " + name + " " + cmd);
                    Thread th = new Thread(delegate()
                    {
                        int code = -1;
                        int lastPct = 0;
                        StringBuilder all = new StringBuilder();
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
                                // stderr 异步读：只读 stdout 时 stderr 管道填满会死锁
                                proc.ErrorDataReceived += delegate(object sender,
                                    System.Diagnostics.DataReceivedEventArgs ev)
                                {
                                    if (ev.Data == null) return;
                                    string snap;
                                    lock (all) { all.AppendLine(ev.Data); snap = all.ToString(); }
                                    try
                                    {
                                        BeginInvoke((MethodInvoker)delegate
                                        {
                                            output.Text = snap;
                                            output.SelectionStart = output.Text.Length;
                                            output.ScrollToCaret();
                                        });
                                    }
                                    catch { }
                                };
                                proc.BeginErrorReadLine();
                                string line;
                                while ((line = proc.StandardOutput.ReadLine()) != null)
                                {
                                    string snapshot;
                                    lock (all) { all.AppendLine(line); snapshot = all.ToString(); }
                                    // 解析百分比进度（SFC/DISM 输出含 xx%）
                                    int pct = -1;
                                    int pctIdx = line.IndexOf('%');
                                    if (pctIdx > 0)
                                    {
                                        int start = pctIdx - 1;
                                        while (start >= 0 && (char.IsDigit(line[start]) || line[start] == '.')) start--;
                                        double pctD;
                                        if (double.TryParse(line.Substring(start + 1, pctIdx - start - 1),
                                            System.Globalization.NumberStyles.Float,
                                            System.Globalization.CultureInfo.InvariantCulture, out pctD))
                                            pct = (int)Math.Round(pctD);
                                        if (pct >= 0 && pct <= 100) lastPct = pct;
                                    }
                                    try
                                    {
                                        BeginInvoke((MethodInvoker)delegate
                                        {
                                            output.Text = snapshot;
                                            output.SelectionStart = output.Text.Length;
                                            output.ScrollToCaret();
                                            if (pct >= 0 && pct <= 100)
                                            {
                                                setBarPct(pct);
                                                status.Text = "运行中：" + name + " " + pct + "%";
                                            }
                                        });
                                    }
                                    catch { }
                                }
                                proc.WaitForExit();
                                proc.WaitForExit(); // 等 stderr 异步回调排空
                                code = proc.ExitCode;
                            }
                        }
                        catch (Exception ex) { lock (all) all.AppendLine("启动失败：" + ex.Message); }
                        string result = name + " 完成，退出码 " + code
                            + (code == 0 ? "（正常）" : "（有异常，见上方输出）");
                        Logger.Log("系统修复结果 " + result);
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                try
                                {
                                    // 失败不置 100：停在实际进度（无进度输出则 0）
                                    setBarPct(code == 0 ? 100 : lastPct);
                                    status.Text = result;
                                    string finalText;
                                    lock (all) finalText = all.ToString();
                                    output.Text = finalText + "\r\n" + result;
                                }
                                finally { enableButtons(); }
                            });
                        }
                        catch { }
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
            drvBtn.Click += delegate { ShowDriverUninstallDialog(status, output); };

            dllHelpBtn.Click += delegate
            {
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
                    int found = 0;
                    // 2015-2022 统一运行库：注册表 Runtimes 键最可靠
                    foreach (string arch in new string[] { "x64", "x86" })
                    {
                        string ver = null; bool installed = false;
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
                        catch { }
                        sb.AppendLine("VC++ 2015-2022 " + arch + "：" + (installed
                            ? "已安装" + (string.IsNullOrEmpty(ver) ? "" : "（" + ver + "）")
                            : "未检测到"));
                        if (installed) found++;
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
                        catch { }
                    }
                    foreach (string ver in oldVers)
                    {
                        List<string> hits = new List<string>();
                        foreach (string dn in uninstallNames)
                            if (dn.IndexOf(ver) >= 0) hits.Add(dn);
                        sb.AppendLine("VC++ " + ver + "：" + (hits.Count > 0
                            ? "已安装（" + string.Join("；", hits.ToArray()) + "）"
                            : "未检测到"));
                        if (hits.Count > 0) found++;
                    }
                    sb.AppendLine();
                    sb.AppendLine("[关键运行库 DLL]");
                    string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    string sysWow = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.Windows), "SysWOW64");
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
                    sb.AppendLine(found > 0
                        ? "结论：已检测到 " + found + " 类 VC++ 运行库。程序仍报缺 DLL 时，先对报错名字：msvcp140/vcruntime140 缺失装 2015-2022 对应位数版，msvcr100 缺失装 2010 版。"
                        : "结论：未检测到 VC++ 运行库。建议到微软官网安装 VC++ 2015-2022 x64 与 x86 两个版本（本工具离线，不自动下载）。");
                    string text = sb.ToString();
                    Logger.Log("系统修复结果 VC++ 运行库检测完成，检测到 " + found + " 类");
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                setBarPct(100);
                                status.Text = "VC++ 运行库检测完成，检测到 " + found + " 类";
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
                    int ok = 0, fail = 0, missing = 0;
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
                            else if (code != -3)
                            {
                                fail++;
                                line = "失败（退出码 " + code + (code == -2 ? "，超时已终止" : "") + "）" + path;
                            }
                            else { fail++; line = null; }
                        }
                        if (line != null) sb.AppendLine(line);
                        int done = i + 1;
                        string snap = sb.ToString();
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                bar.Value = Math.Max(bar.Minimum,
                                    Math.Min(bar.Maximum, done));
                                status.Text = "运行中：重新注册系统 DLL " + done + " / " + targets.Count
                                    + "（成功 " + ok + "，失败 " + fail + "，跳过 " + missing + "）";
                                output.Text = snap;
                                output.SelectionStart = output.Text.Length;
                                output.ScrollToCaret();
                            });
                        }
                        catch { }
                    }
                    string summary = "重新注册完成：成功 " + ok + " 个，失败跳过 " + fail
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
                                setBarPct(100);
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
                Action updateCheckAll = delegate
                {
                    bool all = lv.Items.Count > 0;
                    foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                    checkAll.Text = all ? "取消" : "全选";
                };
                checkAll.Click += delegate
                {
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
                    busy = true; setBusy();
                    status.Text = "读取驱动列表中（pnputil /enum-drivers）…";
                    Thread th = new Thread(delegate()
                    {
                        string outText;
                        int code = Runner.Run("pnputil /enum-drivers", out outText, 120);
                        int filtered;
                        List<DriverPkg> pkgs = ParseDriverPackages(outText, out filtered);
                        Logger.Log("驱动卸载枚举：第三方 " + pkgs.Count + " 个，隐藏系统/Microsoft "
                            + filtered + " 个，退出码 " + code);
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                lv.BeginUpdate();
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
                                lv.EndUpdate();
                                updateCheckAll();
                                status.Text = code == 0
                                    ? "共 " + pkgs.Count + " 个第三方驱动（已隐藏系统/Microsoft 驱动 "
                                        + filtered + " 个）。勾选要卸载的驱动。"
                                    : "读取失败，退出码 " + code + "，见下方输出。";
                                if (code != 0) log.Text = outText ?? "";
                                busy = false; setBusy();
                            });
                        }
                        catch { }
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
                            int done = i + 1;
                            string snap = sb.ToString();
                            try
                            {
                                f.BeginInvoke((MethodInvoker)delegate
                                {
                                    status.Text = "卸载中 " + done + " / " + sel.Count
                                        + "（成功 " + ok + "，失败 " + fail + "）";
                                    log.Text = snap;
                                    log.SelectionStart = log.Text.Length;
                                    log.ScrollToCaret();
                                });
                            }
                            catch { }
                        }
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
                                log.Text = finalText;
                                log.SelectionStart = log.Text.Length;
                                log.ScrollToCaret();
                                status.Text = summary;
                                mainStatus.Text = summary;
                                mainOutput.Text = finalText;
                                busy = false; setBusy();
                                doRefresh();
                            });
                        }
                        catch { }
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
            public CleanCat(string n, string note, bool def, params string[] paths)
            { Name = n; Note = note; DefaultCheck = def; Paths = paths; }
        }

        // 回收站用系统接口清空（逐文件删 $Recycle.Bin 会留下元数据/权限问题）
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        static string[] ExpandPaths(string[] raw)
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
                    catch { }
                }
                else list.Add(p);
            }
            return list.ToArray();
        }

        static void ScanPath(string path, ref int files, ref long bytes)
        {
            try
            {
                if (File.Exists(path))
                { files++; try { bytes += new FileInfo(path).Length; } catch { } return; }
                if (!Directory.Exists(path)) return;
                foreach (string fp in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                { files++; try { bytes += new FileInfo(fp).Length; } catch { } }
            }
            catch { }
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
                    status.Text = "预计可释放（已勾选分类）约 " + FormatBytes(checkedBytes())
                        + "。勾选要清理的分类后点「清理所选」。";
            };
            Action updateCheckAll = delegate
            {
                bool all = lv.Items.Count > 0;
                foreach (ListViewItem li in lv.Items) if (!li.Checked) { all = false; break; }
                checkAll.Text = all ? "取消" : "全选";
            };
            checkAll.Click += delegate
            {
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

            scan.Click += delegate
            {
                if (busy) return;
                busy = true;
                scan.Enabled = false; clean.Enabled = false; checkAll.Enabled = false; lv.Enabled = false;
                status.Text = "扫描中…";
                Thread th = new Thread(delegate()
                {
                    for (int i = 0; i < cats.Count; i++)
                    {
                        CleanCat c = cats[i];
                        int files = 0; long bytes = 0;
                        if (!c.IsDns)
                            foreach (string p in ExpandPaths(c.Paths)) ScanPath(p, ref files, ref bytes);
                        c.Scanned = true; c.ScannedFiles = files; c.ScannedBytes = bytes;
                        int idx = i, f2 = files; long b2 = bytes;
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                lv.Items[idx].SubItems[1].Text = c.IsDns ? "-" : f2.ToString();
                                lv.Items[idx].SubItems[2].Text = c.IsDns ? "-" : FormatBytes(b2);
                                bar.Value = (idx + 1) * 100 / cats.Count;
                                status.Text = "扫描中：" + c.Name;
                            });
                        }
                        catch { }
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            busy = false;
                            scan.Enabled = true; clean.Enabled = true; checkAll.Enabled = true; lv.Enabled = true;
                            updateEstimate();
                        });
                    }
                    catch { }
                });
                th.IsBackground = true; th.Start();
            };

            clean.Click += delegate
            {
                List<CleanCat> sel = new List<CleanCat>();
                foreach (ListViewItem li in lv.Items) if (li.Checked) sel.Add((CleanCat)li.Tag);
                if (busy) return;
                if (sel.Count == 0) { MessageBox.Show("先勾选要清理的分类。", "WinTune"); return; }
                if (MessageBox.Show("清理所选 " + sel.Count + " 个分类（预计可释放约 "
                    + FormatBytes(checkedBytes()) + "，只算勾选分类）？占用/权限不足的文件自动跳过。",
                    "确认清理", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                busy = true;
                scan.Enabled = false; clean.Enabled = false; checkAll.Enabled = false; lv.Enabled = false;
                Thread th = new Thread(delegate()
                {
                    int okFiles = 0, skipFiles = 0, failFiles = 0;
                    long freed = 0;
                    List<string> lines = new List<string>();
                    for (int i = 0; i < sel.Count; i++)
                    {
                        CleanCat c = sel[i];
                        int ok = 0, skip = 0, fail = 0; long bytes = 0;
                        if (c.IsDns)
                        {
                            string output;
                            int code = Runner.Run("ipconfig.exe /flushdns", out output, 60);
                            if (code == 0) ok++; else fail++;
                        }
                        else if (c.IsRecycle)
                        {
                            // SHERB_NOCONFIRMATION|SHERB_NOPROGRESSUI|SHERB_NOSOUND
                            long before = c.ScannedBytes;
                            if (!c.Scanned)
                            {
                                int bf = 0;
                                foreach (string p in ExpandPaths(c.Paths)) ScanPath(p, ref bf, ref before);
                            }
                            int hr = SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
                            if (hr == 0) { ok++; bytes = before; }
                            else { fail++; Logger.Log("清空回收站失败 HRESULT=0x" + hr.ToString("X8")); }
                        }
                        else
                        {
                            // 搜索索引被 WSearch 服务占用：先停服务删索引，删完重启自动重建；
                            // 服务原本没运行则不启动，保持原状态。
                            bool restartSearch = false;
                            if (c.IsSearch)
                            {
                                string stopOut;
                                restartSearch = Runner.Run("net.exe stop WSearch /y", out stopOut, 120) == 0;
                            }
                            foreach (string p in ExpandPaths(c.Paths))
                            {
                                List<string> targets = new List<string>();
                                try
                                {
                                    if (File.Exists(p)) targets.Add(p);
                                    else if (Directory.Exists(p))
                                        targets.AddRange(Directory.GetFiles(p, "*", SearchOption.AllDirectories));
                                }
                                catch { skip++; }
                                foreach (string fp in targets)
                                {
                                    long size = 0;
                                    try { size = new FileInfo(fp).Length; } catch { }
                                    try
                                    {
                                        File.SetAttributes(fp, FileAttributes.Normal);
                                        File.Delete(fp);
                                        ok++; bytes += size;
                                    }
                                    catch (UnauthorizedAccessException) { skip++; }
                                    catch (IOException) { skip++; }
                                    catch { fail++; }
                                }
                            }
                            if (restartSearch)
                            {
                                string startOut;
                                Runner.Run("net.exe start WSearch", out startOut, 120);
                            }
                        }
                        okFiles += ok; skipFiles += skip; failFiles += fail; freed += bytes;
                        string line = c.Name + "：成功 " + ok + "，跳过 " + skip + "，失败 " + fail
                            + (c.IsDns ? "" : "，释放 " + FormatBytes(bytes));
                        lines.Add(line);
                        Logger.Log("垃圾清理 " + line);
                        // 清理后刷新该分类剩余文件数/大小，列表与预计同步更新
                        int remainFiles = 0; long remainBytes = 0;
                        if (!c.IsDns)
                            foreach (string p in ExpandPaths(c.Paths))
                                ScanPath(p, ref remainFiles, ref remainBytes);
                        c.Scanned = true; c.ScannedFiles = remainFiles; c.ScannedBytes = remainBytes;
                        int idx = i, catIdx = cats.IndexOf(c);
                        int rf = remainFiles; long rb = remainBytes;
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                if (catIdx >= 0 && catIdx < lv.Items.Count)
                                {
                                    lv.Items[catIdx].SubItems[1].Text = c.IsDns ? "-" : rf.ToString();
                                    lv.Items[catIdx].SubItems[2].Text = c.IsDns ? "-" : FormatBytes(rb);
                                }
                                bar.Value = (idx + 1) * 100 / sel.Count;
                                status.Text = "清理中：" + c.Name;
                            });
                        }
                        catch { }
                    }
                    string report = string.Join("\r\n", lines.ToArray())
                        + "\r\n合计：成功 " + okFiles + "，跳过 " + skipFiles + "，失败 " + failFiles
                        + "，释放约 " + FormatBytes(freed);
                    Logger.Log("垃圾清理结果：\r\n" + report);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            busy = false;
                            scan.Enabled = true; clean.Enabled = true; checkAll.Enabled = true; lv.Enabled = true;
                            status.Text = "清理完成：成功 " + okFiles + "，跳过 " + skipFiles + "，失败 " + failFiles
                                + "，释放约 " + FormatBytes(freed)
                                + "；已刷新列表，已勾选分类剩余约 " + FormatBytes(checkedBytes()) + "。";
                            MessageBox.Show(report, "清理结果");
                        });
                    }
                    catch { }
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
            refreshBtn.Click += delegate { refresh(); };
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

            List<string[]> apps = new List<string[]>();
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
                                    apps.Add(new string[] { name, version, publisher, cmd });
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
            apps.Sort(delegate(string[] a, string[] b) { return string.Compare(a[0], b[0], true); });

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
            search.TextChanged += delegate { fill(); };
            fill();

            Panel bottom = new Panel(); bottom.Dock = DockStyle.Fill;
            Label hint = MakeLabel("共 " + apps.Count + " 个软件。勾选后点卸载，会依次运行各自的卸载程序。", 12, 16, 9.5f, false);
            bottom.Controls.Add(hint);
            Button refresh = MakeButton("刷新", 0, 10);
            refresh.Click += delegate { ShowModule("软件卸载"); };
            bottom.Controls.Add(refresh);
            Button uninstall = MakeButton("卸载所选", 0, 10);
            uninstall.BackColor = Color.FromArgb(200, 60, 0); uninstall.ForeColor = Color.White;
            uninstall.Click += delegate
            {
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
                uninstall.Enabled = false; refresh.Enabled = false; lv.Enabled = false;
                hint.Text = "卸载中…";
                Thread th = new Thread(delegate()
                {
                    int ok = 0, fail = 0;
                    List<string> failures = new List<string>();
                    foreach (string[] a in sel)
                    {
                        try
                        {
                            Logger.Log("卸载软件 " + a[0]);
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                { hint.Text = "卸载中：" + a[0] + "（等待卸载程序结束）"; });
                            }
                            catch { }
                            using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(
                                new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + a[3])
                                { UseShellExecute = false, CreateNoWindow = true }))
                            {
                                if (proc == null) throw new Exception("卸载程序启动失败");
                                proc.WaitForExit(); // 串行：等当前卸载结束再下一个
                                Logger.Log("卸载结束 " + a[0] + " 退出码 " + proc.ExitCode);
                                if (proc.ExitCode == 0) ok++;
                                else
                                {
                                    fail++;
                                    failures.Add(a[0] + "：退出码 " + proc.ExitCode
                                        + "（可能取消或卸载失败）");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            failures.Add(a[0] + "：" + ex.Message);
                            Logger.Log("卸载失败 " + a[0] + " : " + ex.Message);
                        }
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            uninstall.Enabled = true; refresh.Enabled = true; lv.Enabled = true;
                            hint.Text = "卸载完成：成功 " + ok + " 个，失败/取消 " + fail
                                + " 个。点刷新更新列表。";
                            string msg = "卸载完成：成功 " + ok + " 个，失败/取消 " + fail + " 个。";
                            if (failures.Count > 0)
                                msg += "\n" + string.Join("\n", failures.ToArray());
                            msg += "\n点「刷新」更新软件列表。";
                            MessageBox.Show(msg, "卸载结果");
                        });
                    }
                    catch { }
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
                foreach (Control c in inputs) c.Enabled = false;
                status.Text = title + "进行中…";
                result.Text = title + "进行中，请稍候…";
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string text;
                    try { text = collect(); }
                    catch (Exception ex) { text = title + "失败：" + ex.Message; }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (result.IsDisposed) return;
                            result.Text = text;
                            status.Text = title + "完成 " + DateTime.Now.ToString("HH:mm:ss")
                                + "，结果已写入日志。";
                            foreach (Control c in inputs)
                                if (!c.IsDisposed) c.Enabled = true;
                        });
                    }
                    catch { }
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
                string msg = LanSpeedServer.IsRunning
                    ? LanSpeedServer.Stop() : LanSpeedServer.Start();
                serverBtn.Text = LanSpeedServer.IsRunning
                    ? "关闭内网测速服务端" : "开启内网测速服务端";
                status.Text = msg;
                result.Text = msg + "\r\n本机 IP 见「内网测速」结果的网卡列表，"
                    + "或在首页/网络状态查看；对端填本机 IP 后点「内网测速」。";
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
