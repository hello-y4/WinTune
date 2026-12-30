using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinTune
{
    static class Program
    {
        static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            try { Logger.Log("未处理异常: " + e.Exception); } catch { }
            try
            {
                MessageBox.Show("发生未处理异常，已记录日志。\n" + e.Exception.Message,
                    "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool createdNew;
            Mutex mutex = new Mutex(true, @"Local\WinTune.SingleInstance", out createdNew);
            if (!createdNew)
            {
                MessageBox.Show("WinTune 已在运行，请切换到已打开的窗口。", "WinTune",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                mutex.Dispose();
                return;
            }
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += OnThreadException;
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    try { Logger.Log("未处理异常(AppDomain): " + e.ExceptionObject); } catch { }
                };
                MintTheme.Refresh(); // 薄荷绿主题，浅色/深色跟随系统
                AppPaths.Init();
                Reg.Sys = SysDetect.Detect();
                Logger.Log("启动 " + Reg.Sys.Summary + " 便携目录=" + AppPaths.BaseDir);
                Application.Run(new MainForm());
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
                mutex.Dispose();
            }
        }
    }

    public partial class MainForm : Form
    {
        static readonly string[] Modules = new string[] {
            "首页", "系统优化", "隐私控制", "网络优化", "安全更新", "垃圾清理", "软件卸载", "启动管理",
            "共享修复", "系统修复", "磁盘优化", "备份还原", "网速测试", "Windows工具", "清理组织管理", "用户目录迁移" };

        ListBox nav;
        Panel content;
        Label sysLabel;
        // registry page controls
        ListView list;
        TextBox searchBox;
        Label detailLabel, countLabel;
        MintProgressBar progress;
        bool restorePointEnabled = false;

        List<TuneItem> allItems;
        Dictionary<string, TuneItem> byId = new Dictionary<string, TuneItem>();
        HashSet<string> checkedIds = new HashSet<string>();
        Dictionary<string, bool> pendingChecks = new Dictionary<string, bool>();
        // 批量「取消勾选」/组标题整组取消清掉的勾选：只清勾选状态、
        // 不进待应用队列，点「应用」不还原已优化项。只有手动取消单个
        // 已优化项（pendingChecks=false）点应用才还原该项。
        HashSet<string> bulkClearedIds = new HashSet<string>();
        // 本次运行已执行的开关型命令项（有恢复命令）：列表保持勾选，取消勾选点应用执行恢复命令。
        HashSet<string> appliedCommandIds = new HashSet<string>();
        string currentModule = "系统优化";
        bool rebuilding = false;
        bool applying = false;
        // 慢探测（进程/WMI/COM）状态：页面先显示，后台并行探测后
        // 逐项刷新。knownStates 是上次探到的状态（切页回来先显示旧值
        // 再后台更新，不再整页等探测）；stateSeq 使过期后台结果不写 UI。
        Dictionary<string, string> knownStates = new Dictionary<string, string>();
        static readonly System.Threading.Semaphore ProbeSemaphore =
            new System.Threading.Semaphore(8, 8);
        int stateSeq = 0;
        int statePending = 0;
        Dictionary<Control, bool> savedEnabled = new Dictionary<Control, bool>();
        int hwLoadSeq = 0;

        public MainForm()
        {
            Text = "WinTune - Windows 10/11 个性化优化工具";
            Width = 1180; Height = 760;
            MinimumSize = new Size(1020, 620);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = MintTheme.Salt;
            ForeColor = MintTheme.Ink;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.AllPaintingInWmPaint, true);

            allItems = Catalog.All();
            foreach (TuneItem it in allItems)
            {
                if (it.Module == "注册表优化" || it.Module == "服务优化")
                    it.Module = "系统优化";
                else if (it.Module == "局域网共享修复") it.Module = "共享修复";
                else if (it.Module == "安全管理" || it.Module == "系统修复")
                    it.Module = "安全更新";
                // 隐私控制 / 网络优化 独立模块，不合并
            }
            string[] sysOnly = new string[] {
                "sys_no_error_report", "sys_no_restore_point", "sys_no_uac", "svc_pcasvc",
                "sys_no_ceip", "sys_hide_action_center", "sec_remote_assist_off", "net_delivery_opt_off",
                "sys_no_defrag_schedule", "sys_no_crash_dump", "sys_no_uac_shield", "sys_no_homegroup",
                "power_no_hibernate", "sys_win11_classic_menu", "sec_smartscreen_off", "net_ipv6_off",
                "sys_no_recent_docs", "sys_skip_ie_first_run", "sys_desktop_this_pc", "sys_desktop_user_folder",
                "sys_taskbar_combine", "sys_tray_all_icons", "sys_no_search_ad", "tb_search_icon",
                "sys_no_shortcut_suffix", "sys_no_shortcut_arrow", "exp_ext", "sys_no_search_index",
                "sys_no_troubleshoot_svc", "sys_sysmain_delayed", "sys_no_item_checkbox", "sys_cmd_context_menu", "sys_small_taskbar_icons", "sys_no_download_warning", "sys_no_transparency", "sys_always_scrollbars", "sys_no_animation", "sys_open_maximized", "sys_notify_duration", "sys_ime_default_english", "sys_no_update_reboot", "sys_no_first_logon_anim", "sys_no_lock_screen", "sys_skip_lock_to_desktop", "sys_hide_task_view", "sys_hide_security_center_icon", "tb_hide_news", "tb_hide_widgets", "sys_no_reserved_storage", "sys_remove_onedrive", "sys_mergeide", "sys_no_crash_reboot", "sys_usb_power_off_remove" };
            string[] secOnly = new string[] {
                "svc_bitlocker_off", "sec_firewall_off", "sec_defender_off", "sec_wu_service_off", "sec_no_auto_driver" };
            List<TuneItem> filtered = new List<TuneItem>();
            foreach (TuneItem it in allItems)
            {
                if (it.Module == "安全更新" || it.Id == "svc_bitlocker_off")
                {
                    if (Array.IndexOf(secOnly, it.Id) >= 0)
                    { it.Module = "安全更新"; filtered.Add(it); }
                    continue;
                }
                if (it.Module == "隐私控制" || it.Module == "网络优化")
                { filtered.Add(it); continue; }
                if (it.Module != "系统优化" && it.Id != "sec_remote_assist_off" && it.Id != "sec_smartscreen_off")
                { filtered.Add(it); continue; }
                if (Array.IndexOf(sysOnly, it.Id) >= 0)
                { it.Module = "系统优化"; filtered.Add(it); }
            }
            Dictionary<string, int> origIndex = new Dictionary<string, int>();
            for (int oi = 0; oi < filtered.Count; oi++)
                if (!origIndex.ContainsKey(filtered[oi].Id)) origIndex[filtered[oi].Id] = oi;
            filtered.Sort(delegate(TuneItem a, TuneItem b)
            {
                int ia = Array.IndexOf(sysOnly, a.Id), ib = Array.IndexOf(sysOnly, b.Id);
                if (ia < 0) ia = 999; if (ib < 0) ib = 999;
                int cmp = ia.CompareTo(ib);
                if (cmp != 0) return cmp;
                int oa, ob;
                if (!origIndex.TryGetValue(a.Id, out oa)) oa = 9999;
                if (!origIndex.TryGetValue(b.Id, out ob)) ob = 9999;
                return oa.CompareTo(ob);
            });
            allItems = filtered;
            foreach (TuneItem t in allItems) byId[t.Id] = t;

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 2; root.RowCount = 2;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 178));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.Margin = new Padding(0); root.Padding = new Padding(0);
            Controls.Add(root);

            Panel top = new MintGradientPanel();
            top.Dock = DockStyle.Fill;
            Label title = new Label();
            title.Text = "WinTune";
            title.Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold);
            title.Tag = "onprimary"; title.ForeColor = MintTheme.OnPrimary;
            title.AutoSize = true; title.Location = new Point(14, 8);
            sysLabel = new Label();
            sysLabel.Text = Reg.Sys.Summary + (AppPaths.Portable ? " · 便携模式" : " · 数据目录在 LocalAppData");
            sysLabel.Tag = "onprimary"; sysLabel.ForeColor = MintTheme.OnPrimary;
            sysLabel.AutoSize = true; sysLabel.Location = new Point(140, 15);
            top.Controls.Add(title); top.Controls.Add(sysLabel);
            root.Controls.Add(top, 0, 0);
            root.SetColumnSpan(top, 2);

            nav = new ListBox();
            nav.Dock = DockStyle.Fill;
            nav.Font = new Font("Microsoft YaHei UI", 10.5f);
            nav.IntegralHeight = false;
            nav.HorizontalScrollbar = false;
            nav.BorderStyle = BorderStyle.None;
            nav.Tag = "nav";
            nav.BackColor = MintTheme.Mint50;
            nav.ForeColor = MintTheme.Ink;
            nav.ItemHeight = 34;
            nav.DrawMode = DrawMode.OwnerDrawFixed;
            nav.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (Brush b = new SolidBrush(selected ? MintTheme.Mint100 : MintTheme.Mint50))
                    e.Graphics.FillRectangle(b, e.Bounds);
                if (selected)
                    using (Brush b = new SolidBrush(MintTheme.Mint500))
                        e.Graphics.FillRectangle(b, e.Bounds.X, e.Bounds.Y, 4, e.Bounds.Height);
                Font font = selected
                    ? new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold) : nav.Font;
                TextRenderer.DrawText(e.Graphics, Convert.ToString(nav.Items[e.Index]), font,
                    e.Bounds, selected ? MintTheme.Teal900 : MintTheme.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                if (selected) font.Dispose();
            };
            foreach (string m in Modules) nav.Items.Add("    " + m);
            nav.SelectedIndexChanged += delegate { ShowModule(Convert.ToString(nav.SelectedItem).Trim()); };
            root.Controls.Add(nav, 0, 1);

            content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = MintTheme.Mint50;
            root.Controls.Add(content, 1, 1);

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (applying) e.Cancel = true;
            };
            // SelectedIndex 0 已触发 ShowModule("首页")，不要再显式调用一遍，
            // 否则首页建两次、硬件采集跑两遍且互相覆盖。
            nav.SelectedIndex = 0;
            if (content.Controls.Count == 0) ShowModule("首页");
            Load += delegate { CheckJournal(); };
            // 系统切换浅色/深色时跟随
            SystemEvents.UserPreferenceChanged += delegate
            {
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (!MintTheme.Refresh()) return;
                        MintTheme.Apply(this);
                        nav.Invalidate();
                        if (list != null && !list.IsDisposed) RebuildList();
                    });
                }
                catch { }
            };
        }

        void CheckJournal()
        {
            try
            {
                if (File.Exists(AppPaths.JournalFile))
                {
                    DialogResult r = MessageBox.Show(
                        "检测到上次操作未正常完成（可能崩溃或断电）。\n是=按事务日志回滚；否=保留日志下次再问；取消=放弃回滚并删除日志。",
                        "异常检测", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                    if (r == DialogResult.Cancel)
                    {
                        try { File.Delete(AppPaths.JournalFile); } catch { }
                        Logger.Log("用户放弃事务回滚，日志已删除");
                    }
                    if (r == DialogResult.Yes)
                    {
                        int fail = Backup.Restore(Backup.Load(AppPaths.JournalFile));
                        Logger.Log("启动时事务回滚完成，失败 " + fail + " 条记录");
                        if (fail == 0) File.Delete(AppPaths.JournalFile);
                        else Logger.Log("事务回滚有失败，保留事务日志供下次重试");
                        MessageBox.Show(fail == 0 ? "回滚完成。"
                            : "回滚未全部成功，失败 " + fail + " 条记录，事务日志已保留，详见日志。", "WinTune");
                    }
                    else Logger.Log("用户取消事务回滚，保留事务日志");
                    if (list != null && !list.IsDisposed) RebuildList();
                }
            }
            catch (Exception ex) { Logger.Log("事务日志检查失败: " + ex.Message); }
        }

        void ShowModule(string module)
        {
            if (string.IsNullOrEmpty(module)) return;
            if (applying) return;
            // bulkClearedIds 不随切页清空：点「取消」切走再回来，
            // 已优化项不应自动重新勾选。
            currentModule = module;
            list = null; searchBox = null;
            detailLabel = null; countLabel = null; progress = null;
            // 切页防闪：冻结 content 重绘 + 挂起布局，旧页移除、新页
            // 逐个建控件、主题重染都在冻结期间完成，最后一次性重绘，
            // 不再闪空白底色/半成品页面。
            bool freeze = content != null && content.IsHandleCreated;
            if (freeze) SendMessage(content.Handle, 0x000B /*WM_SETREDRAW*/,
                IntPtr.Zero, IntPtr.Zero);
            SuspendLayout();
            if (content != null) content.SuspendLayout();
            try
            {
                while (content.Controls.Count > 0)
                {
                    Control old = content.Controls[0];
                    content.Controls.Remove(old);
                    old.Dispose();
                }
                if (module == "系统修复") BuildRepairPage();
                else if (module == "Windows工具") BuildWinToolsPage();
                else if (module == "用户目录迁移") BuildMigratePage();
                else if (module == "启动管理") BuildStartupPage();
                else if (module == "软件卸载") BuildUninstallPage();
                else if (module == "垃圾清理") BuildCleanPage();
                else if (module == "系统优化" || module == "共享修复" || module == "安全更新"
                    || module == "隐私控制" || module == "网络优化" || module == "磁盘优化"
                    || module == "清理组织管理") BuildItemPage(module);
                else if (module == "首页") BuildHomePage();
                else if (module == "备份还原") BuildBackupPage();
                else if (module == "网速测试") BuildSpeedPage();
                else BuildPlaceholderPage(module);
                EnableDoubleBuffer(content);
                MintTheme.Apply(content);
            }
            finally
            {
                if (content != null)
                {
                    content.ResumeLayout(false);
                    content.PerformLayout();
                }
                ResumeLayout(false);
                if (freeze)
                {
                    SendMessage(content.Handle, 0x000B /*WM_SETREDRAW*/,
                        (IntPtr)1, IntPtr.Zero);
                    content.Invalidate(true);
                }
            }
            nav.Invalidate();
        }

        // 递归给容器/列表开双缓冲（DoubleBuffered/SetStyle 为 protected，
        // 经反射设置）：切页、滚动、逐项刷新状态时不闪烁。
        static readonly System.Reflection.PropertyInfo DoubleBufferedProp =
            typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.MethodInfo SetStyleMethod =
            typeof(Control).GetMethod("SetStyle",
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic);
        static void EnableDoubleBuffer(Control root)
        {
            if (root == null || root.IsDisposed) return;
            try
            {
                System.Reflection.PropertyInfo db = DoubleBufferedProp;
                if (db != null) db.SetValue(root, true, null);
                System.Reflection.MethodInfo setStyle = SetStyleMethod;
                if (setStyle != null)
                    setStyle.Invoke(root, new object[] {
                        ControlStyles.OptimizedDoubleBuffer
                        | ControlStyles.AllPaintingInWmPaint, true });
            }
            catch { }
            // 原生 ListView 另开 LVS_EX_DOUBLEBUFFER（托管双缓冲不够）
            ListView lv = root as ListView;
            if (lv != null && lv.IsHandleCreated)
            {
                try
                {
                    SendMessage(lv.Handle, 0x1036 /*LVM_SETEXTENDEDLISTVIEWSTYLE*/,
                        (IntPtr)0x00010000, (IntPtr)0x00010000);
                }
                catch { }
            }
            foreach (Control c in root.Controls) EnableDoubleBuffer(c);
        }

        static readonly Dictionary<string, Font> FontCache =
            new Dictionary<string, Font>();
        static Font SharedFont(float size, bool bold)
        {
            string key = size.ToString("0.0") + (bold ? "b" : "");
            Font f;
            lock (FontCache)
            {
                if (!FontCache.TryGetValue(key, out f))
                {
                    f = new Font("Microsoft YaHei UI", size,
                        bold ? FontStyle.Bold : FontStyle.Regular);
                    FontCache[key] = f;
                }
            }
            return f;
        }

        Label MakeLabel(string text, int x, int y, float size, bool bold)
        {
            Label l = new Label();
            l.Text = text; l.AutoSize = true; l.Location = new Point(x, y);
            l.ForeColor = MintTheme.Ink; l.BackColor = Color.Transparent;
            l.Font = SharedFont(size, bold);
            return l;
        }
        // 所有页面按钮统一等宽等高（Windows 工具页网格按钮除外，见 BuildWinToolsPage）。
        const int BtnW = 150, BtnH = 32;
        Button MakeButton(string text, int x, int y)
        {
            Button b = new MintButton();
            b.Text = text; b.Location = new Point(x, y); b.Width = BtnW; b.Height = BtnH;
            return b;
        }

        // 可用宽度：容器宽与窗口可见内容宽取较小值，DPI/布局时序下
        // 靠右按钮组不被推出右边缘。
        int VisibleAvail(Control container)
        {
            int avail = container.ClientSize.Width;
            int visible = ClientSize.Width - (nav == null ? 0 : nav.Width);
            if (visible > 0) avail = Math.Min(avail, visible);
            if (content != null && content.ClientSize.Width > 0)
                avail = Math.Min(avail, content.ClientSize.Width);
            return avail;
        }

        // 整组靠右对齐（右边距 12）：controls 按从左到右顺序传入，
        // 最后一个最靠右，相邻间距 gap。
        void LayoutRightRow(Control container, int y, int gap, params Control[] controls)
        {
            LayoutRightRow(container, y, gap, container.ClientSize.Width, controls);
        }
        void LayoutRightRow(Control container, int y, int gap, int availWidth, params Control[] controls)
        {
            if (availWidth <= 0 || controls == null) return;
            int right = availWidth - 12;
            for (int i = controls.Length - 1; i >= 0; i--)
            {
                if (controls[i] == null || controls[i].IsDisposed) continue;
                controls[i].Location = new Point(right - controls[i].Width, y);
                right = controls[i].Left - gap;
            }
        }

        // 应用执行期间禁用导航与页面内可交互控件，防重入/切页；
        // 恢复时还原各控件原 Enabled 状态。进度条/标签不禁用。
        void SetApplying(bool busy)
        {
            if (applying == busy) return;
            applying = busy;
            if (busy)
            {
                savedEnabled.Clear();
                if (nav != null && !nav.IsDisposed)
                {
                    savedEnabled[nav] = nav.Enabled;
                    nav.Enabled = false;
                }
                SaveAndDisable(content);
                Cursor = Cursors.WaitCursor;
            }
            else
            {
                foreach (KeyValuePair<Control, bool> kv in savedEnabled)
                    if (kv.Key != null && !kv.Key.IsDisposed) kv.Key.Enabled = kv.Value;
                savedEnabled.Clear();
                Cursor = Cursors.Default;
            }
        }
        void SaveAndDisable(Control parent)
        {
            if (parent == null || parent.IsDisposed) return;
            foreach (Control c in parent.Controls)
            {
                if (c is Button || c is ListView || c is ListBox || c is TextBox
                    || c is ComboBox || c is CheckBox || c is RadioButton)
                {
                    if (!savedEnabled.ContainsKey(c)) savedEnabled[c] = c.Enabled;
                    c.Enabled = false;
                }
                SaveAndDisable(c);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        // 输入框内占位提示（.NET Framework 无 PlaceholderText，用 EM_SETCUEBANNER）。
        static void SetPlaceholder(TextBox box, string text)
        {
            EventHandler apply = delegate
            {
                try { SendMessage(box.Handle, 0x1501, (IntPtr)1, text); } catch { }
            };
            if (box.IsHandleCreated) apply(box, EventArgs.Empty);
            box.HandleCreated += apply;
        }

        List<string[]> hwRows = null;

        void BuildHomePage()
        {
            TableLayoutPanel page = new TableLayoutPanel();
            page.Dock = DockStyle.Fill;
            page.ColumnCount = 1; page.RowCount = 3;
            // 列宽必须百分比：不设时按内容自适应，内容宽于窗口会把靠右按钮推出右边缘。
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Margin = new Padding(0); page.Padding = new Padding(0);
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            content.Controls.Add(page);

            Panel head = new Panel(); head.Dock = DockStyle.Fill;
            head.Controls.Add(MakeLabel("电脑配置信息", 20, 12, 16, true));
            page.Controls.Add(head, 0, 0);

            ListView hw = new ListView();
            hw.Dock = DockStyle.Fill;
            hw.View = View.Details;
            hw.FullRowSelect = true;
            hw.GridLines = true;
            hw.Columns.Add("配置", 170);
            hw.Columns.Add("详情", 760);
            hw.Font = new Font("Microsoft YaHei UI", 10f);
            page.Controls.Add(hw, 0, 1);

            Panel foot = new Panel(); foot.Dock = DockStyle.Fill;
            // 四个按钮等宽等高（150×32），整组靠右对齐，窗口缩放保持靠右。
            Button go = MakeButton("进入系统优化", 0, 10);
            go.Click += delegate { nav.SelectedIndex = 1; };
            Button refresh = MakeButton("刷新配置", 0, 10);
            Button copy = MakeButton("复制配置信息", 0, 10);
            Button export = MakeButton("导出为文本", 0, 10);
            foot.Controls.Add(go); foot.Controls.Add(refresh);
            foot.Controls.Add(copy); foot.Controls.Add(export);
            Action layoutFoot = delegate
            {
                int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                LayoutRightRow(foot, y, 12, go, refresh, copy, export);
            };
            foot.Resize += delegate { layoutFoot(); };
            layoutFoot();
            page.Controls.Add(foot, 0, 2);

            Action<List<string[]>> populate = delegate(List<string[]> rows)
            {
                if (hw.IsDisposed) return;
                hw.BeginUpdate();
                try
                {
                    hw.Items.Clear();
                    foreach (string[] r in rows)
                    {
                        ListViewItem li = new ListViewItem(r[0]);
                        li.SubItems.Add(r[1]);
                        li.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
                        li.SubItems[1].Font = new Font("Microsoft YaHei UI", 10f);
                        hw.Items.Add(li);
                    }
                }
                finally { hw.EndUpdate(); }
            };
            // 有缓存直接显示不重采；刷新强制重采。序号防并发覆盖：
            // 只有最新一次采集能写 hwRows/界面，旧线程晚完成直接丢弃。
            Action<bool> load = delegate(bool force)
            {
                if (!force && hwRows != null) { populate(hwRows); return; }
                int seq = ++hwLoadSeq;
                if (!refresh.IsDisposed) refresh.Enabled = false;
                hw.Items.Clear();
                hw.Items.Add(new ListViewItem(new string[] { "正在读取…", "通过系统 WMI 读取本机配置，不联网" }));
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    List<string[]> rows;
                    try { rows = Hardware.Collect(Reg.Sys); }
                    catch (Exception ex)
                    {
                        rows = new List<string[]>();
                        rows.Add(new string[] { "读取失败", ex.Message });
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (seq != hwLoadSeq) return;
                            hwRows = rows;
                            if (!refresh.IsDisposed) refresh.Enabled = true;
                            populate(rows);
                        });
                    }
                    catch { }
                });
            };
            refresh.Click += delegate { load(true); };
            copy.Click += delegate
            {
                if (hwRows == null) return;
                StringBuilder sb = new StringBuilder();
                foreach (string[] r in hwRows) sb.AppendLine(r[0] + "：" + r[1]);
                try { Clipboard.SetText(sb.ToString()); MessageBox.Show("已复制到剪贴板。", "WinTune"); }
                catch { }
            };
            export.Click += delegate
            {
                if (hwRows == null) return;
                using (SaveFileDialog d = new SaveFileDialog())
                {
                    d.Filter = "文本文件 (*.txt)|*.txt";
                    d.FileName = "电脑配置信息.txt";
                    d.InitialDirectory = AppPaths.BaseDir;
                    if (d.ShowDialog() != DialogResult.OK) return;
                    StringBuilder sb = new StringBuilder();
                    foreach (string[] r in hwRows) sb.AppendLine(r[0] + "：" + r[1]);
                    File.WriteAllText(d.FileName, sb.ToString(), Encoding.UTF8);
                    MessageBox.Show("已导出。", "WinTune");
                }
            };
            load(false);
        }

        void BuildPlaceholderPage(string module)
        {
            content.Controls.Add(MakeLabel(module, 24, 20, 16, true));
            content.Controls.Add(MakeLabel("该模块在下一阶段实现。框架（备份、日志、对比、回滚、配置）已就绪，", 24, 64, 10.5f, false));
            content.Controls.Add(MakeLabel("注册表模块先行验证单项/批量/还原闭环，确认无误后逐个补齐其余模块。", 24, 92, 10.5f, false));
        }

        bool ShowInapplicableFlag = true;

        void BuildBackupPage()
        {
            Panel page = new Panel();
            page.Dock = DockStyle.Fill;
            content.Controls.Add(page);
            page.Controls.Add(MakeLabel("备份与还原", 24, 20, 16, true));
            ListBox lb = new ListBox();
            lb.Location = new Point(24, 60); lb.Width = 760; lb.Height = 420;
            lb.Font = new Font("Microsoft YaHei UI", 10f);
            List<string> files = new List<string>();
            try
            {
                foreach (string dir in Directory.GetDirectories(AppPaths.BackupDir))
                {
                    string f = Path.Combine(dir, "backup.txt");
                    if (File.Exists(f)) files.Add(f);
                }
            }
            catch (Exception ex) { Logger.Log("读取备份目录失败: " + ex.Message); }
            files.Sort(); files.Reverse();
            foreach (string f in files)
            {
                string name = Path.GetFileName(Path.GetDirectoryName(f));
                try { lb.Items.Add(name + "   (" + Backup.Load(f).Count + " 条记录)"); }
                catch (Exception ex)
                {
                    Logger.Log("读取备份失败 " + f + ": " + ex.Message);
                    lb.Items.Add(name + "   (读取失败：" + ex.Message + ")");
                }
            }
            if (files.Count == 0) lb.Items.Add("（暂无备份，应用任意优化后自动生成）");
            page.Controls.Add(lb);

            Button restore = MakeButton("还原所选备份", 0, 496);
            restore.Click += delegate
            {
                if (lb.SelectedIndex < 0 || lb.SelectedIndex >= files.Count) { MessageBox.Show("先选择一个备份。", "WinTune"); return; }
                if (MessageBox.Show("确定按该备份还原全部记录？", "确认", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                try
                {
                    int fail = Backup.Restore(Backup.Load(files[lb.SelectedIndex]));
                    Logger.Log("按备份还原 " + files[lb.SelectedIndex] + " 失败 " + fail + " 条记录");
                    MessageBox.Show(fail == 0 ? "还原完成。"
                        : "还原未全部成功，失败 " + fail + " 条记录，详见日志。", "WinTune");
                }
                catch (Exception ex)
                {
                    Logger.Log("按备份还原失败 " + files[lb.SelectedIndex] + ": " + ex.Message);
                    MessageBox.Show("还原失败：" + ex.Message, "WinTune",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            page.Controls.Add(restore);
            Button open = MakeButton("打开备份目录", 0, 496);
            open.Click += delegate
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.BackupDir);
                    Process.Start("explorer.exe", AppPaths.BackupDir);
                }
                catch (Exception ex)
                {
                    Logger.Log("打开备份目录失败: " + ex.Message);
                    MessageBox.Show("打开备份目录失败：" + ex.Message + "\n目录：" + AppPaths.BackupDir,
                        "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            page.Controls.Add(open);
            Action layoutPage = delegate
            {
                lb.Width = Math.Max(200, page.ClientSize.Width - 48);
                lb.Height = Math.Max(120, page.ClientSize.Height - 124);
                LayoutRightRow(page, Math.Max(0, page.ClientSize.Height - 52), 12, restore, open);
            };
            page.Resize += delegate { layoutPage(); };
            layoutPage();
        }

        void BuildItemPage(string module)
        {
            TableLayoutPanel page = new TableLayoutPanel();
            page.Dock = DockStyle.Fill;
            page.ColumnCount = 1; page.RowCount = 3;
            // 列宽必须百分比：不设时按内容自适应，内容宽于窗口会把靠右按钮推出右边缘。
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Margin = new Padding(0); page.Padding = new Padding(0);
            // 磁盘优化页顶栏放磁盘信息表 + 入口按钮，需要更高。
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, module == "磁盘优化" ? 208 : (84)));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
            content.Controls.Add(page);
            Panel bar = new Panel();
            bar.Dock = DockStyle.Fill;
            searchBox = null;
            // 搜索与保存/导入只在系统优化页显示，输入后搜索整个项目的优化项；
            // 搜索框排在保存/导入按钮前面，按钮靠右，三者同高 32 并在顶栏上下居中
            // （见下方 layoutToolbar）。「搜索」二字作占位提示放框内，不再用框外标签。
            MintSearchPanel searchWrap = null;
            if (module == "系统优化")
            {
                searchBox = new TextBox();
                searchWrap = new MintSearchPanel();
                searchWrap.Location = new Point(12, 26);
                searchWrap.Width = 320; searchWrap.Height = 32;
                searchWrap.Cursor = Cursors.IBeam;
                searchBox.BorderStyle = BorderStyle.None;
                searchBox.BackColor = MintTheme.Salt;
                SetPlaceholder(searchBox, "搜索");
                System.Windows.Forms.Timer searchTimer = new System.Windows.Forms.Timer();
                searchTimer.Interval = 250;
                TextBox boxAtStart = searchBox;
                searchTimer.Tick += delegate { searchTimer.Stop(); if (searchBox == boxAtStart && !boxAtStart.IsDisposed) RebuildList(); };
                searchBox.TextChanged += delegate { searchTimer.Stop(); searchTimer.Start(); };
                searchWrap.Controls.Add(searchBox);
                searchWrap.Click += delegate { searchBox.Focus(); };
                Action layoutSearch = delegate
                {
                    searchBox.Location = new Point(6,
                        Math.Max(0, (searchWrap.ClientSize.Height - searchBox.PreferredHeight) / 2));
                    searchBox.Width = Math.Max(40, searchWrap.ClientSize.Width - 12);
                };
                searchWrap.Resize += delegate { layoutSearch(); };
                layoutSearch();
                bar.Controls.Add(searchWrap);
            }

            if (module == "共享修复")
            {
                // 顺序：对方输入框最前，然后一键诊断、测试共享连接，一键修复最后。
                // 对方框与按钮等高 32、圆角同搜索框，上下居中对齐（同 y=44）；
                // 「对方」二字作占位提示放框内，不再用框外标签。宽 150 与按钮一致。
                MintSearchPanel targetWrap = new MintSearchPanel();
                targetWrap.Location = new Point(12, 44);
                targetWrap.Width = BtnW; targetWrap.Height = BtnH;
                targetWrap.Cursor = Cursors.IBeam;
                TextBox target = new TextBox();
                target.BorderStyle = BorderStyle.None;
                target.BackColor = MintTheme.Salt;
                target.Text = "";
                SetPlaceholder(target, "对方");
                targetWrap.Controls.Add(target);
                targetWrap.Click += delegate { target.Focus(); };
                Action layoutTarget = delegate
                {
                    target.Location = new Point(6,
                        Math.Max(0, (targetWrap.ClientSize.Height - target.PreferredHeight) / 2));
                    target.Width = Math.Max(40, targetWrap.ClientSize.Width - 12);
                };
                targetWrap.Resize += delegate { layoutTarget(); };
                layoutTarget();
                bar.Controls.Add(targetWrap);
                Button diag = MakeButton("一键诊断", 174, 44);
                diag.Click += delegate { ShowLanDiagnose(); };
                bar.Controls.Add(diag);
                Button test = MakeButton("测试共享连接", 336, 44);
                test.Click += delegate
                {
                    string host = target.Text.Trim();
                    if (host.Length == 0) { MessageBox.Show("先输入对方 IP 或主机名。", "WinTune"); return; }
                    ShowTextDialogAsync("共享连接测试", delegate { return LanDiagnose.TestTarget(host); });
                };
                bar.Controls.Add(test);
                Button fix = MakeButton("一键修复（预勾选安全项）", 498, 44);
                fix.BackColor = Color.FromArgb(0, 120, 110); fix.ForeColor = Color.White;
                fix.Click += delegate { ApplyPreset("lanfix"); };
                bar.Controls.Add(fix);
                // 整排靠右对齐（右边距 12，间距 12）：对方框最前，然后一键诊断、
                // 测试共享连接、一键修复。布局宽度取顶栏宽与窗口可见内容宽的
                // 较小值，窗口缩放/DPI 下整组不被推出右边缘。
                Action layoutLanBar = delegate
                {
                    LayoutRightRow(bar, 44, 12, VisibleAvail(bar), targetWrap, diag, test, fix);
                };
                bar.Resize += delegate { layoutLanBar(); };
                page.Resize += delegate { layoutLanBar(); };
                layoutLanBar();
            }
            if (module == "隐私控制")
            {
                string[,] jumps = new string[,] {
                    { "隐私设置", "ms-settings:privacy" }, { "摄像头", "ms-settings:privacy-webcam" },
                    { "麦克风", "ms-settings:privacy-microphone" }, { "位置", "ms-settings:privacy-location" },
                    { "通知", "ms-settings:notifications" }, { "后台应用", "ms-settings:privacy-backgroundapps" } };
                List<Button> jumpBtns = new List<Button>();
                for (int ji = 0; ji < jumps.GetLength(0); ji++)
                {
                    string uri = jumps[ji, 1];
                    Button jb = MakeButton("打开" + jumps[ji, 0], 0, 44);
                    jb.Click += delegate { try { System.Diagnostics.Process.Start(uri); } catch { } };
                    bar.Controls.Add(jb);
                    jumpBtns.Add(jb);
                }
                Label tip = MakeLabel("无法用受支持接口控制的项请在系统设置里改（Win10/Win11 页面略有差异）；下方勾选=优化，点应用才执行。", 12, 76, 8.5f, false);
                tip.AutoSize = false; tip.Height = 16;
                bar.Controls.Add(tip);
                Action layoutPrivacy = delegate
                {
                    int avail = VisibleAvail(bar);
                    LayoutRightRow(bar, 44, 12, avail, jumpBtns.ToArray());
                    tip.Width = Math.Max(200, avail - 24);
                };
                bar.Resize += delegate { layoutPrivacy(); };
                page.Resize += delegate { layoutPrivacy(); };
                layoutPrivacy();
            }
            if (module == "网络优化")
            {
                Button status = MakeButton("查看网络状态", 0, 44);
                status.Click += delegate { ShowTextDialogAsync("网络状态", delegate { return NetStatus.Collect(); }); };
                bar.Controls.Add(status);
                Button flushDns = MakeButton("清理DNS缓存", 0, 44);
                flushDns.Click += delegate
                {
                    ShowTextDialogAsync("清理DNS缓存", delegate
                    {
                        string output;
                        int code = Runner.Run("ipconfig.exe /flushdns", out output, 60);
                        Logger.Log("清理DNS缓存 退出码 " + code + " " + output);
                        return code == 0
                            ? "✓ DNS 缓存已清理。\n" + output
                            : "✗ 清理失败（退出码 " + code + "）\n" + output;
                    });
                };
                bar.Controls.Add(flushDns);
                string[,] presets = new string[,] {
                    { "默认预设", "netdefault" }, { "普通宽带", "broadband" },
                    { "游戏低延迟", "gaming" }, { "下载优化", "download" } };
                List<Button> presetBtns = new List<Button>();
                presetBtns.Add(status);
                presetBtns.Add(flushDns);
                for (int pi = 0; pi < presets.GetLength(0); pi++)
                {
                    string key = presets[pi, 1];
                    Button pb = MakeButton(presets[pi, 0], 0, 44);
                    pb.Click += delegate { ApplyPreset(key); };
                    bar.Controls.Add(pb);
                    presetBtns.Add(pb);
                }
                Label tip = MakeLabel("预设只勾选、点应用才执行；保存/导入配置在系统优化页。改 TCP 前先看网络状态里的当前值。内网/外网诊断与测速在「网速测试」页。", 12, 76, 8.5f, false);
                tip.AutoSize = false; tip.Height = 16;
                bar.Controls.Add(tip);
                Action layoutNet = delegate
                {
                    int avail = VisibleAvail(bar);
                    LayoutRightRow(bar, 44, 12, avail, presetBtns.ToArray());
                    tip.Width = Math.Max(200, avail - 24);
                };
                bar.Resize += delegate { layoutNet(); };
                page.Resize += delegate { layoutNet(); };
                layoutNet();
            }
            if (module == "清理组织管理")
            {
                Button detect = MakeButton("检测残留策略", 0, 44);
                detect.Click += delegate
                {
                    ShowTextDialogAsync("残留策略检测", delegate
                    {
                        string text = OrgPolicy.Scan();
                        Logger.Log("残留策略检测完成");
                        return text;
                    });
                };
                bar.Controls.Add(detect);
                Label tip = MakeLabel("先检测看还剩哪些策略键；全部勾选点应用清理，完成后注销/重启再检测复查。域/MDM 管理的机器策略会被重新下发。", 12, 50, 8.5f, false);
                tip.AutoSize = false; tip.Height = 28;
                bar.Controls.Add(tip);
                Action layoutOrg = delegate
                {
                    LayoutRightRow(bar, 44, 12, VisibleAvail(bar), detect);
                    tip.Width = Math.Max(200, detect.Left - 24);
                };
                bar.Resize += delegate { layoutOrg(); };
                page.Resize += delegate { layoutOrg(); };
                layoutOrg();
            }
            if (module == "磁盘优化") BuildDiskBar(bar);
            // 保存/导入只在系统优化页显示，其它页不显示。
            if (module == "系统优化")
            {
                Button saveCfg = MakeButton("保存配置", 0, 26);
                saveCfg.Click += delegate { SaveProfile(); };
                Button loadCfg = MakeButton("导入配置", 0, 26);
                loadCfg.Click += delegate { LoadProfile(); };
                bar.Controls.Add(saveCfg); bar.Controls.Add(loadCfg);
                // 保存/导入靠右；搜索框在保存按钮前面填满剩余宽度；
                // 三者同高 32，在顶栏上下居中对齐。
                Action layoutToolbar = delegate
                {
                    int y = Math.Max(0, (bar.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(bar, y, 12, saveCfg, loadCfg);
                    searchWrap.Location = new Point(12, y);
                    searchWrap.Width = Math.Max(180, saveCfg.Left - 12 - searchWrap.Left);
                };
                bar.Resize += delegate { layoutToolbar(); };
                layoutToolbar();
            }
            page.Controls.Add(bar, 0, 0);

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Fill;
            detailLabel = MakeLabel("勾选后点「应用」只优化勾选项；未勾选不还原。恢复默认：勾选后点「还原」。", 12, 6, 9.5f, false);
            detailLabel.AutoSize = false; detailLabel.Width = 600; detailLabel.Height = 40;
            bottom.Controls.Add(detailLabel);
            countLabel = MakeLabel("", 12, 50, 9.5f, true);
            bottom.Controls.Add(countLabel);
            progress = new MintProgressBar();
            progress.Location = new Point(12, 76); progress.Width = 300; progress.Height = 18;
            bottom.Controls.Add(progress);
            Button checkAll = MakeButton("全选", 0, 68);
            checkAll.Click += delegate { CheckAllVisible(true); };
            Button uncheckAll = MakeButton("取消", 0, 68);
            uncheckAll.Click += delegate { CheckAllVisible(false); };
            Button recommend = MakeButton("推荐", 0, 68);
            recommend.Click += delegate { CheckRecommended(); };
            Button restoreChecked = MakeButton("还原", 0, 68);
            restoreChecked.Click += delegate { RestoreChecked(); };
            Button applyPending = MakeButton("应用", 0, 68);
            applyPending.BackColor = Color.FromArgb(0, 120, 110); applyPending.ForeColor = Color.White;
            applyPending.Click += delegate { ApplyPending(); };
            bottom.Controls.Add(checkAll); bottom.Controls.Add(uncheckAll);
            bottom.Controls.Add(recommend); bottom.Controls.Add(restoreChecked);
            bottom.Controls.Add(applyPending);
            // 底部五按钮缩短为 110×32（仍等大、整组靠右对齐，右边距 12），
            // 省出的宽度全给进度条：进度条从左边距 12 填到按钮组左侧。
            // 布局宽度取底栏宽与窗口可见内容宽（窗体客户区 - 左侧导航）
            // 的较小值：底栏实际宽于可见区时（DPI 缩放/布局时序），靠右
            // 按钮也不会被推出右边缘截断。
            // 默认窗口 1180：可见内容约 986，按钮组 598，进度条约 352；
            // 最小窗口 1020：可见内容约 826，五按钮完整，进度条约 192。
            foreach (Button b in new Button[] { checkAll, uncheckAll, recommend, restoreChecked, applyPending })
                b.Width = 110;
            Action layoutBottom = delegate
            {
                int avail = VisibleAvail(bottom);
                LayoutRightRow(bottom, 68, 12, avail, checkAll, uncheckAll, recommend, restoreChecked, applyPending);
                progress.Width = Math.Max(80, checkAll.Left - 24);
                detailLabel.Width = Math.Max(200, avail - 24);
            };
            bottom.Resize += delegate { layoutBottom(); };
            page.Resize += delegate { layoutBottom(); };
            layoutBottom();
            page.Controls.Add(bottom, 0, 2);

            list = new MintGroupListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.CheckBoxes = true;
            list.FullRowSelect = true;
            list.GridLines = true;
            list.Columns.Add("项目", 380);
            list.Columns.Add("状态", 90);
            list.Columns.Add("说明", 560);
            list.ShowGroups = true;
            // 组标题行不是项目：万一触发勾选也直接取消；点组标题走整组切换
            list.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                if (list.Items[e.Index].Tag as TuneItem == null)
                    e.NewValue = e.CurrentValue;
            };
            ((MintGroupListView)list).GroupAreaClicked += ToggleGroupAt;
            list.ItemChecked += delegate(object sender, ItemCheckedEventArgs e)
            {
                if (rebuilding) return;
                TuneItem t = e.Item.Tag as TuneItem;
                if (t == null) return;
                string reason;
                if (!Reg.Applicable(t, out reason))
                {
                    rebuilding = true; e.Item.Checked = false; rebuilding = false;
                    return;
                }
                if (e.Item.Checked) bulkClearedIds.Remove(t.Id);
                else bulkClearedIds.Add(t.Id);
                // 应用只执行勾选项：取消勾选只清待应用，绝不排队还原
                // 未勾选项（还原走「还原」按钮，作用于勾选项）。
                if (!e.Item.Checked || IsNoOpCheck(t, true))
                    pendingChecks.Remove(t.Id);
                else pendingChecks[t.Id] = true;
                UpdatePendingLabel();
            };
            list.SelectedIndexChanged += delegate
            {
                if (list.SelectedItems.Count > 0)
                {
                    TuneItem t = list.SelectedItems[0].Tag as TuneItem;
                    if (t != null) detailLabel.Text = t.Name + "：" + t.Description;
                }
            };
            list.DoubleClick += delegate
            {
                if (list.SelectedItems.Count > 0)
                {
                    TuneItem t = list.SelectedItems[0].Tag as TuneItem;
                    if (t != null) ShowDetail(t);
                }
            };
            page.Controls.Add(list, 0, 1);
            RebuildList();
        }

        static string DisplayState(string state)
        {
            if (state == "已优化") return "已优化";
            if (state == "默认") return "未优化";
            if (state == "可执行") return "勾选执行（一次性）";
            return state;
        }

        static string CleanCategory(TuneItem t)
        {
            string c = t.Category;
            if (t.Module == "共享修复" && c.IndexOf("服务") >= 0) return "共享服务";
            switch (c)
            {
                case "任务栏/开始/搜索": return "任务栏与开始菜单";
                case "桌面/窗口/外观": return "桌面与窗口";
                case "鼠标/键盘/输入": return "鼠标与键盘";
                case "锁屏/登录/通知": return "锁屏与通知";
                case "响应/游戏/电源": return "游戏与电源";
                case "文件系统/应用默认": return "文件与应用";
                case "性能相关": return "性能";
                case "遥测诊断": return "遥测";
                case "游戏相关": return "游戏";
                case "定位相关": case "媒体相关": case "远程相关": case "加密相关": return "其他服务";
                case "打印相关": return "打印";
                case "更新相关": return "更新";
                case "延迟优化": return "延迟";
                case "带宽优化": return "带宽";
                case "DNS 优化": return "DNS";
                case "安全相关": case "协议相关": case "共享相关": return "安全与协议";
                case "广告跟踪": return "广告";
                case "位置传感器": return "位置";
                case "输入数据": case "语音": return "输入与语音";
                case "剪贴板": case "搜索": case "通知": return "搜索与通知";
                case "摄像头麦克风": return "摄像头与麦克风";
                case "账户控制": return "账户";
                case "防火墙": case "远程访问": case "移动介质": case "共享安全": return "网络与远程";
                case "凭据保护": case "登录安全": return "登录与凭据";
                case "系统缓存": return "系统";
                case "浏览器缓存": return "浏览器";
                case "系统文件": case "磁盘": case "策略": case "电源": case "桌面": return "系统修复";
                case "网络": return "网络修复";
                case "更新": case "应用": case "时间": case "打印": case "声音": return "服务修复";
                case "常见错误修复": return "常见错误";
                default: return c;
            }
        }

        // 系统优化页输入关键词时搜索整个项目（所有模块），清空后回到本模块列表。
        bool GlobalSearchActive()
        {
            return currentModule == "系统优化" && searchBox != null && !searchBox.IsDisposed
                && searchBox.Text.Trim().Length > 0;
        }

        static bool SearchMatches(TuneItem t, string kw)
        {
            return t.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || t.Description.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || t.Module.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || t.Category.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || t.Id.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void RebuildList()
        {
            if (list == null || list.IsDisposed) return;
            int seq = ++stateSeq;
            List<TuneItem> slow = new List<TuneItem>();
            HashSet<string> slowIds = new HashSet<string>();
            rebuilding = true;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Groups.Clear();
                string kw = (searchBox == null || searchBox.IsDisposed) ? "" : searchBox.Text.Trim();
                bool globalSearch = GlobalSearchActive();
                foreach (TuneItem t in allItems)
                {
                    if (!globalSearch && t.Module != currentModule) continue;
                    string reason;
                    bool applicable = Reg.Applicable(t, out reason);
                    if (!applicable && !ShowInapplicableFlag) continue;
                    if (kw.Length > 0 && !SearchMatches(t, kw)) continue;
                    // 慢探测项不阻塞建表：先显示上次状态（没有则「检测中…」），
                    // 后台并行探完逐项刷新；注册表项同步读、立即显示。
                    bool isSlow = applicable && CmdState.IsSlow(t);
                    string state;
                    if (!applicable) state = "不适用";
                    else if (isSlow)
                    {
                        lock (knownStates)
                            if (!knownStates.TryGetValue(t.Id, out state)) state = null;
                        if (slowIds.Add(t.Id)) slow.Add(t);
                    }
                    else
                    {
                        state = Reg.State(t);
                        lock (knownStates) knownStates[t.Id] = state;
                    }
                    ListViewItem li = new ListViewItem(t.Name);
                    li.SubItems.Add(!applicable ? "不适用（" + reason + "）"
                        : (state == null ? "检测中…" : DisplayState(state)));
                    li.SubItems.Add(t.Entries.Count == 0 && t.StateProbe == null
                        && t.Description.IndexOf("一次性") < 0
                        ? t.Description + "（一次性动作）" : t.Description);
                    string catName = globalSearch ? t.Module + " / " + CleanCategory(t) : CleanCategory(t);
                    ListViewGroup grp = null;
                    foreach (ListViewGroup g in list.Groups) if (g.Header == catName) { grp = g; break; }
                    if (grp == null) { grp = new ListViewGroup(catName); list.Groups.Add(grp); }
                    li.Group = grp;
                    li.Tag = t;
                    if (!applicable) li.ForeColor = MintTheme.Muted;
                    else if (state == "已优化") li.SubItems[1].ForeColor = MintTheme.Teal700;
                    else if (state == null) li.SubItems[1].ForeColor = MintTheme.Muted;
                    if (t.Risk == RiskLevel.Caution) li.ForeColor = MintTheme.Danger;
                    list.Items.Add(li);
                    bool pendingVal;
                    li.Checked = pendingChecks.TryGetValue(t.Id, out pendingVal) ? pendingVal
                        : (bulkClearedIds.Contains(t.Id) ? false
                            : (state == "已优化" || appliedCommandIds.Contains(t.Id)));
                }
                // 计数需要本模块全部慢项状态（含被搜索/不适用过滤掉的），
                // 一并后台探；全局搜索时计数行只报显示数，不必多探。
                if (!globalSearch)
                    foreach (TuneItem t in allItems)
                        if (t.Module == currentModule && CmdState.IsSlow(t)
                            && slowIds.Add(t.Id))
                            slow.Add(t);
            }
            finally
            {
                if (list != null && !list.IsDisposed) list.EndUpdate();
                rebuilding = false;
            }
            statePending = slow.Count;
            UpdateCount();
            QueueStateRefresh(seq, slow);
        }

        // 后台并行探测慢项（同源探测在 CmdState 缓存层去重，如共享页
        // 9 个服务项共用一次 SCM 枚举、两组防火墙共用一趟规则枚举），
        // 探完一项刷新一行，不等最慢的那个。
        void QueueStateRefresh(int seq, List<TuneItem> slow)
        {
            if (slow.Count == 0) return;
            foreach (TuneItem item in slow)
            {
                TuneItem t = item;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string state;
                    ProbeSemaphore.WaitOne();
                    try { state = Reg.State(t); }
                    catch { state = "未知"; }
                    finally { ProbeSemaphore.Release(); }
                    // 代次已过期（切页/应用后清缓存）不写回旧状态，
                    // 否则下次重建显示错误勾选/已优化数。
                    if (seq == stateSeq)
                        lock (knownStates) knownStates[t.Id] = state;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (seq != stateSeq) return;
                            if (statePending > 0) statePending--;
                            if (list != null && !list.IsDisposed)
                            {
                                foreach (ListViewItem li in list.Items)
                                {
                                    TuneItem lt = li.Tag as TuneItem;
                                    if (lt == null || lt.Id != t.Id) continue;
                                    li.SubItems[1].Text = DisplayState(state);
                                    li.SubItems[1].ForeColor = state == "已优化"
                                        ? MintTheme.Teal700 : MintTheme.Ink;
                                    // 用户已手动勾选/取消的项不被探测结果覆盖
                                    if (!pendingChecks.ContainsKey(t.Id)
                                        && !bulkClearedIds.Contains(t.Id))
                                    {
                                        rebuilding = true;
                                        try
                                        {
                                            li.Checked = state == "已优化"
                                                || appliedCommandIds.Contains(t.Id);
                                        }
                                        finally { rebuilding = false; }
                                    }
                                    break;
                                }
                            }
                            UpdateCount();
                        });
                    }
                    catch { }
                });
            }
        }

        // 并行算一批项的状态（预设/保存/导入配置用），算完回 UI 线程
        // 执行 done。慢探测并行+缓存去重，总耗时约等于最慢一项，
        // 不再逐项串行起 netsh/WMI/PowerShell。
        void ComputeStatesAsync(List<TuneItem> items,
            Action<Dictionary<string, string>> done)
        {
            int seq = stateSeq;
            Dictionary<string, string> states = new Dictionary<string, string>();
            if (items.Count == 0) { done(states); return; }
            int[] remaining = new int[] { items.Count };
            foreach (TuneItem item in items)
            {
                TuneItem t = item;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string state;
                    ProbeSemaphore.WaitOne();
                    try { state = Reg.State(t); }
                    catch { state = "未知"; }
                    finally { ProbeSemaphore.Release(); }
                    lock (states) states[t.Id] = state;
                    if (seq == stateSeq)
                        lock (knownStates) knownStates[t.Id] = state;
                    if (System.Threading.Interlocked.Decrement(ref remaining[0]) == 0)
                    {
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate { done(states); });
                        }
                        catch { }
                    }
                });
            }
        }

        void UpdateCount()
        {
            if (countLabel == null || countLabel.IsDisposed) return;
            int moduleTotal = 0, enabled = 0;
            foreach (TuneItem t in allItems)
            {
                string reason;
                if (t.Module == currentModule && Reg.Applicable(t, out reason)
                    && (t.Entries.Count > 0 || !string.IsNullOrEmpty(t.StateProbe)))
                {
                    moduleTotal++;
                    // 只读已知状态，不在计数时同步触发慢探测（旧实现
                    // RebuildList 后 UpdateCount 把全部项再探一遍）。
                    string st;
                    bool hasSt;
                    lock (knownStates) hasSt = knownStates.TryGetValue(t.Id, out st);
                    if (hasSt)
                    { if (st == "已优化") enabled++; }
                    else if (!CmdState.IsSlow(t))
                    {
                        st = Reg.State(t);
                        lock (knownStates) knownStates[t.Id] = st;
                        if (st == "已优化") enabled++;
                    }
                }
            }
            int shown = (list == null || list.IsDisposed) ? 0 : list.Items.Count;
            countLabel.Text = GlobalSearchActive()
                ? "全项目搜索「" + searchBox.Text.Trim() + "」显示 " + shown + " 项"
                : "本模块已优化 " + enabled + " / " + moduleTotal + " 项（列表显示 " + shown + " 项）"
                    + (statePending > 0 ? "，状态检测中…" : "");
        }

        // 该勾选状态与当前优化状态一致、点应用不会执行任何动作。
        // 慢探测项状态未知时返回 false（保守保留 pending）。
        bool IsNoOpCheck(TuneItem t, bool check)
        {
            if (t.Entries.Count == 0 && t.StateProbe == null)
            {
                // 一次性动作：勾选=执行；取消勾选仅当本次已执行且
                // 有恢复命令时才是变更。
                if (check) return false;
                return !(t.CommandRestore != null && appliedCommandIds.Contains(t.Id));
            }
            string state;
            if (!TryKnownState(t, out state)) return false;
            if (check) return state == "已优化";
            // 未优化（默认）取消勾选无事可做；已优化/自定义（部分
            // 生效、值被改过）取消勾选都要还原，不能当无变更吞掉。
            if (state == "默认") return true;
            // 状态型命令项无 distinct 恢复命令时取消勾选不执行。
            if (t.Entries.Count == 0)
                return t.CommandRestore == null
                    || string.Equals(t.Command, t.CommandRestore,
                        StringComparison.OrdinalIgnoreCase);
            return false;
        }

        bool TryKnownState(TuneItem t, out string state)
        {
            lock (knownStates)
            {
                if (knownStates.TryGetValue(t.Id, out state)) return true;
            }
            if (CmdState.IsSlow(t)) { state = null; return false; }
            state = Reg.State(t);
            lock (knownStates) knownStates[t.Id] = state;
            return true;
        }

        // 待应用数只算当前窗口（本模块，或全局搜索命中）里真正会
        // 执行的变更：其它页面残留的 pending、无变更勾选、不适用项
        // 都不计数（残留 pending 切回该页仍保留，不丢失）。
        int PendingCountForCurrentWindow()
        {
            int n = 0;
            foreach (KeyValuePair<string, bool> kv in pendingChecks)
            {
                TuneItem t;
                if (!byId.TryGetValue(kv.Key, out t)) continue;
                if (t.Module != currentModule
                    && !(GlobalSearchActive() && SearchMatches(t, searchBox.Text.Trim())))
                    continue;
                if (!kv.Value) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                if (IsNoOpCheck(t, true)) continue;
                n++;
            }
            return n;
        }

        // 当前窗口实际勾选项数：列表里勾着的就算，包括已优化项
        // （勾选数显示勾选数，不只算待变更项）。
        int CheckedCountForCurrentWindow()
        {
            if (list == null || list.IsDisposed) return 0;
            int n = 0;
            foreach (ListViewItem li in list.Items)
                if (li.Checked && li.Tag as TuneItem != null) n++;
            return n;
        }

        void UpdatePendingLabel()
        {
            if (detailLabel == null || detailLabel.IsDisposed) return;
            int n = CheckedCountForCurrentWindow();
            int pending = PendingCountForCurrentWindow();
            detailLabel.Text = n == 0 && pending == 0
                ? "当前窗口未勾选任何项。"
                : "已勾选 " + n + " 项，待应用 " + pending + " 项，点「应用」生效。";
        }

        void ApplyPreset(string key)
        {
            if (key == "netdefault")
            {
                int dn = 0;
                foreach (TuneItem t in allItems)
                {
                    string reason;
                    if (t.Module == currentModule && Reg.Applicable(t, out reason))
                    { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; dn++; }
                }
                RebuildList();
                if (detailLabel != null)
                    detailLabel.Text = "默认预设：已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未执行）。点「还原」恢复默认，点「应用」只优化勾选项。";
                return;
            }
            List<TuneItem> candidates = new List<TuneItem>();
            foreach (TuneItem t in allItems)
            {
                if (t.Module != currentModule) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                if (t.Presets != null && ("," + t.Presets + ",").IndexOf("," + key + ",") >= 0)
                    candidates.Add(t);
            }
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "正在检测当前状态…";
            string moduleAtStart = currentModule;
            // 预设只勾选：清掉本模块残留的未勾选待还原，绝不取消其它已优化
            List<string> stale = new List<string>();
            foreach (KeyValuePair<string, bool> kv in pendingChecks)
            {
                TuneItem pt;
                if (!kv.Value && byId.TryGetValue(kv.Key, out pt)
                    && pt.Module == currentModule) stale.Add(kv.Key);
            }
            foreach (string k in stale) pendingChecks.Remove(k);
            ComputeStatesAsync(candidates, delegate(Dictionary<string, string> states)
            {
                if (currentModule != moduleAtStart || applying) return;
                List<TuneItem> items = new List<TuneItem>();
                foreach (TuneItem t in candidates)
                {
                    string st;
                    if (!states.TryGetValue(t.Id, out st) || st != "已优化")
                        items.Add(t);
                }
                if (items.Count == 0) { MessageBox.Show("预设项目都已开启。", "WinTune"); return; }
                foreach (TuneItem t in items)
                { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; }
                RebuildList();
                if (detailLabel != null)
                    detailLabel.Text = "已勾选一键修复，当前窗口已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「应用」生效。";
            });
        }

        // 点分类组标题行：勾选该组全部项目，再点取消该组全部勾选。
        // 组标题区位于该组首项上方、上一组末项下方；空白区点击不处理。
        void ToggleGroupAt(Point pt)
        {
            if (list == null || list.IsDisposed) return;
            ListViewGroup target = null;
            int prevBottom = 0;
            foreach (ListViewGroup g in list.Groups)
            {
                int firstTop = int.MaxValue, lastBottom = 0;
                foreach (ListViewItem li in g.Items)
                {
                    if (li.Bounds.Top < firstTop) firstTop = li.Bounds.Top;
                    if (li.Bounds.Bottom > lastBottom) lastBottom = li.Bounds.Bottom;
                }
                if (firstTop == int.MaxValue) continue;
                if (pt.Y >= prevBottom && pt.Y < firstTop) { target = g; break; }
                if (lastBottom > prevBottom) prevBottom = lastBottom;
            }
            if (target == null) return;
            // 该组可勾选项是否已全勾选：全勾选则整组取消，否则整组勾选
            bool allChecked = true;
            int applicable = 0;
            foreach (ListViewItem li in target.Items)
            {
                TuneItem t = li.Tag as TuneItem;
                if (t == null) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                applicable++;
                if (!li.Checked) allChecked = false;
            }
            if (applicable == 0) return;
            bool check = !allChecked;
            rebuilding = true;
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem li in target.Items)
                {
                    TuneItem t = li.Tag as TuneItem;
                    if (t == null) continue;
                    string reason;
                    if (!Reg.Applicable(t, out reason)) continue;
                    li.Checked = check;
                    if (check)
                    { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; }
                    else
                    { pendingChecks.Remove(t.Id); bulkClearedIds.Add(t.Id); }
                }
            }
            finally { list.EndUpdate(); rebuilding = false; }
            if (detailLabel != null)
                detailLabel.Text = check
                    ? "已勾选「" + target.Header + "」组，当前窗口已勾选 " + CheckedCountForCurrentWindow()
                        + " 项（只勾选，未优化）。确认后点「应用」生效。"
                    : "已取消勾选「" + target.Header + "」组 " + applicable
                        + " 项（只清勾选，不还原已优化项）。";
        }

        void CheckAllVisible(bool check)
        {
            if (list == null || list.IsDisposed) return;
            rebuilding = true;
            int n = 0;
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem li in list.Items)
                {
                    TuneItem t = li.Tag as TuneItem;
                    if (t == null) continue;
                    string reason;
                    if (!Reg.Applicable(t, out reason)) continue;
                    bool was = li.Checked;
                    li.Checked = check;
                    if (check)
                    { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; if (!was) n++; }
                    else
                    { pendingChecks.Remove(t.Id); bulkClearedIds.Add(t.Id); if (was) n++; }
                }
            }
            finally { list.EndUpdate(); rebuilding = false; }
            UpdateCount();
            if (detailLabel != null)
                detailLabel.Text = check
                    ? "已全选勾选当前窗口，已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「应用」生效。"
                    : "已取消当前窗口勾选 " + n + " 项（只清勾选，不还原已优化项）。当前已勾选 "
                        + CheckedCountForCurrentWindow() + " 项。";
        }

        void CheckRecommended()
        {
            if (list == null || list.IsDisposed) return;
            List<string> stale = new List<string>();
            foreach (KeyValuePair<string, bool> kv in pendingChecks)
                if (!kv.Value) stale.Add(kv.Key);
            foreach (string k in stale) pendingChecks.Remove(k);
            int n = 0;
            foreach (ListViewItem li in list.Items)
            {
                TuneItem t = li.Tag as TuneItem;
                if (t == null) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                bool rec = t.Risk == RiskLevel.Safe
                    || (t.Presets != null && ("," + t.Presets + ",").IndexOf(",conservative,") >= 0);
                if (t.Risk == RiskLevel.Caution) rec = false;
                // 不可逆项、一次性动作不算推荐优化；状态型命令项
                // （有探测）与注册表项一样可推荐
                if (t.Irreversible) rec = false;
                if (t.Entries.Count == 0 && t.StateProbe == null) rec = false;
                // only check recommended items; never uncheck others,
                // otherwise Apply would restore items the user already optimized
                if (rec)
                {
                    bool pendingVal;
                    bool wasChecked = pendingChecks.TryGetValue(t.Id, out pendingVal)
                        ? pendingVal : li.Checked;
                    bulkClearedIds.Remove(t.Id);
                    pendingChecks[t.Id] = true;
                    if (!wasChecked) n++;
                }
            }
            // 原地勾选，不全量重建重探
            rebuilding = true;
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem li in list.Items)
                {
                    TuneItem t = li.Tag as TuneItem;
                    bool pv;
                    if (t != null && pendingChecks.TryGetValue(t.Id, out pv) && pv)
                        li.Checked = true;
                }
            }
            finally { list.EndUpdate(); rebuilding = false; }
            UpdateCount();
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "已勾选当前窗口推荐优化（新增 " + n + " 项），已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「应用」生效。";
        }

        static bool NeedsConfirm(List<TuneItem> items)
        {
            foreach (TuneItem t in items)
                if (t.Risk == RiskLevel.Caution || t.Irreversible) return true;
            return false;
        }

        void AppendConfirmItems(StringBuilder pv, List<TuneItem> items)
        {
            foreach (TuneItem t in items)
            {
                string knownSt;
                string stateText = TryKnownState(t, out knownSt)
                    ? DisplayState(knownSt) : "检测中…";
                pv.AppendLine("· " + t.Name + "（" + stateText + "，" + t.RiskText
                    + "，" + t.EffectText + (t.Irreversible ? "，不可逆" : "") + "）");
                foreach (string issue in TuneService.Precheck(t))
                    pv.AppendLine("    预检：" + issue);
            }
        }

        // Precheck 报「不适用」的项硬拦截，整批不执行。
        static List<TuneItem> InapplicableItems(List<TuneItem> items)
        {
            List<TuneItem> bad = new List<TuneItem>();
            foreach (TuneItem t in items)
                foreach (string issue in TuneService.Precheck(t))
                    if (issue.StartsWith("不适用")) { bad.Add(t); break; }
            return bad;
        }

        // 「还原」：对当前窗口勾选的项强制恢复默认，不看当前检测
        // 状态——状态显示未优化但实际被别处改过（如网卡属性里取消
        // IPv6 绑定、DisabledComponents 已是默认值）时，旧逻辑按
        // 「未优化」跳过、点了没反应。注册表项写默认值（默认不存在
        // 则删值），命令项跑恢复命令；只有无恢复命令的一次性动作
        // （清理/SFC/组织清理等）跳过并说明。执行前弹确认清单，
        // 结果由 ApplyItems 汇总提示，成功项清掉 pending。
        void RestoreChecked()
        {
            if (applying) return;
            if (list == null || list.IsDisposed) return;
            List<TuneItem> items = new List<TuneItem>();
            int checkedCount = 0, skipped = 0;
            foreach (ListViewItem li in list.Items)
            {
                TuneItem t = li.Tag as TuneItem;
                if (t == null || !li.Checked) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                checkedCount++;
                bool restorable = t.Entries.Count > 0
                    || (t.CommandRestore != null
                        && !string.Equals(t.Command, t.CommandRestore,
                            StringComparison.OrdinalIgnoreCase));
                if (restorable) items.Add(t); else skipped++;
            }
            if (checkedCount == 0)
            {
                if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = "先勾选要还原的项，再点「还原」。";
                return;
            }
            if (items.Count == 0)
            {
                if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = "勾选的 " + checkedCount
                        + " 项都不可还原（一次性动作无恢复方式）。";
                return;
            }
            List<string> succeeded = new List<string>();
            bool ran = ApplyItems(items, true, true, false, succeeded);
            if (ran)
            {
                foreach (string id in succeeded) pendingChecks.Remove(id);
                if (detailLabel != null && !detailLabel.IsDisposed
                    && succeeded.Count == items.Count)
                    detailLabel.Text = "还原完成：成功 " + succeeded.Count + " 项"
                        + (skipped > 0 ? "，跳过不可还原 " + skipped + " 项" : "")
                        + "。";
                RebuildList();
            }
        }

        void ApplyPending()
        {
            if (applying) return;
            List<TuneItem> toOptimize = new List<TuneItem>();
            List<TuneItem> toRestore = new List<TuneItem>();
            List<string> doneKeys = new List<string>();
            foreach (KeyValuePair<string, bool> kv in pendingChecks)
            {
                TuneItem t;
                if (!byId.TryGetValue(kv.Key, out t)) continue;
                // normally only current window; global search results may span modules
                if (t.Module != currentModule
                    && !(GlobalSearchActive() && SearchMatches(t, searchBox.Text.Trim()))) continue;
                doneKeys.Add(kv.Key);
                if (!kv.Value) continue; // 未勾选不还原，应用只执行勾选项
                if (t.Entries.Count == 0 && t.StateProbe == null)
                {
                    if (kv.Value) toOptimize.Add(t); // 一次性动作：勾选 = 执行
                    // 开关型一次性项本次已执行过：取消勾选执行恢复命令
                    else if (t.CommandRestore != null && appliedCommandIds.Contains(t.Id))
                        toRestore.Add(t);
                    continue;
                }
                if (t.Entries.Count == 0)
                {
                    // 状态型命令项与注册表项一致：勾选且未优化才执行，
                    // 取消勾选且已优化才恢复（恢复命令与优化命令相同
                    // 或无恢复命令时取消勾选不执行，如 autotuning=normal、
                    // 组织清理不可逆）。
                    // 慢探测状态未知时不阻塞 UI 同步探：pending 本就是
                    // 用户变更，按勾选方向执行，Verify 回读兜底。
                    string probedState;
                    bool known = TryKnownState(t, out probedState);
                    if (kv.Value && (!known || probedState != "已优化")) toOptimize.Add(t);
                    if (!kv.Value && (!known || probedState != "默认") && t.CommandRestore != null
                        && !string.Equals(t.Command, t.CommandRestore,
                            StringComparison.OrdinalIgnoreCase))
                        toRestore.Add(t);
                    continue;
                }
                string curState;
                bool knownState = TryKnownState(t, out curState);
                if (kv.Value && (!knownState || curState != "已优化")) toOptimize.Add(t);
                if (!kv.Value && (!knownState || curState != "默认")) toRestore.Add(t);
            }
            if (toOptimize.Count == 0 && toRestore.Count == 0)
            {
                foreach (string k in doneKeys) pendingChecks.Remove(k);
                bulkClearedIds.Clear();
                if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = "当前窗口勾选状态与优化状态一致，无需应用。";
                RebuildList();
                return;
            }
            // 不适用硬拦截：整批不执行，pending 保留。
            List<TuneItem> all = new List<TuneItem>();
            all.AddRange(toOptimize); all.AddRange(toRestore);
            List<TuneItem> bad = InapplicableItems(all);
            if (bad.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("以下项目不适用当前系统，已整批拦截、未执行：");
                foreach (TuneItem t in bad) sb.AppendLine("· " + t.Name);
                Logger.Log("应用被不适用项拦截 " + bad.Count + " 项");
                MessageBox.Show(sb.ToString(), "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 含谨慎/不可逆项：合并预览确认一次，取消不执行、pending 保留。
            if (NeedsConfirm(all))
            {
                StringBuilder pv = new StringBuilder();
                if (toOptimize.Count > 0)
                {
                    pv.AppendLine("将优化，共 " + toOptimize.Count + " 项：");
                    AppendConfirmItems(pv, toOptimize);
                }
                if (toRestore.Count > 0)
                {
                    pv.AppendLine("将取消优化，共 " + toRestore.Count + " 项：");
                    AppendConfirmItems(pv, toRestore);
                }
                pv.AppendLine();
                pv.AppendLine("包含「谨慎」或「不可逆」项，请确认已了解其说明。");
                pv.AppendLine("应用前自动备份，失败项自动回滚。确定继续？");
                if (!ConfirmList("确认应用", pv.ToString()))
                {
                    Logger.Log("用户取消应用（谨慎/不可逆确认）");
                    return;
                }
            }
            HashSet<string> actionable = new HashSet<string>();
            foreach (TuneItem t in all) actionable.Add(t.Id);
            List<string> succeeded = new List<string>();
            bool completed = false;
            try
            {
                completed = true;
                if (toOptimize.Count > 0
                    && !ApplyItems(toOptimize, false, false, true, succeeded)) completed = false;
                if (completed && toRestore.Count > 0
                    && !ApplyItems(toRestore, true, false, true, succeeded)) completed = false;
            }
            catch (Exception ex)
            {
                completed = false;
                Logger.Log("应用异常: " + ex);
                MessageBox.Show("应用过程中发生异常，未成功项的勾选已保留，可重试。\n" + ex.Message,
                    "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            // 只清已成功项；全部执行完才连无操作项一起清。
            // 取消/拦截/异常/失败项的 pending 一律保留，不丢失。
            foreach (string id in succeeded) pendingChecks.Remove(id);
            if (completed)
            {
                foreach (string k in doneKeys)
                    if (!actionable.Contains(k)) pendingChecks.Remove(k);
                bulkClearedIds.Clear();
            }
            RebuildList();
        }


        void SaveProfile()
        {
            List<TuneItem> candidates = new List<TuneItem>();
            foreach (TuneItem t in allItems)
                if (t.Entries.Count > 0 || t.StateProbe != null) candidates.Add(t);
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "正在检测全部项目状态…";
            ComputeStatesAsync(candidates, delegate(Dictionary<string, string> states)
            {
                checkedIds.Clear();
                foreach (TuneItem t in candidates)
                {
                    string st;
                    if (states.TryGetValue(t.Id, out st) && st == "已优化")
                        checkedIds.Add(t.Id);
                }
                if (checkedIds.Count == 0) { MessageBox.Show("当前没有已开启的项目可保存。", "WinTune"); return; }
                using (SaveFileDialog d = new SaveFileDialog())
                {
                    d.Filter = "WinTune 配置 (*.json)|*.json";
                    d.InitialDirectory = AppPaths.ConfigDir;
                    d.FileName = "我的配置.json";
                    if (d.ShowDialog() != DialogResult.OK) return;
                    Profile.Save(d.FileName, Path.GetFileNameWithoutExtension(d.FileName), new List<string>(checkedIds));
                    Logger.Log("保存配置 " + d.FileName + "（" + checkedIds.Count + " 项）");
                    MessageBox.Show("配置已保存。", "WinTune");
                }
            });
        }

        void LoadProfile()
        {
            if (applying) return;
            try
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Filter = "WinTune 配置 (*.json)|*.json";
                    d.InitialDirectory = AppPaths.ConfigDir;
                    if (d.ShowDialog() != DialogResult.OK) return;
                    List<string> ids = Profile.Load(d.FileName);
                    checkedIds.Clear();
                    int skipped = 0;
                    foreach (string id in ids)
                    {
                        TuneItem t;
                        string reason;
                        if (byId.TryGetValue(id, out t) && Reg.Applicable(t, out reason)) checkedIds.Add(id);
                        else skipped++;
                    }
                    Logger.Log("导入配置 " + d.FileName + "，" + checkedIds.Count + " 项，跳过不适用 " + skipped + " 项");
                    List<TuneItem> candidates = new List<TuneItem>();
                    foreach (string id in checkedIds)
                    {
                        TuneItem t;
                        if (byId.TryGetValue(id, out t) && (t.Entries.Count > 0 || t.StateProbe != null))
                            candidates.Add(t);
                    }
                    string profileName = Path.GetFileName(d.FileName);
                    int skippedCount = skipped;
                    ComputeStatesAsync(candidates, delegate(Dictionary<string, string> states)
                    {
                        if (applying) return;
                        List<TuneItem> items = new List<TuneItem>();
                        foreach (TuneItem t in candidates)
                        {
                            string st;
                            if (!states.TryGetValue(t.Id, out st) || st != "已优化")
                                items.Add(t);
                        }
                        if (items.Count == 0) { MessageBox.Show("配置项目都已开启。", "WinTune"); return; }
                        StringBuilder pv = new StringBuilder();
                        pv.AppendLine("导入配置：" + profileName);
                        pv.AppendLine("将优化 " + items.Count + " 项（跳过不适用/未知 " + skippedCount + " 项，已开启的不重复执行）：");
                        pv.AppendLine();
                        AppendConfirmItems(pv, items);
                        if (NeedsConfirm(items))
                            pv.AppendLine("\n包含「谨慎」或「不可逆」项，请确认已了解其说明。");
                        pv.AppendLine("\n应用前自动备份，失败项自动回滚。确定导入并应用？");
                        if (!ConfirmList("导入配置预览", pv.ToString()))
                        {
                            Logger.Log("用户取消导入配置");
                            return;
                        }
                        ApplyItems(items, false, false, true, null);
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Log("导入配置失败: " + ex);
                MessageBox.Show("导入配置失败：" + ex.Message, "WinTune",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void ShowDetail(TuneItem t)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(t.Name);
            sb.AppendLine();
            sb.AppendLine("分类：" + t.Category + "　风险：" + t.RiskText + "　适用：" + t.OsText + "　生效：" + t.EffectText);
            sb.AppendLine("当前状态：" + DisplayState(Reg.State(t)));
            string probeDetail = CmdState.Detail(t);
            if (probeDetail != null) sb.AppendLine("检测当前值：" + probeDetail);
            else if (t.Entries.Count == 0)
                sb.AppendLine("一次性动作：勾选后点「应用」执行一次，无持续状态可检测。");
            sb.AppendLine();
            sb.AppendLine(t.Description);
            sb.AppendLine();
            if (t.Entries.Count > 0) sb.AppendLine("注册表明细（优化值 / 默认值）：");
            foreach (RegEntry e in t.Entries)
            {
                string cur = null;
                try { cur = Reg.Read(e); } catch { }
                sb.AppendLine(e.Hive + "\\" + e.Path);
                sb.AppendLine("  " + (e.Name.Length == 0 ? "(默认)" : e.Name) + " [" + e.Kind + "] 当前=" + (cur ?? "<无>")
                    + " 优化=" + (e.Optimized ?? "<删除>") + " 默认=" + (e.Default ?? "<无>"));
            }
            if (!string.IsNullOrEmpty(t.Command)) sb.AppendLine("执行命令：" + t.Command);
            MessageBox.Show(sb.ToString(), "项目详情", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void CreateRestorePoint()
        {
            try
            {
                ManagementClass mc = new ManagementClass(@"\\.\root\default:SystemRestore");
                ManagementBaseObject inParams = mc.GetMethodParameters("CreateRestorePoint");
                inParams["Description"] = "WinTune " + DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                inParams["RestorePointType"] = 12; // MODIFY_SETTINGS
                inParams["EventType"] = 100;        // BEGIN_SYSTEM_CHANGE
                ManagementBaseObject outParams = mc.InvokeMethod("CreateRestorePoint", inParams, null);
                uint ret = Convert.ToUInt32(outParams["ReturnValue"]);
                Logger.Log("创建还原点结果代码 " + ret);
            }
            catch (Exception ex) { Logger.Log("创建还原点失败（已跳过）: " + ex.Message); }
        }

        bool ConfirmList(string title, string text)
        {
            using (Form f = new Form())
            {
                f.Text = title; f.Width = 720; f.Height = 560;
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = new Font("Microsoft YaHei UI", 9.5f);
                f.MinimizeBox = false; f.MaximizeBox = false;
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Vertical;
                tb.Dock = DockStyle.Fill;
                tb.Text = text;
                f.Controls.Add(tb);
                Panel foot = new Panel(); foot.Dock = DockStyle.Bottom; foot.Height = 52;
                Button ok = MakeButton("确定", 0, 10);
                ok.BackColor = Color.FromArgb(0, 120, 110); ok.ForeColor = Color.White;
                ok.DialogResult = DialogResult.Yes;
                Button cancel = MakeButton("取消", 0, 10);
                cancel.DialogResult = DialogResult.No;
                foot.Controls.Add(ok); foot.Controls.Add(cancel);
                Action layoutFoot = delegate
                {
                    int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(foot, y, 12, ok, cancel);
                };
                foot.Resize += delegate { layoutFoot(); };
                layoutFoot();
                f.Controls.Add(foot);
                f.AcceptButton = ok; f.CancelButton = cancel;
                MintTheme.Apply(f);
                return f.ShowDialog(this) == DialogResult.Yes;
            }
        }

        bool ApplyItems(List<TuneItem> items, bool restoreToDefault, bool preview)
        {
            return ApplyItems(items, restoreToDefault, preview, false, null);
        }

        // 返回 false = 未执行（不适用拦截/用户取消/重入）；true = 已执行（可能含失败项）。
        // succeededIds 非空时回填成功项 Id，供调用方只清这些 pending。
        bool ApplyItems(List<TuneItem> items, bool restoreToDefault, bool preview,
            bool alreadyConfirmed, List<string> succeededIds)
        {
            if (items.Count == 0) return true;
            if (applying) return false;

            // Precheck 不适用硬拦截：整批不执行。
            List<TuneItem> bad = InapplicableItems(items);
            if (bad.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("以下项目不适用当前系统，已整批拦截、未执行：");
                foreach (TuneItem t in bad) sb.AppendLine("· " + t.Name);
                Logger.Log("应用被不适用项拦截 " + bad.Count + " 项");
                MessageBox.Show(sb.ToString(), "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            // 同批互斥/同目标冲突拦截：同一注册表值被多项以不同
            // 目标值写入时后项覆盖前项、报告与终态不符，整批拦截。
            {
                Dictionary<string, string> targetByKey = new Dictionary<string, string>();
                List<string> conflicts = new List<string>();
                foreach (TuneItem t in items)
                    foreach (RegEntry e in t.Entries)
                    {
                        string key = (e.Hive + "\\" + e.Path + "\\" + e.Name).ToLowerInvariant();
                        string want = restoreToDefault ? e.Default : e.Optimized;
                        string prev;
                        if (targetByKey.TryGetValue(key, out prev))
                        {
                            if (!string.Equals(prev, want, StringComparison.OrdinalIgnoreCase)
                                && !conflicts.Contains(t.Name))
                                conflicts.Add(t.Name);
                        }
                        else targetByKey[key] = want;
                    }
                if (conflicts.Count > 0)
                {
                    MessageBox.Show("以下项目与同批其它项目互斥（同一设置不同目标值），已整批拦截、未执行，请二选一：\n· "
                        + string.Join("\n· ", conflicts.ToArray()),
                        "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
            }

            StringBuilder pv = new StringBuilder();
            pv.AppendLine((restoreToDefault ? "将还原（恢复默认）" : "将优化") + "，共 " + items.Count + " 项：");
            pv.AppendLine();
            bool hasCaution = false, hasIrreversible = false;
            bool needExplorer = false, needReboot = false;
            foreach (TuneItem t in items)
            {
                if (t.Risk == RiskLevel.Caution) hasCaution = true;
                if (t.Irreversible) hasIrreversible = true;
                if (t.Effect == EffectKind.Explorer) needExplorer = true;
                if (t.Effect == EffectKind.Reboot) needReboot = true;
            }
            AppendConfirmItems(pv, items);
            if (hasCaution || hasIrreversible)
                pv.AppendLine("\n包含「谨慎」或「不可逆」项，请确认已了解其说明。");
            pv.AppendLine("\n应用前自动备份，失败项自动回滚。确定继续？");
            if (!alreadyConfirmed && (preview || hasCaution || hasIrreversible))
            {
                if (!ConfirmList(restoreToDefault ? "确认还原" : "确认应用", pv.ToString()))
                {
                    Logger.Log("用户取消应用");
                    return false;
                }
            }

            if (!Reg.Sys.IsAdmin)
                MessageBox.Show("当前不是管理员权限，系统级项目可能失败。建议右键以管理员身份运行。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);

            SetApplying(true);
            try
            {
                if (restorePointEnabled) CreateRestorePoint();

                List<BackupRecord> recs = Backup.Capture(items);
                string backupFile = Backup.NewBackupFile(restoreToDefault ? "restore" : "apply");
                Backup.Save(recs, backupFile, restoreToDefault ? "还原前备份" : "应用前备份");
                Backup.Save(recs, AppPaths.JournalFile, "事务日志");
                Logger.Log((restoreToDefault ? "开始禁用 " : "开始开启 ") + items.Count + " 项，备份 " + backupFile);

                // 应用前状态并行探测（慢项同源去重），不逐项串行等进程/WMI
                Dictionary<string, string> before = new Dictionary<string, string>();
                {
                    int[] left = new int[] { items.Count };
                    using (System.Threading.ManualResetEvent done =
                        new System.Threading.ManualResetEvent(items.Count == 0))
                    {
                        foreach (TuneItem item in items)
                        {
                            TuneItem bt = item;
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate
                            {
                                string st;
                                try { st = Reg.State(bt); }
                                catch { st = "可执行"; }
                                lock (before) before[bt.Id] = st;
                                if (System.Threading.Interlocked.Decrement(ref left[0]) == 0)
                                    done.Set();
                            });
                        }
                        done.WaitOne();
                    }
                }

                if (progress != null && !progress.IsDisposed)
                {
                    progress.Minimum = 0; progress.Maximum = items.Count; progress.Value = 0;
                }
                List<string> compare = new List<string>();
                int ok = 0, fail = 0, rollbackFail = 0, rolledBack = 0, irreversibleFail = 0;
                List<BackupRecord> journalRetry = new List<BackupRecord>();
                foreach (TuneItem t in items)
                {
                    string result;
                    try
                    {
                        // UI 只编排，检测/应用/验证/回滚经 Core 服务层
                        foreach (string issue in TuneService.Precheck(t))
                            Logger.Log("预检 " + t.Name + "：" + issue);
                        TuneService.Apply(t, restoreToDefault);
                        string detail;
                        if (!TuneService.Verify(t, restoreToDefault, out detail))
                            throw new Exception(detail);
                        result = t.Irreversible && !restoreToDefault ? "成功（不可逆，无回滚）" : "成功"; ok++;
                        if (succeededIds != null) succeededIds.Add(t.Id);
                        if (t.Entries.Count == 0 && t.StateProbe == null && t.CommandRestore != null)
                        {
                            if (restoreToDefault) appliedCommandIds.Remove(t.Id);
                            else appliedCommandIds.Add(t.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        if (t.Irreversible)
                        {
                            irreversibleFail++;
                            result = "失败（不可逆操作，无法可靠回滚）：" + ex.Message;
                        }
                        else if (t.Id == "net_ipv6_off")
                        {
                            // IPv6 两半（注册表+网卡绑定）只成一半时不
                            // 回滚注册表：还原时绑定可能要等重启、栈恢复
                            // 后才能勾选，把 DisabledComponents 回滚成
                            // 255 会让重启后也补不了、永远还原不掉。
                            // 保留已改的一半，状态显示自定义，重启后
                            // 再点应用/还原补齐另一半。
                            result = "失败（已改的一半保留、未回滚；请重启电脑后再点"
                                + (restoreToDefault ? "「还原」补齐网卡绑定" : "「应用」补齐")
                                + "）：" + ex.Message;
                        }
                        else
                        {
                            // 命令副作用补偿：失败时先跑逆命令（停的服务
                            // 启回、改的 DNS 恢复自动等），再回滚注册表。
                            // 逆命令失败只记日志，不掩盖原失败。
                            string inverse = restoreToDefault ? t.Command : t.CommandRestore;
                            if (!string.IsNullOrEmpty(inverse)
                                && !string.Equals(inverse, restoreToDefault ? t.CommandRestore : t.Command,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    string invOut;
                                    int invCode = Runner.Run(inverse, out invOut,
                                        t.CommandTimeout > 0 ? t.CommandTimeout : 120);
                                    CmdState.Invalidate();
                                    Logger.Log("失败补偿逆命令 " + t.Name + " 退出码 " + invCode
                                        + (string.IsNullOrEmpty(invOut) ? "" : " " + invOut.Replace("\r", " ").Replace("\n", " | ")));
                                }
                                catch (Exception invEx)
                                { Logger.Log("失败补偿逆命令异常 " + t.Name + " : " + invEx.Message); }
                            }
                            List<BackupRecord> mine = new List<BackupRecord>();
                            foreach (BackupRecord r in recs) if (r.ItemId == t.Id) mine.Add(r);
                            int rbFail = Backup.Restore(mine);
                            rollbackFail += rbFail;
                            if (rbFail == 0) { rolledBack++; result = "失败已回滚：" + ex.Message; }
                            else
                            {
                                journalRetry.AddRange(mine);
                                result = "失败，回滚失败 " + rbFail + " 条记录：" + ex.Message;
                            }
                        }
                        Logger.Log("失败 " + t.Name + " : " + ex.Message);
                    }
                    CmdState.Invalidate();
                    compare.Add(t.Name + "\t" + before[t.Id] + "\t" + Reg.State(t) + "\t" + result);
                    Logger.Log((restoreToDefault ? "禁用 " : "开启 ") + t.Name + " -> " + result);
                    if (progress != null && !progress.IsDisposed && progress.Value < progress.Maximum)
                        progress.Value++;
                    Application.DoEvents();
                }
                // journal 只保留「回滚也失败」的记录供下次启动重试。
                // 旧逻辑任一失败就整份保留：下次启动点回滚会把本批
                // 已成功项也一并回滚到操作前，且提示误报崩溃。
                bool journalKept = journalRetry.Count > 0;
                if (!journalKept)
                {
                    try { File.Delete(AppPaths.JournalFile); } catch { }
                }
                else
                {
                    try { Backup.Save(journalRetry, AppPaths.JournalFile, "回滚失败重试"); }
                    catch (Exception ex) { Logger.Log("事务日志重写失败: " + ex.Message); }
                    Logger.Log("应用有失败（失败 " + fail + " 项，回滚失败 " + rollbackFail
                        + " 条记录），事务日志只保留回滚失败记录");
                }

                string compareFile = Path.Combine(AppPaths.LogDir,
                    "对比-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                StringBuilder csb = new StringBuilder();
                csb.AppendLine("项目\t优化前\t优化后\t结果");
                foreach (string c in compare) csb.AppendLine(c);
                try { File.WriteAllText(compareFile, csb.ToString(), Encoding.UTF8); } catch { }

                // 应用改了状态：清掉这批项的旧状态显示，后台重新探测
                CmdState.Invalidate();
                lock (knownStates)
                    foreach (TuneItem t in items) knownStates.Remove(t.Id);
                RebuildList();
                StringBuilder msg = new StringBuilder();
                msg.AppendLine("完成：成功 " + ok + " 项，失败 " + fail + " 项。");
                if (fail > 0)
                    msg.AppendLine("其中已回滚 " + rolledBack + " 项，回滚失败 " + rollbackFail
                        + " 条记录，不可逆失败 " + irreversibleFail + " 项。");
                msg.AppendLine("备份：" + backupFile);
                msg.AppendLine("前后对比：" + compareFile);
                if (journalKept) msg.AppendLine("事务日志已保留，下次启动可按日志回滚。");
                if (needReboot) msg.AppendLine("部分项目重启后生效。");
                if (fail > 0)
                    MessageBox.Show(msg.ToString(), "结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = "完成：成功 " + ok + " 项" + (needReboot ? "，部分项目重启后生效" : "")
                        + (needExplorer ? "，部分项目重启资源管理器后生效" : "") + "。";
                return true;
            }
            finally { SetApplying(false); }
        }

        void ShowTextDialog(string title, string text)
        {
            using (Form f = new Form())
            {
                f.Text = title; f.Width = 820; f.Height = 620;
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = new Font("Microsoft YaHei UI", 9f);
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both;
                tb.Dock = DockStyle.Fill;
                tb.Font = new Font("Consolas", 9.5f);
                tb.Text = text;
                f.Controls.Add(tb);
                Panel foot = new Panel(); foot.Dock = DockStyle.Bottom; foot.Height = 48;
                Button copy = MakeButton("复制全部", 0, 8);
                copy.Click += delegate { try { Clipboard.SetText(text); } catch { } };
                Button close = MakeButton("关闭", 0, 8);
                close.Click += delegate { f.Close(); };
                foot.Controls.Add(copy); foot.Controls.Add(close);
                Action layoutFoot = delegate
                {
                    int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(foot, y, 12, copy, close);
                };
                foot.Resize += delegate { layoutFoot(); };
                layoutFoot();
                f.Controls.Add(foot);
                MintTheme.Apply(f);
                f.ShowDialog(this);
            }
        }

        void ShowLanDiagnose()
        {
            ShowTextDialogAsync("局域网共享诊断", delegate
            {
                string text = LanDiagnose.Collect();
                Logger.Log("局域网共享诊断完成");
                return text;
            });
        }

        // 先开窗显示「读取中…」，后台采集（PowerShell/netsh/WMI 多进程
        // 串行采集要数秒）完再填充，不冻住主窗口。
        void ShowTextDialogAsync(string title, Func<string> collect)
        {
            using (Form f = new Form())
            {
                f.Text = title; f.Width = 820; f.Height = 620;
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = new Font("Microsoft YaHei UI", 9f);
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both;
                tb.Dock = DockStyle.Fill;
                tb.Font = new Font("Consolas", 9.5f);
                tb.Text = "读取中…";
                f.Controls.Add(tb);
                Panel foot = new Panel(); foot.Dock = DockStyle.Bottom; foot.Height = 48;
                Button copy = MakeButton("复制全部", 0, 8);
                copy.Click += delegate { try { Clipboard.SetText(tb.Text); } catch { } };
                Button close = MakeButton("关闭", 0, 8);
                close.Click += delegate { f.Close(); };
                foot.Controls.Add(copy); foot.Controls.Add(close);
                Action layoutFoot = delegate
                {
                    int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(foot, y, 12, copy, close);
                };
                foot.Resize += delegate { layoutFoot(); };
                layoutFoot();
                f.Controls.Add(foot);
                MintTheme.Apply(f);
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string text;
                    try { text = collect(); }
                    catch (Exception ex) { text = "读取失败：" + ex.Message; }
                    try
                    {
                        f.BeginInvoke((MethodInvoker)delegate
                        {
                            if (!tb.IsDisposed) tb.Text = text;
                        });
                    }
                    catch { }
                });
                f.ShowDialog(this);
            }
        }

        void RestartExplorer()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("explorer"))
                {
                    try { p.Kill(); } catch { }
                }
                System.Threading.Thread.Sleep(800);
                Process.Start("explorer.exe");
                Logger.Log("已重启资源管理器");
            }
            catch (Exception ex) { Logger.Log("重启资源管理器失败: " + ex.Message); }
        }
    }
}
