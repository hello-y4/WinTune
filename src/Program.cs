using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("WinTune")]
[assembly: System.Reflection.AssemblyDescription("Windows 10/11 个性化优化工具")]
[assembly: System.Reflection.AssemblyProduct("WinTune")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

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
            Mutex mutex = new Mutex(false, @"Local\WinTune.SingleInstance", out createdNew);
            bool owned = false;
            try { owned = mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { owned = true; } // 前实例崩溃遗弃锁：接管
            if (!owned)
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
                AppPaths.Init();
                // 上次崩溃/强杀留下的临时文件/服务/任务，启动时先清
                // （单实例锁已拿到，不会误删另一实例正在用的）。
                ExitCleanup.Run();
                Reg.Sys = SysDetect.Detect();
                // 主题在 SysDetect 后读：提权且桌面用户不同时读桌面用户
                // 的 AppsUseLightTheme，而不是管理员的。
                MintTheme.Refresh(); // 薄荷绿主题，浅色/深色跟随系统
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
            "首页", "系统优化", "隐私控制", "网络优化", "安全更新", "垃圾清理", "软件卸载", "启动管理", "右键管理",
            "共享修复", "系统修复", "蓝屏分析", "磁盘优化", "备份还原", "网速测试", "注册表清理", "Windows工具", "清理组织管理", "用户目录迁移" };

        ListBox nav;
        Panel content;
        // 当前页布局回调单槽位：content 长驻，页面 Resize 处理器
        // 只挂一个，旧页闭包不累积、窗口缩放不遍历历史处理器。
        Action contentLayout;
        Label sysLabel;
        // registry page controls
        ListView list;
        TextBox searchBox;
        Label detailLabel, countLabel;
        MintProgressBar progress;

        List<TuneItem> allItems = new List<TuneItem>();
        bool catalogLoaded = false;
        bool exitCleanupDone = false;
        // 搜索预计算文本（名称/说明/模块/分类/Id 拼接），每键只做
        // 一次 IndexOf，不再逐项五字段查找。
        readonly Dictionary<string, string> searchText =
            new Dictionary<string, string>();
        // 同步注册表状态短缓存时间戳：搜索连续重建不重复读注册表。
        readonly Dictionary<string, DateTime> knownStateAt =
            new Dictionary<string, DateTime>();
        Dictionary<string, TuneItem> byId = new Dictionary<string, TuneItem>();
        Dictionary<string, bool> pendingChecks = new Dictionary<string, bool>();
        // pendingChecks 只记勾选（值恒 true，保留字典形态兼容
        // 现有读写点）；取消勾选只清勾选，点「优化」绝不还原
        // 未勾选项，还原只走「还原」按钮作用于勾选项。
        // bulkClearedIds：批量取消清掉的勾选，切页回来不自动重勾。
        HashSet<string> bulkClearedIds = new HashSet<string>();
        // 本次运行已执行的开关型命令项（有恢复命令）：列表保持勾选。
        HashSet<string> appliedCommandIds = new HashSet<string>();
        string currentModule = "系统优化";
        bool rebuilding = false;
        bool applying = false;
        bool switchingModule = false; // ShowModule 重入/导航回滚防递归
        bool revertingNav = false;
        // 全局操作互斥代次：应用/还原/保存/导入/预设/文本采集/备份还原
        // 共用一份 busy。回调必须校验代次+模块+applying，过期回调只
        // 丢弃、绝不清掉新操作的 busy。applying 另表示正在改系统
        // （禁用导航与页面控件、禁止关窗/切页）。
        volatile int busyGen = 0;
        volatile bool operationBusy = false;
        bool themeQueued = false;
        // 本次运行做过实际改动（优化/还原/长任务）：完成时不再弹
        // 注销/重启询问，只记标记，退出软件时统一询问是否重启。
        bool restartPromptPending = false;
        bool exitRestartPromptShown = false;
        int explorerRestarting = 0;
        int backupLoadSeq = 0;
        System.Windows.Forms.Timer searchTimer = null;
        UserPreferenceChangedEventHandler themeHandler = null;
        // 慢探测（进程/WMI/COM）状态：页面先显示，后台并行探测后
        // 逐项刷新。knownStates 是上次探到的状态（切页回来先显示旧值
        // 再后台更新，不再整页等探测）；stateSeq 使过期后台结果不写 UI。
        Dictionary<string, string> knownStates = new Dictionary<string, string>();
        static readonly System.Threading.Semaphore ProbeSemaphore =
            new System.Threading.Semaphore(8, 8);
        volatile int stateSeq = 0;
        int statePending = 0;
        // 本轮重建仍在等结果的慢项 Id 集合（UI 线程读写）：
        // statePending 以集合大小为准，同一项重复入队/重复回填
        // 只计一次，不再把「检测中」计数卡住不归零。
        readonly HashSet<string> pendingProbeIds = new HashSet<string>();
        // 靠右按钮组期望宽（首次布局时的宽度）：最小窗口放不下时
        // 整组等宽缩窄，窗口放大后按期望宽恢复，不越缩越小。
        readonly Dictionary<Control, int> desiredWidths =
            new Dictionary<Control, int>();
        // FitRightGroup 上次赋的宽：与现宽不符说明外部改了期望宽
        // （如页面后改按钮宽），须更新 desiredWidths 而非用旧值覆盖。
        readonly Dictionary<Control, int> assignedWidths =
            new Dictionary<Control, int>();
        // knownStates 缓存代次：应用/回滚/备份还原改了系统状态就递增，
        // 在途慢探测即使晚完成也不把旧状态写回缓存。
        volatile int stateGen = 0;
        // 在途慢探测去重：Id -> 最新感兴趣的 stateSeq。同项被新一轮
        // 重建再次请求时只更新代次、不重复入队起进程。
        readonly Dictionary<string, int> probeInFlight =
            new Dictionary<string, int>();
        // 慢探测结果合并刷新：后台只入缓冲，UI 一次排空整批。
        readonly List<object[]> probeResults = new List<object[]>();
        bool probeFlushQueued = false;
        System.Windows.Forms.Timer probeFlushTimer;
        Dictionary<Control, bool> savedEnabled = new Dictionary<Control, bool>();
        int hwLoadSeq = 0;

        // 目录懒加载：首页不用目录，326 项构造+过滤+组织保护注册
        // 不压首窗；进条目页前同步确保，Shown 后空闲预热兼顾首切页。
        void EnsureCatalog()
        {
            if (catalogLoaded) return;
            // 构造失败不标记已加载：否则目录永久为空、条目页假装无项目，
            // 切页重试也永远不重建。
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
                "sys_no_ceip", "sys_hide_action_center", "sec_remote_assist_off", "net_delivery_opt_off", "net_no_metered",
                "sys_no_defrag_schedule", "sys_no_crash_dump", "sys_no_uac_shield", "sys_no_homegroup",
                "power_no_hibernate", "sys_win11_classic_menu", "sec_smartscreen_off", "net_ipv6_off",
                "sys_skip_ie_first_run", "sys_desktop_this_pc", "sys_desktop_user_folder",
                "sys_taskbar_combine", "sys_tray_all_icons", "sys_no_search_ad", "tb_search_icon",
                "sys_no_shortcut_suffix", "sys_no_shortcut_arrow", "exp_ext", "sys_no_search_index",
                "sys_no_troubleshoot_svc", "sys_sysmain_delayed", "sys_no_item_checkbox", "sys_cmd_context_menu", "sys_small_taskbar_icons", "sys_no_transparency", "sys_always_scrollbars", "sys_no_animation", "sys_open_maximized", "sys_notify_duration", "sys_ime_default_english", "sys_no_first_logon_anim", "sys_hide_task_view", "sys_hide_security_center_icon", "tb_hide_news", "tb_hide_widgets", "sys_no_reserved_storage", "sys_remove_onedrive", "sys_mergeide", "sys_no_crash_reboot", "sys_usb_power_off_remove", "sys_no_boot_autochk" };
            string[] secOnly = new string[] {
                "svc_bitlocker_off", "sec_firewall_off", "sec_defender_off", "sec_wu_service_off", "sec_no_auto_driver", "sec_hide_all_notifications" };
            HashSet<string> sysOnlySet = new HashSet<string>(sysOnly);
            HashSet<string> secOnlySet = new HashSet<string>(secOnly);
            Dictionary<string, int> sysRank = new Dictionary<string, int>();
            for (int ri = 0; ri < sysOnly.Length; ri++) sysRank[sysOnly[ri]] = ri;
            List<TuneItem> filtered = new List<TuneItem>();
            foreach (TuneItem it in allItems)
            {
                // 系统优化白名单优先：sec_remote_assist_off/sec_smartscreen_off
                // 原模块安全管理已并入安全更新，不优先会被 secOnly 过滤掉不可达；
                // net_delivery_opt_off/net_ipv6_off 按用户清单归系统优化。
                if (sysOnlySet.Contains(it.Id))
                { it.Module = "系统优化"; filtered.Add(it); continue; }
                if (it.Module == "安全更新" || it.Id == "svc_bitlocker_off")
                {
                    if (secOnlySet.Contains(it.Id))
                    { it.Module = "安全更新"; filtered.Add(it); }
                    continue;
                }
                if (it.Module == "隐私控制" || it.Module == "网络优化")
                { filtered.Add(it); continue; }
                if (it.Module != "系统优化")
                { filtered.Add(it); continue; }
                // 系统优化只留白名单（用户清单），其余目录条目
                // 不可达、保留作清单库，不进界面也不受组织保护。
            }
            Dictionary<string, int> origIndex = new Dictionary<string, int>();
            for (int oi = 0; oi < filtered.Count; oi++)
                if (!origIndex.ContainsKey(filtered[oi].Id)) origIndex[filtered[oi].Id] = oi;
            filtered.Sort(delegate(TuneItem a, TuneItem b)
            {
                int ia, ib;
                if (!sysRank.TryGetValue(a.Id, out ia)) ia = -1;
                if (!sysRank.TryGetValue(b.Id, out ib)) ib = -1;
                if (ia < 0) ia = 999; if (ib < 0) ib = 999;
                int cmp = ia.CompareTo(ib);
                if (cmp != 0) return cmp;
                int oa, ob;
                if (!origIndex.TryGetValue(a.Id, out oa)) oa = 9999;
                if (!origIndex.TryGetValue(b.Id, out ob)) ob = 9999;
                return oa.CompareTo(ob);
            });
            allItems = filtered;
            byId.Clear(); searchText.Clear();
            foreach (TuneItem t in allItems) byId[t.Id] = t;
            // 组织清理保护只注册可达项：死条目（如 sec_uac_admin
            // EnableLUA=1）曾与可达 sys_no_uac(=0) 同时受保护，
            // 组织清理永远删不掉该值。
            OrgPolicy.RegisterCatalog(allItems);

            foreach (TuneItem t in allItems)
                searchText[t.Id] = t.Name + "\n" + t.Description + "\n"
                    + t.Module + "\n" + t.Category + "\n" + t.Id;
            catalogLoaded = true;
        }

        public MainForm()
        {
            Text = "WinTune - Windows 10/11 个性化优化工具";
            Width = 1180; Height = 760;
            MinimumSize = new Size(1020, 620);
            StartPosition = FormStartPosition.CenterScreen;
            Font = SharedFont(9f, false);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = MintTheme.Salt;
            ForeColor = MintTheme.Ink;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.AllPaintingInWmPaint, true);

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
            title.Font = SharedFont(16f, true);
            title.Tag = "onprimary"; title.ForeColor = MintTheme.OnPrimary;
            title.BackColor = Color.Transparent;
            title.AutoSize = true; title.Location = new Point(14, 8);
            sysLabel = new Label();
            sysLabel.Text = Reg.Sys.Summary + (AppPaths.Portable ? " · 便携模式" : " · 数据目录在 LocalAppData");
            sysLabel.Tag = "onprimary"; sysLabel.ForeColor = MintTheme.OnPrimary;
            sysLabel.BackColor = Color.Transparent;
            sysLabel.AutoSize = false; sysLabel.Location = new Point(140, 15);
            sysLabel.Height = 20; sysLabel.Width = 800; sysLabel.AutoEllipsis = true;
            top.Controls.Add(title); top.Controls.Add(sysLabel);
            top.Resize += delegate
            {
                // 长机型摘要在最小窗口不溢出顶栏右缘，超宽省略号截断。
                sysLabel.Width = Math.Max(80, top.ClientSize.Width - 154);
            };
            root.Controls.Add(top, 0, 0);
            root.SetColumnSpan(top, 2);

            nav = new ListBox();
            nav.Dock = DockStyle.Fill;
            nav.Font = SharedFont(10.5f, false);
            nav.IntegralHeight = false;
            nav.HorizontalScrollbar = false;
            nav.BorderStyle = BorderStyle.None;
            nav.Tag = "nav";
            nav.BackColor = MintTheme.Mint50;
            nav.ForeColor = MintTheme.Ink;
            nav.ItemHeight = 34;
            nav.DrawMode = DrawMode.OwnerDrawFixed;
            Brush navSelBrush = null, navBrush = null, navBarBrush = null;
            bool navBrushDark = false;
            nav.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= nav.Items.Count) return;
                // 画刷按主题缓存，滚动/重绘不逐项分配 GDI 对象。
                if (navSelBrush == null || navBrushDark != MintTheme.Dark)
                {
                    if (navSelBrush != null) navSelBrush.Dispose();
                    if (navBrush != null) navBrush.Dispose();
                    if (navBarBrush != null) navBarBrush.Dispose();
                    navSelBrush = new SolidBrush(MintTheme.Mint100);
                    navBrush = new SolidBrush(MintTheme.Mint50);
                    navBarBrush = new SolidBrush(MintTheme.Mint500);
                    navBrushDark = MintTheme.Dark;
                }
                bool selected = (e.State & DrawItemState.Selected) != 0;
                e.Graphics.FillRectangle(selected ? navSelBrush : navBrush, e.Bounds);
                if (selected)
                    e.Graphics.FillRectangle(navBarBrush, e.Bounds.X, e.Bounds.Y, 4, e.Bounds.Height);
                Font font = selected
                    ? SharedFont(10.5f, true) : nav.Font;
                TextRenderer.DrawText(e.Graphics, Convert.ToString(nav.Items[e.Index]), font,
                    e.Bounds, selected ? MintTheme.Teal900 : MintTheme.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                // SharedFont 为共享缓存字体，不得 Dispose。
            };
            foreach (string m in Modules) nav.Items.Add("    " + m);
            nav.SelectedIndexChanged += delegate
            {
                if (revertingNav || nav.SelectedItem == null) return;
                ShowModule(Convert.ToString(nav.SelectedItem).Trim());
            };
            root.Controls.Add(nav, 0, 1);

            content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = MintTheme.Mint50;
            content.Resize += delegate
            {
                Action layout = contentLayout;
                if (layout != null) layout();
            };
            root.Controls.Add(content, 1, 1);

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (applying) { e.Cancel = true; return; }
                // 退出自动清理残留（临时文件/服务/任务/测速监听），
                // 不删备份/日志/配置；重启询问前先清，选重启也不漏。
                if (!exitCleanupDone)
                {
                    exitCleanupDone = true;
                    ExitCleanup.Run();
                }
                // 退出时统一询问是否重启（默认否）；系统关机/注销
                // 触发的关闭不弹，避免挡住关机流程。没做过改动不弹。
                if (e.CloseReason == CloseReason.UserClosing
                    && restartPromptPending && !exitRestartPromptShown)
                {
                    exitRestartPromptShown = true;
                    AskRestartOnExit();
                }
            };
            // SelectedIndex 0 已触发 ShowModule("首页")，不要再显式调用一遍，
            // 否则首页建两次、硬件采集跑两遍且互相覆盖。
            nav.SelectedIndex = 0;
            if (content.Controls.Count == 0) ShowModule("首页");
            Load += delegate { CheckJournal(); };
            Shown += delegate
            {
                // 首窗已出：后台补机型探测（WMI），回来更新顶栏，
                // 条目页在显示时刷新一次适用性/状态。
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    SysDetect.DetectMachine(Reg.Sys);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (IsDisposed) return;
                            sysLabel.Text = Reg.Sys.Summary
                                + (AppPaths.Portable ? " · 便携模式"
                                    : " · 数据目录在 LocalAppData");
                            if (list != null && !list.IsDisposed
                                && !applying) RebuildList();
                        });
                    }
                    catch { }
                });
                // 空闲预热目录：首切条目页不现建（已进条目页则已建）。
                System.Windows.Forms.Timer warm =
                    new System.Windows.Forms.Timer();
                warm.Interval = 400;
                warm.Tick += delegate
                {
                    warm.Stop(); warm.Dispose();
                    if (!IsDisposed && !applying) EnsureCatalog();
                };
                warm.Start();
            };
            // 系统切换浅色/深色时跟随。具名 handler 以便关窗退订；
            // 多次通知合并为一次，切换期间冻结重绘防闪烁/半成品配色。
            themeHandler = delegate
            {
                if (IsDisposed || !IsHandleCreated || themeQueued) return;
                themeQueued = true;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        themeQueued = false;
                        if (IsDisposed || !MintTheme.Refresh()) return;
                        bool freeze = content != null && content.IsHandleCreated;
                        if (freeze) SendMessage(content.Handle, 0x000B,
                            IntPtr.Zero, IntPtr.Zero);
                        SuspendLayout();
                        try
                        {
                            MintTheme.Apply(this);
                            nav.Invalidate();
                            if (list != null && !list.IsDisposed) RebuildList();
                        }
                        finally
                        {
                            ResumeLayout(false);
                            if (freeze && !content.IsDisposed)
                            {
                                SendMessage(content.Handle, 0x000B,
                                    (IntPtr)1, IntPtr.Zero);
                                content.Invalidate(true);
                            }
                        }
                    });
                }
                catch { themeQueued = false; }
            };
            SystemEvents.UserPreferenceChanged += themeHandler;
            FormClosed += delegate
            {
                if (themeHandler != null)
                {
                    SystemEvents.UserPreferenceChanged -= themeHandler;
                    themeHandler = null;
                }
                if (searchTimer != null)
                {
                    searchTimer.Stop(); searchTimer.Dispose(); searchTimer = null;
                }
                if (probeFlushTimer != null)
                {
                    probeFlushTimer.Stop(); probeFlushTimer.Dispose();
                    probeFlushTimer = null;
                }
                stateSeq++; busyGen++; operationBusy = false;
            };
        }

        void CheckJournal()
        {
            try
            {
                if (!File.Exists(AppPaths.JournalFile)) return;
                DialogResult r = MessageBox.Show(
                    "检测到上次操作未正常完成（可能崩溃或断电）。\n是=按事务日志回滚；否=保留日志下次再问；取消=放弃回滚并删除日志。",
                    "异常检测", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (r == DialogResult.Cancel)
                {
                    try { File.Delete(AppPaths.JournalFile); } catch { }
                    Logger.Log("用户放弃事务回滚，日志已删除");
                    if (list != null && !list.IsDisposed) RebuildList();
                    return;
                }
                if (r != DialogResult.Yes)
                {
                    Logger.Log("用户取消事务回滚，保留事务日志");
                    return;
                }
                int gen;
                if (!TryBeginOperation(out gen))
                {
                    Logger.Log("忙碌中跳过事务回滚，保留事务日志");
                    return;
                }
                // 回滚在后台执行，不冻窗；期间 applying 禁切页/关窗。
                SetApplying(true);
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    int fail = -1;
                    string error = null;
                    try
                    {
                        fail = Backup.Restore(Backup.Load(AppPaths.JournalFile));
                        Logger.Log("启动时事务回滚完成，失败 " + fail + " 条记录");
                        if (fail == 0) File.Delete(AppPaths.JournalFile);
                        else Logger.Log("事务回滚有失败，保留事务日志供下次重试");
                    }
                    catch (Exception ex) { error = ex.Message; }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            InvalidateStateCache();
                            SetApplying(false);
                            EndOperation(gen);
                            MessageBox.Show(error != null
                                ? "回滚失败：" + error + "，事务日志已保留，详见日志。"
                                : (fail == 0 ? "回滚完成。"
                                    : "回滚未全部成功，失败 " + fail + " 条记录，事务日志已保留，详见日志。"),
                                "WinTune");
                            if (list != null && !list.IsDisposed) RebuildList();
                        });
                    }
                    catch { }
                });
            }
            catch (Exception ex) { Logger.Log("事务日志检查失败: " + ex.Message); }
        }

        void ShowModule(string module)
        {
            if (string.IsNullOrEmpty(module) || switchingModule) return;
            bool known = false;
            foreach (string m in Modules) if (m == module) { known = true; break; }
            if (!known) return;
            if (applying)
            {
                // applying 禁切页：导航选中项已被点击改掉，必须回滚到
                // 当前页，否则左栏高亮新页、内容仍是旧页，任务结束也不自愈。
                if (nav != null && !nav.IsDisposed)
                {
                    revertingNav = true;
                    try
                    {
                        for (int i = 0; i < Modules.Length; i++)
                            if (Modules[i] == currentModule) { nav.SelectedIndex = i; break; }
                    }
                    finally { revertingNav = false; }
                }
                return;
            }
            switchingModule = true;
            try { ShowModuleCore(module); }
            finally { switchingModule = false; }
        }

        void ShowModuleCore(string module)
        {
            // 探测型 busy（预设/保存/导入/文本采集）允许切页：busy 不
            // 释放、回调按代次+模块校验后自行放弃并释放，期间新操作
            // 仍被全局 busy 挡住，不会与旧采集并发。
            // bulkClearedIds 不随切页清空：点「取消」切走再回来，
            // 已优化项不应自动重新勾选。
            // pending 不跨页带入：切页即清待优化队列，底部五键
            // 只对当前窗口生效（组织页点优化绝不执行系统优化页
            // 之前勾选残留的项）。
            if (module != currentModule) pendingChecks.Clear();
            currentModule = module;
            // 切页使上一页慢探测的 UI 代次过期、待计数清零：非条目页
            // 不再残留「检测中」计数；旧结果只按缓存新鲜度回填同项行。
            stateSeq++;
            pendingProbeIds.Clear(); statePending = 0;
            contentLayout = null;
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
                else if (module == "蓝屏分析") BuildBsodPage();
                else if (module == "Windows工具") BuildWinToolsPage();
                else if (module == "用户目录迁移") BuildMigratePage();
                else if (module == "启动管理") BuildStartupPage();
                else if (module == "右键管理") BuildContextMenuPage();
                else if (module == "软件卸载") BuildUninstallPage();
                else if (module == "垃圾清理") BuildCleanPage();
                else if (module == "系统优化" || module == "共享修复" || module == "安全更新"
                    || module == "隐私控制" || module == "网络优化" || module == "磁盘优化"
                    || module == "清理组织管理") { EnsureCatalog(); BuildItemPage(module); }
                else if (module == "首页") BuildHomePage();
                else if (module == "备份还原") BuildBackupPage();
                else if (module == "网速测试") BuildSpeedPage();
                else if (module == "注册表清理") BuildRegCleanPage();
                else BuildPlaceholderPage(module);
                EnableDoubleBuffer(content);
                MintTheme.Apply(content);
            }
            catch (Exception ex)
            {
                Logger.Log("打开页面失败 [" + module + "]: " + ex.Message);
                // 失败页字段清零：半建页的 list/detail/progress 已随旧页
                // Dispose，字段残留会让后续 RebuildList/计数写已销毁控件。
                contentLayout = null;
                list = null; searchBox = null;
                detailLabel = null; countLabel = null; progress = null;
                try
                {
                    while (content.Controls.Count > 0)
                    {
                        Control old = content.Controls[0];
                        content.Controls.Remove(old);
                        old.Dispose();
                    }
                    content.Controls.Add(MakeLabel(module, 24, 20, 16, true));
                    content.Controls.Add(MakeLabel("页面打开失败：" + ex.Message
                        + "。请切到其它页再切回重试。", 24, 64, 10.5f, false));
                }
                catch { }
            }
            finally
            {
                if (content != null && !content.IsDisposed)
                {
                    content.ResumeLayout(false);
                    content.PerformLayout();
                }
                ResumeLayout(false);
                if (freeze && content != null && !content.IsDisposed
                    && content.IsHandleCreated)
                {
                    SendMessage(content.Handle, 0x000B /*WM_SETREDRAW*/,
                        (IntPtr)1, IntPtr.Zero);
                    content.Invalidate(true);
                }
            }
            // nav 选中项变化自带局部重绘，不整栏 Invalidate。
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
            // 自绘控件构造器已设双缓冲、Label 无需：跳过逐控件反射，
            // 只给容器与原生列表设置。
            bool need = root is Panel || root is TableLayoutPanel
                || root is FlowLayoutPanel || root is SplitContainer
                || root is TabPage || root is ListView || root is ListBox
                || root is TreeView;
            if (need) try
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
            return SharedFont("Microsoft YaHei UI", size, bold);
        }
        // 全程序共享字体缓存：同一族/字号/粗细只建一份，永不 Dispose
        // （控件 Dispose 不会释放其 Font，逐控件 new 只会泄漏 GDI 对象）。
        static Font SharedFont(string family, float size, bool bold)
        {
            string key = family + "|" + size.ToString("0.0") + (bold ? "b" : "");
            Font f;
            lock (FontCache)
            {
                if (!FontCache.TryGetValue(key, out f))
                {
                    f = new Font(family, size,
                        bold ? FontStyle.Bold : FontStyle.Regular);
                    FontCache[key] = f;
                }
            }
            return f;
        }

        // ---- 全局 busy 代次（只在 UI 线程读写）----
        bool TryBeginOperation(out int gen)
        {
            if (operationBusy || applying) { gen = 0; return false; }
            operationBusy = true;
            gen = ++busyGen;
            return true;
        }
        bool IsCurrentOperation(int gen)
        {
            return operationBusy && gen != 0 && gen == busyGen;
        }
        void EndOperation(int gen)
        {
            if (gen != 0 && gen == busyGen) operationBusy = false;
        }
        void NotifyBusy()
        {
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "正在处理上一项操作，请等它完成后再试。";
        }
        // 系统状态已被应用/回滚/还原改变：命令探测缓存与已知状态
        // 一并失效，在途探测结果按 stateGen 丢弃。
        void InvalidateStateCache()
        {
            CmdState.Invalidate();
            stateGen++;
            lock (knownStates) { knownStates.Clear(); knownStateAt.Clear(); }
        }
        void InvalidateItemState(string id)
        {
            CmdState.Invalidate();
            stateGen++;
            lock (knownStates) { knownStates.Remove(id); knownStateAt.Remove(id); }
        }

        // Resize 去重：bar/page/bottom 等多处 Resize 在同一次窗口缩放
        // 里连发，同一布局只跑一次。签名含窗体/content/指定控件尺寸，
        // 任一变化才重跑；返回的 Action 供首次布局与各 Resize 共用。
        Action DedupLayout(Action layout, params Control[] sigControls)
        {
            string last = null;
            return delegate
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append(ClientSize.Width).Append('x').Append(ClientSize.Height);
                if (content != null && !content.IsDisposed)
                    sb.Append('|').Append(content.ClientSize.Width)
                      .Append('x').Append(content.ClientSize.Height);
                if (sigControls != null)
                    foreach (Control c in sigControls)
                        if (c != null && !c.IsDisposed)
                            sb.Append('|').Append(c.ClientSize.Width)
                              .Append('x').Append(c.ClientSize.Height);
                string sig = sb.ToString();
                if (sig == last) return;
                layout();
                // 布局抛异常不记签名：同尺寸下一次 Resize 还能重试，
                // 不会因一次失败永久停在错位状态。
                last = sig;
            };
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
            // 可见宽算出非正（极窄/DPI 时序）也不能放行容器宽，
            // 否则靠右组整体推出右缘；至少按容器与内容宽取小。
            if (visible > 0) avail = Math.Min(avail, visible);
            if (content != null && content.ClientSize.Width > 0)
                avail = Math.Min(avail, content.ClientSize.Width);
            return avail;
        }

        // 靠右按钮组放不下时整组等宽缩窄（最小窗口 6 按钮一排
        // 150×6+间距=972 > 内容宽约 826，最左一个曾被推出左边缘
        // 点不到）：按钮按期望宽等比恢复/缩窄，非按钮控件（如
        // 对方输入框）保持期望宽、只在仍放不下时才缩。maxTotal
        // 为整组可用总宽（含间距），缩到下限仍放不下则靠左溢出
        // 由最小窗口尺寸兜底。
        void FitRightGroup(int gap, int maxTotal, Control[] controls)
        {
            if (controls == null || maxTotal <= 0) return;
            if (desiredWidths.Count > 200)
            {
                List<Control> dead = new List<Control>();
                foreach (Control c in desiredWidths.Keys)
                    if (c.IsDisposed) dead.Add(c);
                foreach (Control c in dead)
                { desiredWidths.Remove(c); assignedWidths.Remove(c); }
            }
            List<Control> live = new List<Control>();
            foreach (Control c in controls)
            {
                if (c == null || c.IsDisposed) continue;
                int assigned;
                if (!desiredWidths.ContainsKey(c)) desiredWidths[c] = c.Width;
                else if (assignedWidths.TryGetValue(c, out assigned)
                    && c.Width != assigned)
                    desiredWidths[c] = c.Width; // 外部改宽 = 新期望宽
                live.Add(c);
            }
            if (live.Count == 0) return;
            int gaps = gap * (live.Count - 1);
            int btnDesired = 0, otherDesired = 0, btnCount = 0;
            foreach (Control c in live)
            {
                if (c is Button) { btnDesired += desiredWidths[c]; btnCount++; }
                else otherDesired += desiredWidths[c];
            }
            int total = btnDesired + otherDesired + gaps;
            if (total <= maxTotal)
            {
                foreach (Control c in live)
                { c.Width = desiredWidths[c]; assignedWidths[c] = c.Width; }
                return;
            }
            int btnAvail = maxTotal - gaps - otherDesired;
            if (btnCount > 0 && btnAvail >= btnCount * 72)
            {
                // 按钮等宽缩窄（同组期望宽一致时仍等宽），余数给最左
                int each = btnAvail / btnCount;
                int rem = btnAvail - each * btnCount;
                bool firstBtn = true;
                foreach (Control c in live)
                {
                    if (c is Button)
                    {
                        c.Width = each + (firstBtn ? rem : 0);
                        firstBtn = false;
                    }
                    else c.Width = desiredWidths[c];
                    assignedWidths[c] = c.Width;
                }
                return;
            }
            // 按钮缩到下限仍放不下：整组等比缩窄且总宽严格 <= maxTotal。
            // 旧实现每控件保底 48，极窄时总宽仍超限、最左按钮被推出
            // 左缘点不到；现在余数逐个补回，左界始终 >= 右边距。
            int avail = Math.Max(0, maxTotal - gaps);
            int sumDesired = Math.Max(1, total - gaps);
            int used = 0;
            for (int i = 0; i < live.Count; i++)
            {
                Control c = live[i];
                int w = i == live.Count - 1
                    ? Math.Max(0, avail - used)
                    : desiredWidths[c] * avail / sumDesired;
                c.Width = w;
                assignedWidths[c] = w;
                used += w;
            }
        }

        // 整组靠右对齐（右边距 12）：controls 按从左到右顺序传入，
        // 最后一个最靠右，相邻间距 gap。放不下先整组缩窄。
        void LayoutRightRow(Control container, int y, int gap, params Control[] controls)
        {
            LayoutRightRow(container, y, gap, container.ClientSize.Width, controls);
        }
        void LayoutRightRow(Control container, int y, int gap, int availWidth, params Control[] controls)
        {
            if (container == null || container.IsDisposed
                || availWidth <= 0 || controls == null) return;
            // 可用宽不得超过容器实际宽（调用方传窗口可见宽时容器可能
            // 更窄），否则最右按钮右缘超出容器被遮挡。
            if (container.ClientSize.Width > 0)
                availWidth = Math.Min(availWidth, container.ClientSize.Width);
            FitRightGroup(gap, availWidth - 24, controls);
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
                    || c is ComboBox || c is CheckBox || c is RadioButton
                    || c is MintDropDown || c is NumericUpDown
                    || c is DateTimePicker || c is LinkLabel)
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
            // 详情列拉满剩余宽度，不留右侧空白栏
            hw.Resize += delegate
            {
                int w = hw.ClientSize.Width - 170
                    - SystemInformation.VerticalScrollBarWidth - 4;
                if (w > 200 && hw.Columns.Count > 1) hw.Columns[1].Width = w;
            };
            hw.Font = SharedFont(10f, false);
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
            layoutFoot = DedupLayout(layoutFoot, foot);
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
                        li.Font = SharedFont(10f, true);
                        li.SubItems[1].Font = SharedFont(10f, false);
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
                if (!copy.IsDisposed) copy.Enabled = false;
                if (!export.IsDisposed) export.Enabled = false;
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
                            if (!copy.IsDisposed) copy.Enabled = true;
                            if (!export.IsDisposed) export.Enabled = true;
                            populate(rows);
                        });
                    }
                    catch { }
                });
            };
            refresh.Click += delegate { load(true); };
            copy.Click += delegate
            {
                if (hwRows == null || (hwRows.Count > 0 && hwRows[0][0] == "读取失败"))
                { MessageBox.Show("配置读取失败，没有可复制的内容，请先刷新配置。", "WinTune"); return; }
                StringBuilder sb = new StringBuilder();
                foreach (string[] r in hwRows) sb.AppendLine(r[0] + "：" + r[1]);
                try { Clipboard.SetText(sb.ToString()); MessageBox.Show("已复制到剪贴板。", "WinTune"); }
                catch (Exception ex)
                {
                    MessageBox.Show("复制失败：" + ex.Message, "WinTune",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            export.Click += delegate
            {
                if (hwRows == null || (hwRows.Count > 0 && hwRows[0][0] == "读取失败"))
                { MessageBox.Show("配置读取失败，没有可导出的内容，请先刷新配置。", "WinTune"); return; }
                using (SaveFileDialog d = new SaveFileDialog())
                {
                    d.Filter = "文本文件 (*.txt)|*.txt";
                    d.FileName = "电脑配置信息.txt";
                    d.InitialDirectory = AppPaths.BaseDir;
                    if (d.ShowDialog() != DialogResult.OK) return;
                    StringBuilder sb = new StringBuilder();
                    foreach (string[] r in hwRows) sb.AppendLine(r[0] + "：" + r[1]);
                    try
                    {
                        File.WriteAllText(d.FileName, sb.ToString(), Encoding.UTF8);
                        MessageBox.Show("已导出。", "WinTune");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("导出失败：" + ex.Message, "WinTune",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            };
            load(false);
        }

        void BuildPlaceholderPage(string module)
        {
            content.Controls.Add(MakeLabel(module, 24, 20, 16, true));
            content.Controls.Add(MakeLabel("未知模块，无对应页面。", 24, 64, 10.5f, false));
        }

        void BuildBackupPage()
        {
            Panel page = new Panel();
            page.Dock = DockStyle.Fill;
            content.Controls.Add(page);
            page.Controls.Add(MakeLabel("备份与还原", 24, 20, 16, true));
            ListBox lb = new ListBox();
            lb.Location = new Point(24, 60); lb.Width = 760; lb.Height = 420;
            lb.Font = SharedFont(10f, false);
            lb.Items.Add("正在读取备份…");
            page.Controls.Add(lb);
            // files 只在 UI 线程填充/读取；后台只算好行文本再回填，
            // 还原时先把所选路径捕获为局部变量，不与列表刷新竞态。
            List<string> files = new List<string>();

            Button restore = MakeButton("还原所选备份", 0, 496);
            restore.Enabled = false;
            restore.Click += delegate
            {
                if (lb.SelectedIndex < 0 || lb.SelectedIndex >= files.Count)
                { MessageBox.Show("先选择一个备份。", "WinTune"); return; }
                string file = files[lb.SelectedIndex];
                if (MessageBox.Show("确定按该备份还原全部记录？", "确认",
                    MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                int gen;
                if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
                // 总记录数从列表行文本解析，不在 UI 线程再 Load 一遍。
                int totalRecords = -1;
                try
                {
                    string row = Convert.ToString(lb.Items[lb.SelectedIndex]);
                    int lp = row.LastIndexOf('('), rp = row.IndexOf(' ', lp);
                    if (lp >= 0 && rp > lp)
                        int.TryParse(row.Substring(lp + 1, rp - lp - 1),
                            out totalRecords);
                }
                catch { }
                // 还原改系统状态：后台执行 + applying 禁切页/关窗，
                // 与应用/保存/导入等共用全局 busy，绝不并发。
                SetApplying(true);
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    int fail = -1;
                    string error = null;
                    try
                    {
                        fail = Backup.Restore(Backup.Load(file));
                        Logger.Log("按备份还原 " + file + " 失败 " + fail + " 条记录");
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        Logger.Log("按备份还原失败 " + file + ": " + ex.Message);
                    }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            InvalidateStateCache();
                            SetApplying(false);
                            EndOperation(gen);
                            if (error != null)
                                MessageBox.Show("还原失败：" + error, "WinTune",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            else
                            {
                                MessageBox.Show(fail == 0 ? "还原完成。"
                                    : "还原未全部成功，失败 " + fail + " 条记录，详见日志。",
                                    "WinTune");
                                // 全部记录都失败时没改动系统，不记待重启
                                // （假成功）；有成功记录才退出时询问。
                                if (totalRecords < 0 || fail < totalRecords)
                                    MarkRestartPending("备份还原完成。部分设置注销或重启后完全生效。");
                            }
                        });
                    }
                    catch { }
                });
            };
            page.Controls.Add(restore);
            lb.SelectedIndexChanged += delegate
            {
                if (!restore.IsDisposed)
                    restore.Enabled = lb.SelectedIndex >= 0
                        && lb.SelectedIndex < files.Count;
            };
            lb.DoubleClick += delegate
            {
                if (restore.Enabled) restore.PerformClick();
            };
            Button open = MakeButton("打开备份目录", 0, 496);
            open.Click += delegate
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.BackupDir);
                    Process.Start("explorer.exe", "\"" + AppPaths.BackupDir + "\"");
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
            layoutPage = DedupLayout(layoutPage, page);
            page.Resize += delegate { layoutPage(); };
            layoutPage();

            // 备份列表后台读取（逐个 Load 数记录可能慢）：先显示占位，
            // 序号防切页回来旧结果覆盖新页；读完才启用还原按钮。
            int seq = ++backupLoadSeq;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> found = new List<string>();
                List<string> rows = new List<string>();
                try
                {
                    foreach (string dir in Directory.GetDirectories(AppPaths.BackupDir))
                    {
                        string f = Path.Combine(dir, "backup.txt");
                        if (File.Exists(f)) found.Add(f);
                    }
                }
                catch (Exception ex) { Logger.Log("读取备份目录失败: " + ex.Message); }
                found.Sort(); found.Reverse();
                foreach (string f in found)
                {
                    string name = Path.GetFileName(Path.GetDirectoryName(f));
                    try { rows.Add(name + "   (" + Backup.Load(f).Count + " 条记录)"); }
                    catch (Exception ex)
                    {
                        Logger.Log("读取备份失败 " + f + ": " + ex.Message);
                        rows.Add(name + "   (读取失败：" + ex.Message + ")");
                    }
                }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (seq != backupLoadSeq || lb.IsDisposed
                            || currentModule != "备份还原") return;
                        files.Clear(); files.AddRange(found);
                        lb.BeginUpdate();
                        try
                        {
                            lb.Items.Clear();
                            foreach (string row in rows) lb.Items.Add(row);
                            if (rows.Count == 0)
                                lb.Items.Add("（暂无备份，应用任意优化后自动生成）");
                        }
                        finally { lb.EndUpdate(); }
                        // 未选中具体备份不启用还原，免得点了只弹「先选择」。
                        if (!restore.IsDisposed)
                            restore.Enabled = lb.SelectedIndex >= 0
                                && lb.SelectedIndex < files.Count;
                    });
                }
                catch { }
            });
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
            // 隐私/网络顶栏有按钮行+说明行：84 高说明行被列表遮挡，
            // 给 100；其余条目页 84。
            page.RowStyles.Add(new RowStyle(SizeType.Absolute,
                module == "磁盘优化" ? 208
                : (module == "隐私控制" || module == "网络优化") ? 100 : 84));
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
                TextBox sbox = new TextBox();
                searchBox = sbox;
                searchWrap = new MintSearchPanel();
                searchWrap.Location = new Point(12, 26);
                searchWrap.Width = 320; searchWrap.Height = 32;
                searchWrap.Cursor = Cursors.IBeam;
                sbox.BorderStyle = BorderStyle.None;
                sbox.BackColor = MintTheme.Salt;
                SetPlaceholder(sbox, "搜索");
                if (searchTimer != null)
                {
                    searchTimer.Stop(); searchTimer.Dispose(); searchTimer = null;
                }
                System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
                searchTimer = timer;
                timer.Interval = 250;
                TextBox boxAtStart = sbox;
                timer.Tick += delegate { timer.Stop(); if (searchBox == boxAtStart && !boxAtStart.IsDisposed) RebuildList(); };
                sbox.TextChanged += delegate { timer.Stop(); timer.Start(); };
                // 页面销毁时释放 Timer，不留悬空 Tick；字段指向新
                // Timer 时旧框的 Disposed 不得误杀新 Timer。
                sbox.Disposed += delegate
                {
                    timer.Stop(); timer.Dispose();
                    if (searchTimer == timer) searchTimer = null;
                };
                searchWrap.Controls.Add(sbox);
                searchWrap.Click += delegate { if (!sbox.IsDisposed) sbox.Focus(); };
                Action layoutSearch = delegate
                {
                    if (sbox.IsDisposed || searchWrap.IsDisposed) return;
                    sbox.Location = new Point(6,
                        Math.Max(0, (searchWrap.ClientSize.Height - sbox.PreferredHeight) / 2));
                    sbox.Width = Math.Max(40, searchWrap.ClientSize.Width - 12);
                };
                layoutSearch = DedupLayout(layoutSearch, searchWrap);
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
                targetWrap.Width = 260; targetWrap.Height = BtnH;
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
                layoutTarget = DedupLayout(layoutTarget, targetWrap);
                targetWrap.Resize += delegate { layoutTarget(); };
                layoutTarget();
                bar.Controls.Add(targetWrap);
                Button diag = MakeButton("一键诊断", 174, 44);
                diag.Click += delegate { ShowLanDiagnose(); };
                bar.Controls.Add(diag);
                Button test = MakeButton("共享测试", 336, 44);
                test.Click += delegate
                {
                    string host = target.Text.Trim();
                    if (host.Length == 0) { MessageBox.Show("先输入对方 IP 或主机名。", "WinTune"); return; }
                    ShowTextDialogAsync("共享连接测试", delegate { return LanDiagnose.TestTarget(host); });
                };
                bar.Controls.Add(test);
                Button fix = MakeButton("一键修复", 498, 44);
                fix.BackColor = MintTheme.PrimaryMarker;
                fix.Click += delegate { ApplyPreset("lanfix"); };
                bar.Controls.Add(fix);
                // 整排靠右对齐（右边距 12，间距 12）：对方框最前，然后一键诊断、
                // 测试共享连接、一键修复。布局宽度取顶栏宽与窗口可见内容宽的
                // 较小值，窗口缩放/DPI 下整组不被推出右边缘。
                Action layoutLanBar = delegate
                {
                    LayoutRightRow(bar, 44, 12, VisibleAvail(bar), targetWrap, diag, test, fix);
                };
                layoutLanBar = DedupLayout(layoutLanBar, bar, page);
                bar.Resize += delegate { layoutLanBar(); };
                page.Resize += delegate { layoutLanBar(); };
                layoutLanBar();
            }

            if (module == "安全更新")
            {
                Func<string, string[], string[], Button> makeToggle = delegate(string title, string[] offCmds, string[] onCmds)
                {
                    Button b = MakeButton(title, 0, 44);
                    b.Click += delegate
                    {
                        Form dlg = new Form();
                        dlg.Text = title; dlg.Width = 380; dlg.Height = 150;
                        dlg.StartPosition = FormStartPosition.CenterParent;
                        dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                        dlg.MaximizeBox = false; dlg.MinimizeBox = false;
                        Label lb = MakeLabel("选择操作。退出软件时会询问是否重启。", 16, 16, 10f, false);
                        dlg.Controls.Add(lb);
                        Button off = MakeButton("禁用", 0, 56);
                        Button on = MakeButton("启用", 0, 56);
                        dlg.Controls.Add(off); dlg.Controls.Add(on);
                        // 与全项目一致：整组靠右（右边距 12）、等宽等高，
                        // 放不下整组缩窄，不再固定左坐标。
                        Action layoutDlg = delegate
                        {
                            LayoutRightRow(dlg, 56, 12,
                                dlg.ClientSize.Width, off, on);
                        };
                        dlg.Resize += delegate { layoutDlg(); };
                        layoutDlg();
                        Action<string[], string> run = delegate(string[] cmds, string act)
                        {
                            dlg.Close();
                            ShowTextDialogAsync(title + "（" + act + "）", delegate
                            {
                                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                                int fails = 0;
                                foreach (string c in cmds) { string o; int code = Runner.Run(c, out o, 60); if (code != 0) fails++; sb.AppendLine((code == 0 ? "✓ " : "✗ ") + c + " => " + code); }
                                sb.AppendLine(fails == 0 ? "全部执行成功。"
                                    : fails >= cmds.Length
                                        ? "全部未成功，未做改动（可能需要管理员权限）。"
                                        : "有 " + fails + " 条未成功（任务/值不存在时属正常），其余已生效。");
                                Logger.Log(title + act + "完成，失败 " + fails + " 条");
                                string result = sb.ToString();
                                // 全失败不记待重启；ShowTextDialogAsync 若因
                                // busy 拒绝执行，collect 根本不会跑，也不会误记。
                                if (fails < cmds.Length)
                                try
                                {
                                    BeginInvoke((MethodInvoker)delegate
                                    {
                                        MarkRestartPending(title + "执行完成，注销后生效。");
                                    });
                                }
                                catch { }
                                return result;
                            });
                        };
                        off.Click += delegate { run(offCmds, "禁用"); };
                        on.Click += delegate { run(onCmds, "启用"); };
                        using (dlg) dlg.ShowDialog(this);
                    };
                    bar.Controls.Add(b);
                    return b;
                };
                Button secToggle = makeToggle("禁用/启用安全中心",
                    new string[] {
                        "sc.exe config SecurityHealthService start= disabled", "sc.exe stop SecurityHealthService",
                        "sc.exe config wscsvc start= disabled", "sc.exe stop wscsvc",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v SecurityHealth /f",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender Security Center\\Systray\" /v HideSystray /f",
                        "taskkill.exe /im SecurityHealthSystray.exe /f" },
                    new string[] {
                        "sc.exe config SecurityHealthService start= demand", "sc.exe start SecurityHealthService",
                        "sc.exe config wscsvc start= auto", "sc.exe start wscsvc",
                        "reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v SecurityHealth /t REG_EXPAND_SZ /d \"%windir%\\system32\\SecurityHealthSystray.exe\" /f",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender Security Center\\Systray\" /v HideSystray /f" });
                Button wuToggle = makeToggle("禁用/启用系统更新",
                    new string[] {
                        "sc.exe config wuauserv start= disabled", "sc.exe stop wuauserv",
                        "sc.exe config UsoSvc start= disabled", "sc.exe stop UsoSvc",
                        "sc.exe config WaaSMedicSvc start= disabled", "sc.exe stop WaaSMedicSvc",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v NoAutoUpdate /f",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v AUOptions /f",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\UpdateOrchestrator\\Schedule Scan\" /disable",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\UpdateOrchestrator\\USO_UxBroker\" /disable",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\WindowsUpdate\\Scheduled Start\" /disable" },
                    new string[] {
                        "sc.exe config wuauserv start= demand", "sc.exe start wuauserv",
                        "sc.exe config UsoSvc start= auto", "sc.exe start UsoSvc",
                        "sc.exe config WaaSMedicSvc start= demand",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v NoAutoUpdate /f",
                        "reg.exe delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v AUOptions /f",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\UpdateOrchestrator\\Schedule Scan\" /enable",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\UpdateOrchestrator\\USO_UxBroker\" /enable",
                        "schtasks.exe /change /tn \"\\Microsoft\\Windows\\WindowsUpdate\\Scheduled Start\" /enable" });
                Action layoutSecBar = delegate { LayoutRightRow(bar, 44, 12, VisibleAvail(bar), secToggle, wuToggle); };
                layoutSecBar = DedupLayout(layoutSecBar, bar, page);
                bar.Resize += delegate { layoutSecBar(); };
                page.Resize += delegate { layoutSecBar(); };
                layoutSecBar();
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
                    string jumpName = jumps[ji, 0];
                    jb.Click += delegate
                    {
                        try { System.Diagnostics.Process.Start(uri); }
                        catch (Exception ex)
                        {
                            MessageBox.Show("打开「" + jumpName + "」设置失败："
                                + ex.Message + "。请从系统设置手动进入。",
                                "WinTune", MessageBoxButtons.OK,
                                MessageBoxIcon.Warning);
                        }
                    };
                    bar.Controls.Add(jb);
                    jumpBtns.Add(jb);
                }
                Label tip = MakeLabel("无法用受支持接口控制的项请在系统设置里改（Win10/Win11 页面略有差异）；下方勾选=优化，点优化才执行。", 12, 76, 8.5f, false);
                tip.AutoSize = false; tip.Height = 16;
                bar.Controls.Add(tip);
                Action layoutPrivacy = delegate
                {
                    int avail = VisibleAvail(bar);
                    LayoutRightRow(bar, 44, 12, avail, jumpBtns.ToArray());
                    tip.Width = Math.Max(200, avail - 24);
                };
                layoutPrivacy = DedupLayout(layoutPrivacy, bar, page);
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
                Button netFix = MakeButton("断网修复", 0, 44);
                netFix.Click += delegate { ShowNetFixDialog(); };
                bar.Controls.Add(netFix);
                string[,] presets = new string[,] {
                    { "普通宽带", "broadband" },
                    { "游戏低延迟", "gaming" }, { "下载优化", "download" } };
                List<Button> presetBtns = new List<Button>();
                presetBtns.Add(status);
                presetBtns.Add(flushDns);
                presetBtns.Add(netFix);
                for (int pi = 0; pi < presets.GetLength(0); pi++)
                {
                    string key = presets[pi, 1];
                    Button pb = MakeButton(presets[pi, 0], 0, 44);
                    pb.Click += delegate { ApplyPreset(key); };
                    bar.Controls.Add(pb);
                    presetBtns.Add(pb);
                }
                Label tip = MakeLabel("预设只勾选、点优化才执行；保存/导入配置在系统优化页。改 TCP 前先看网络状态里的当前值。内网/外网诊断与测速在「网速测试」页。", 12, 76, 8.5f, false);
                tip.AutoSize = false; tip.Height = 16;
                bar.Controls.Add(tip);
                Action layoutNet = delegate
                {
                    int avail = VisibleAvail(bar);
                    LayoutRightRow(bar, 44, 12, avail, presetBtns.ToArray());
                    tip.Width = Math.Max(200, avail - 24);
                };
                layoutNet = DedupLayout(layoutNet, bar, page);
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
                Label tip = MakeLabel("先检测看还剩哪些策略键；全部勾选点优化清理，完成后自动重载资源管理器，退出软件时询问是否重启，重启后再检测复查。域/MDM 管理的机器策略会被重新下发。", 12, 50, 8.5f, false);
                tip.AutoSize = false; tip.Height = 28;
                bar.Controls.Add(tip);
                Action layoutOrg = delegate
                {
                    LayoutRightRow(bar, 44, 12, VisibleAvail(bar), detect);
                    tip.Width = Math.Max(120, detect.Left - 24);
                };
                layoutOrg = DedupLayout(layoutOrg, bar, page);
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
                layoutToolbar = DedupLayout(layoutToolbar, bar);
                bar.Resize += delegate { layoutToolbar(); };
                layoutToolbar();
            }
            page.Controls.Add(bar, 0, 0);

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Fill;
            Label detail = MakeLabel("勾选后点「优化」只优化勾选项；未勾选不还原。恢复默认：勾选后点「还原」。", 12, 6, 9.5f, false);
            detailLabel = detail;
            detail.AutoSize = false; detail.Width = 600; detail.Height = 40;
            bottom.Controls.Add(detail);
            countLabel = MakeLabel("", 12, 50, 9.5f, true);
            bottom.Controls.Add(countLabel);
            MintProgressBar prog = new MintProgressBar();
            progress = prog;
            prog.Location = new Point(12, 76); prog.Width = 300; prog.Height = 18;
            bottom.Controls.Add(prog);
            Button checkAll = MakeButton("全选", 0, 68);
            checkAll.Click += delegate { CheckAllVisible(true); };
            Button uncheckAll = MakeButton("取消", 0, 68);
            uncheckAll.Click += delegate { CheckAllVisible(false); };
            Button recommend = MakeButton("推荐", 0, 68);
            recommend.Click += delegate { CheckRecommended(); };
            Button restoreChecked = MakeButton("还原", 0, 68);
            restoreChecked.Click += delegate { RestoreChecked(); };
            Button applyPending = MakeButton("优化", 0, 68);
            applyPending.BackColor = MintTheme.PrimaryMarker;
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
                if (!prog.IsDisposed) prog.Width = Math.Max(80, checkAll.Left - 24);
                if (!detail.IsDisposed) detail.Width = Math.Max(200, avail - 24);
            };
            layoutBottom = DedupLayout(layoutBottom, bottom, page);
            bottom.Resize += delegate { layoutBottom(); };
            page.Resize += delegate { layoutBottom(); };
            layoutBottom();
            page.Controls.Add(bottom, 0, 2);

            // 本地捕获：切页时字段 list 先置 null 再 Dispose 旧页，
            // 旧列表 Resize 等回调若引用字段会空引用（2027-01-01 日志）。
            MintGroupListView lv = new MintGroupListView();
            list = lv;
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.CheckBoxes = true;
            lv.FullRowSelect = true;
            lv.GridLines = true;
            lv.Columns.Add("项目", 380);
            lv.Columns.Add("状态", 90);
            lv.Columns.Add("说明", 560);
            // 说明列拉满剩余宽度：原固定 380+90+560 超视口，
            // 横向滚动条常驻、说明永远看不全。
            lv.Resize += delegate
            {
                if (lv.IsDisposed || lv.Columns.Count < 3) return;
                int w = lv.ClientSize.Width - 380 - 90
                    - SystemInformation.VerticalScrollBarWidth - 4;
                if (w > 200 && lv.Columns[2].Width != w)
                    lv.Columns[2].Width = w;
            };
            lv.ShowGroups = true;
            // 组标题行不是项目：万一触发勾选也直接取消；点组标题走整组切换
            lv.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                if (e.Index < 0 || e.Index >= lv.Items.Count || lv.Items[e.Index].Tag as TuneItem == null)
                    e.NewValue = e.CurrentValue;
            };
            lv.GroupAreaClicked += ToggleGroupAt;
            lv.ItemChecked += delegate(object sender, ItemCheckedEventArgs e)
            {
                // 旧页列表销毁期事件不得改新页 pending/计数。
                if (rebuilding || list != lv || lv.IsDisposed) return;
                TuneItem t = e.Item.Tag as TuneItem;
                if (t == null) return;
                string reason;
                if (!Reg.Applicable(t, out reason))
                {
                    pendingChecks.Remove(t.Id);
                    bool wasRebuilding = rebuilding;
                    rebuilding = true;
                    try { e.Item.Checked = false; }
                    finally { rebuilding = wasRebuilding; }
                    UpdatePendingLabel();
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
            lv.SelectedIndexChanged += delegate
            {
                if (list == lv && !lv.IsDisposed && lv.SelectedItems.Count > 0)
                {
                    TuneItem t = lv.SelectedItems[0].Tag as TuneItem;
                    if (t != null && detailLabel != null && !detailLabel.IsDisposed) detailLabel.Text = t.Name + "：" + t.Description;
                }
            };
            lv.DoubleClick += delegate
            {
                if (list == lv && !lv.IsDisposed && lv.SelectedItems.Count > 0)
                {
                    TuneItem t = lv.SelectedItems[0].Tag as TuneItem;
                    if (t != null) ShowDetail(t);
                }
            };
            page.Controls.Add(lv, 0, 1);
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
            string c = t.Category ?? "";
            if (c.Length == 0) return "其他";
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

        bool SearchMatches(TuneItem t, string kw)
        {
            string text;
            if (searchText.TryGetValue(t.Id, out text))
                return text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
            return (t.Name ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (t.Description ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (t.Module ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (t.Category ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (t.Id ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void RebuildList()
        {
            ListView lv = list;
            if (lv == null || lv.IsDisposed) return;
            // 应用执行期间不重建（状态正被改、列表已禁用）：只排队，
            // 应用完成回调统一重建一次，不与调用方各重建一遍。
            if (applying) return;
            int seq = ++stateSeq;
            List<TuneItem> slow = new List<TuneItem>();
            HashSet<string> slowIds = new HashSet<string>();
            // 重建前记滚动/选中位置，搜索输入后不跳回顶部
            int topIndex = -1;
            string topId = null;
            string selectedId = null;
            try
            {
                if (lv.TopItem != null)
                {
                    topIndex = lv.TopItem.Index;
                    TuneItem tt = lv.TopItem.Tag as TuneItem;
                    if (tt != null) topId = tt.Id;
                }
                if (lv.SelectedItems.Count > 0)
                {
                    TuneItem st = lv.SelectedItems[0].Tag as TuneItem;
                    if (st != null) selectedId = st.Id;
                }
            }
            catch { }
            bool wasRebuilding = rebuilding;
            rebuilding = true;
            lv.BeginUpdate();
            try
            {
                lv.Items.Clear();
                lv.Groups.Clear();
                Dictionary<string, ListViewGroup> groupMap =
                    new Dictionary<string, ListViewGroup>();
                List<ListViewItem> rows = new List<ListViewItem>();
                string kw = (searchBox == null || searchBox.IsDisposed) ? "" : searchBox.Text.Trim();
                bool globalSearch = GlobalSearchActive();
                foreach (TuneItem t in allItems)
                {
                    if (!globalSearch && t.Module != currentModule) continue;
                    // 先关键词过滤再判适用性：全局搜索每键不再对
                    // 全部目录项跑 Applicable。
                    if (kw.Length > 0 && !SearchMatches(t, kw)) continue;
                    string reason;
                    bool applicable = Reg.Applicable(t, out reason);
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
                        // 3 秒内重建（搜索连续输入/切页往返）复用已知
                        // 状态不重复读注册表；应用/回滚已清缓存，
                        // 超过 3 秒重新读，外部改动仍能反映。
                        DateTime at;
                        lock (knownStates)
                        {
                            if (!knownStates.TryGetValue(t.Id, out state)
                                || !knownStateAt.TryGetValue(t.Id, out at)
                                || (DateTime.Now - at).TotalMilliseconds > 3000)
                                state = null;
                        }
                        if (state == null)
                        {
                            // 单项探测抛异常只标未知，不整页重建失败。
                            try { state = Reg.State(t); }
                            catch { state = "未知"; }
                            lock (knownStates)
                            {
                                knownStates[t.Id] = state;
                                knownStateAt[t.Id] = DateTime.Now;
                            }
                        }
                    }
                    ListViewItem li = new ListViewItem(t.Name);
                    li.SubItems.Add(!applicable ? "不适用（" + reason + "）"
                        : (state == null ? "检测中…" : DisplayState(state)));
                    li.SubItems.Add(t.Entries.Count == 0 && t.StateProbe == null
                        && (t.Description ?? "").IndexOf("一次性") < 0
                        ? (t.Description ?? "") + "（一次性动作）" : (t.Description ?? ""));
                    string catName = globalSearch ? t.Module + " / " + CleanCategory(t) : CleanCategory(t);
                    ListViewGroup grp;
                    if (!groupMap.TryGetValue(catName, out grp))
                    {
                        grp = new ListViewGroup(catName);
                        groupMap[catName] = grp;
                        lv.Groups.Add(grp);
                    }
                    li.Group = grp;
                    li.Tag = t;
                    if (!applicable) li.ForeColor = MintTheme.Muted;
                    else if (state == "已优化") li.SubItems[1].ForeColor = MintTheme.Teal700;
                    else if (state == null) li.SubItems[1].ForeColor = MintTheme.Muted;
                    if (t.Risk == RiskLevel.Caution) li.ForeColor = MintTheme.Danger;
                    bool pendingVal;
                    bool appliedCmd;
                    lock (appliedCommandIds) appliedCmd = appliedCommandIds.Contains(t.Id);
                    // 入表前设勾选：不触发 ItemCheck/Checked 事件链。
                    // 不适用项永不勾选：否则已优化但不适用项被勾上，
                    // 点优化整批被不适用拦截、当前窗口计数也虚高。
                    li.Checked = applicable && (pendingChecks.TryGetValue(t.Id, out pendingVal) ? pendingVal
                        : (bulkClearedIds.Contains(t.Id) ? false
                            : (state == "已优化" || appliedCmd)));
                    rows.Add(li);
                }
                // 计数需要本模块全部慢项状态（含被搜索/不适用过滤掉的），
                // 一并后台探；全局搜索时计数行只报显示数，不必多探。
                lv.Items.AddRange(rows.ToArray());
                if (!globalSearch)
                    foreach (TuneItem t in allItems)
                    {
                        if (t.Module != currentModule || !CmdState.IsSlow(t)) continue;
                        string r2;
                        if (!Reg.Applicable(t, out r2)) continue;
                        if (slowIds.Add(t.Id)) slow.Add(t);
                    }
            }
            finally
            {
                if (!lv.IsDisposed) lv.EndUpdate();
                rebuilding = wasRebuilding;
            }
            try
            {
                if (selectedId != null)
                    foreach (ListViewItem li in lv.Items)
                    {
                        TuneItem lt = li.Tag as TuneItem;
                        if (lt != null && lt.Id == selectedId)
                        { li.Selected = true; break; }
                    }
                // 滚动恢复按项目 Id 而非行号：搜索过滤后行号对应的
                // 已是别的项目，按号恢复会跳到无关位置。
                bool topRestored = false;
                if (topId != null)
                    foreach (ListViewItem li in lv.Items)
                    {
                        TuneItem lt = li.Tag as TuneItem;
                        if (lt != null && lt.Id == topId)
                        { lv.TopItem = li; topRestored = true; break; }
                    }
                if (!topRestored && topIndex > 0 && topIndex < lv.Items.Count
                    && topId == null)
                    lv.TopItem = lv.Items[topIndex];
            }
            catch { }
            if (list != lv || lv.IsDisposed) return;
            pendingProbeIds.Clear();
            foreach (TuneItem t in slow) pendingProbeIds.Add(t.Id);
            statePending = pendingProbeIds.Count;
            UpdateCount();
            UpdatePendingLabel();
            QueueStateRefresh(seq, slow);
        }

        // 后台并行探测慢项（同源探测在 CmdState 缓存层去重，如共享页
        // 9 个服务项共用一次 SCM 枚举、两组防火墙共用一趟规则枚举）。
        // 过期代次入队前先查、在途同项只更新感兴趣代次不重复入队；
        // 结果进缓冲合并刷新，UI 一次排空整批，不逐项 BeginInvoke。
        void QueueStateRefresh(int seq, List<TuneItem> slow)
        {
            if (slow.Count == 0 || seq != stateSeq) return;
            // 按探测源合并入队：同源（服务全表/防火墙/netsh）只起
            // 一个工作项占一个信号量名额，组内逐项探（缓存只抓
            // 一次），结果逐项回填。原每项占名额，同源等待者在
            // 缓存锁上干等、把不同源探测挤到后面。
            Dictionary<string, List<TuneItem>> groups =
                new Dictionary<string, List<TuneItem>>();
            foreach (TuneItem item in slow)
            {
                lock (probeInFlight)
                {
                    int cur;
                    if (probeInFlight.TryGetValue(item.Id, out cur))
                    {
                        // 已在途：把结果改投给最新一轮重建，不再起一份探测。
                        if (seq > cur) probeInFlight[item.Id] = seq;
                        continue;
                    }
                    probeInFlight[item.Id] = seq;
                }
                string key;
                try { key = CmdState.ProbeSourceKey(item); }
                catch { key = item.Id; }
                List<TuneItem> g;
                if (!groups.TryGetValue(key, out g))
                {
                    g = new List<TuneItem>();
                    groups[key] = g;
                }
                g.Add(item);
            }
            foreach (List<TuneItem> group in groups.Values)
            {
                List<TuneItem> items = group;
                try
                {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    bool acquired = false;
                    try
                    {
                        // 不因代次过期放弃：新一轮重建若已把在途项改投
                        // 到自己名下，放弃会让它永远等不到结果。探完
                        // 结果入 knownStates 缓存，切回来直接命中。
                        acquired = ProbeSemaphore.WaitOne(120000);
                        foreach (TuneItem t in items)
                        {
                            string state = null;
                            int genAtStart = stateGen;
                            long probeStartTicks = DateTime.Now.Ticks;
                            int interested;
                            lock (probeInFlight)
                                if (!probeInFlight.TryGetValue(t.Id, out interested))
                                    interested = -1;
                            if (interested >= 0)
                            {
                                if (acquired)
                                {
                                    genAtStart = stateGen;
                                    try { state = Reg.State(t); }
                                    catch { state = "未知"; }
                                }
                                else state = "未知";
                            }
                            int resultSeq;
                            lock (probeInFlight)
                            {
                                if (!probeInFlight.TryGetValue(t.Id, out resultSeq))
                                    resultSeq = -1;
                                else probeInFlight.Remove(t.Id);
                            }
                            if (state == null) continue;
                            // 应用/回滚期间缓存已失效：旧探测结果不写回。
                            if (genAtStart == stateGen)
                                lock (knownStates)
                                {
                                    knownStates[t.Id] = state;
                                    knownStateAt[t.Id] = DateTime.Now;
                                }
                            bool needFlush;
                            lock (probeResults)
                            {
                                probeResults.Add(new object[] { resultSeq, t, state, genAtStart, probeStartTicks });
                                needFlush = !probeFlushQueued;
                                if (needFlush) probeFlushQueued = true;
                            }
                            if (needFlush) ScheduleProbeFlush();
                        }
                    }
                    finally { if (acquired) ProbeSemaphore.Release(); }
                });
                }
                catch
                {
                    // 入队失败清在途登记，否则该项永远「检测中」且
                    // 后续重建以为已在途不再重探。
                    lock (probeInFlight)
                        foreach (TuneItem t in items) probeInFlight.Remove(t.Id);
                    foreach (TuneItem t in items) pendingProbeIds.Remove(t.Id);
                    statePending = pendingProbeIds.Count;
                }
            }
        }

        // 75ms 攒批排空：慢结果秒级逐个到达时不逐项整表重绘
        // +重计数，滚动时不抖。首个结果排定时器，后续结果只入
        // 缓冲等同一批排空。
        void ScheduleProbeFlush()
        {
            ScheduleProbeFlushRetry(0);
        }
        void ScheduleProbeFlushRetry(int attempt)
        {
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (probeFlushTimer == null)
                    {
                        probeFlushTimer = new System.Windows.Forms.Timer();
                        probeFlushTimer.Interval = 75;
                        probeFlushTimer.Tick += delegate
                        {
                            probeFlushTimer.Stop();
                            probeFlushTimer.Interval = 75;
                            FlushProbeResults();
                        };
                    }
                    probeFlushTimer.Stop();
                    probeFlushTimer.Start();
                });
            }
            catch
            {
                // 窗口句柄未建/正销毁时 BeginInvoke 会抛：旧实现直接
                // 清排队标记，缓冲里结果再无人排空，行停在「检测中」
                // 直到下次切页。短间隔重试几次，仍失败才放弃排队
                // （结果保留，下个结果到达会重新排）。
                if (attempt >= 20 || IsDisposed)
                {
                    lock (probeResults) probeFlushQueued = false;
                    return;
                }
                System.Threading.Timer retry = null;
                retry = new System.Threading.Timer(delegate
                {
                    try { retry.Dispose(); } catch { }
                    ScheduleProbeFlushRetry(attempt + 1);
                }, null, 250, System.Threading.Timeout.Infinite);
            }
        }

        // UI 线程一次排空全部已到慢探测结果：建一次 Id->行索引，
        // 整批更新后只刷一次计数与待应用标签。
        void FlushProbeResults()
        {
            List<object[]> batch;
            lock (probeResults)
            {
                batch = new List<object[]>(probeResults);
                probeResults.Clear();
                probeFlushQueued = false;
            }
            if (applying)
            {
                // 应用中不改列表勾选；结果不丢弃、放回缓冲延后排空，
                // 应用完成重建后仍能回填，不停在「检测中」。
                lock (probeResults)
                {
                    probeResults.InsertRange(0, batch);
                    probeFlushQueued = true;
                }
                if (probeFlushTimer != null)
                {
                    probeFlushTimer.Stop();
                    probeFlushTimer.Interval = 500;
                    probeFlushTimer.Start();
                }
                else ScheduleProbeFlush();
                return;
            }
            Dictionary<string, ListViewItem> rows =
                new Dictionary<string, ListViewItem>();
            if (list != null && !list.IsDisposed)
                foreach (ListViewItem li in list.Items)
                {
                    TuneItem lt = li.Tag as TuneItem;
                    if (lt != null && !rows.ContainsKey(lt.Id)) rows[lt.Id] = li;
                }
            bool anyCurrent = false;
            bool wasRebuilding = rebuilding;
            rebuilding = true;
            if (list != null && !list.IsDisposed) list.BeginUpdate();
            try
            {
                foreach (object[] r in batch)
                {
                    // 逐项隔离：单项回填异常不丢弃整批剩余结果，
                    // 否则那些行停在「检测中」直到下次切页。
                    try
                    {
                        int rseq = (int)r[0];
                        TuneItem t = (TuneItem)r[1];
                        string state = (string)r[2];
                        // 应用/回滚已使缓存失效（stateGen 变）后到达的
                        // 旧探测结果不得回填行/计数，假装仍是旧状态。
                        if (r.Length > 3 && (int)r[3] != stateGen) continue;
                        // 探测期间已有更新的状态写入缓存（预设/导入/
                        // 同步重读）时，旧结果不覆盖行显示。
                        if (r.Length > 4)
                        {
                            DateTime cacheAt; string cacheState;
                            lock (knownStates)
                            {
                                if (knownStates.TryGetValue(t.Id, out cacheState)
                                    && knownStateAt.TryGetValue(t.Id, out cacheAt)
                                    && cacheAt.Ticks > (long)r[4]
                                    && cacheState != state)
                                    continue;
                            }
                        }
                        if (rseq == stateSeq)
                        {
                            anyCurrent = true;
                            // 只在本轮待计数集合里才减，重复回填不重复减
                            if (pendingProbeIds.Remove(t.Id))
                                statePending = pendingProbeIds.Count;
                        }
                        ListViewItem li;
                        // 过期代次结果也回填当前行（同项仍在显示时）：
                        // 它比行上「检测中」/旧值新，新一轮探测结果
                        // 到达后还会再覆盖，不会停在检测中。
                        if (!rows.TryGetValue(t.Id, out li)) continue;
                        anyCurrent = true;
                        string disp = DisplayState(state);
                        if (li.SubItems[1].Text != disp)
                            li.SubItems[1].Text = disp;
                        Color stateColor = state == "已优化"
                            ? MintTheme.Teal700 : MintTheme.Ink;
                        if (li.SubItems[1].ForeColor != stateColor)
                            li.SubItems[1].ForeColor = stateColor;
                        // 用户已手动勾选/取消的项不被探测结果覆盖
                        if (!pendingChecks.ContainsKey(t.Id)
                            && !bulkClearedIds.Contains(t.Id))
                        {
                            bool appliedCmd;
                            lock (appliedCommandIds)
                                appliedCmd = appliedCommandIds.Contains(t.Id);
                            bool want = state == "已优化" || appliedCmd;
                            if (li.Checked != want) li.Checked = want;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log("慢探测回填失败: " + ex.Message);
                    }
                }
            }
            finally
            {
                if (list != null && !list.IsDisposed) list.EndUpdate();
                rebuilding = wasRebuilding;
            }
            if (anyCurrent)
            {
                UpdateCount();
                UpdatePendingLabel();
            }
        }

        // 并行算一批项的状态（预设/保存/导入配置用），算完回 UI 线程
        // 执行 done。批内同 Id 去重；busy 代次过期（切页后回调放弃、
        // 或已被新操作取代）时入队前/占信号量后都不再起探测。
        void ComputeStatesAsync(List<TuneItem> items, int gen,
            Action<Dictionary<string, string>> done)
        {
            Dictionary<string, string> states = new Dictionary<string, string>();
            List<TuneItem> unique = new List<TuneItem>();
            HashSet<string> seen = new HashSet<string>();
            foreach (TuneItem t in items)
                if (seen.Add(t.Id)) unique.Add(t);
            if (unique.Count == 0) { done(states); return; }
            int genAtStart = stateGen;
            int[] remaining = new int[] { unique.Count };
            foreach (TuneItem item in unique)
            {
                TuneItem t = item;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string state = "未知";
                    bool acquired = false;
                    try
                    {
                        if (IsCurrentOperation(gen))
                        {
                            acquired = ProbeSemaphore.WaitOne(120000);
                            if (acquired && IsCurrentOperation(gen))
                            {
                                try { state = Reg.State(t); }
                                catch { state = "未知"; }
                            }
                        }
                    }
                    finally { if (acquired) ProbeSemaphore.Release(); }
                    lock (states) states[t.Id] = state;
                    if (genAtStart == stateGen && state != "未知")
                        lock (knownStates)
                        {
                            knownStates[t.Id] = state;
                            knownStateAt[t.Id] = DateTime.Now;
                        }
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

        // 计数口径：分母=本模块适用且有注册表项/状态探测的项
        // （一次性动作无持续状态，不进分母）；分子=其中已知状态为
        // 「已优化」的项，慢探测未回的暂不计入分子（检测中提示）。
        // 列表显示数含不适用/一次性/搜索过滤后的实际行数，三者不同。
        void UpdateCount()
        {
            if (countLabel == null || countLabel.IsDisposed) return;
            int moduleTotal = 0, enabled = 0;
            List<TuneItem> unknown = null;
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
                    DateTime stAt;
                    lock (knownStates)
                    {
                        hasSt = knownStates.TryGetValue(t.Id, out st);
                        if (!knownStateAt.TryGetValue(t.Id, out stAt))
                            stAt = DateTime.MinValue;
                    }
                    if (hasSt)
                    {
                        if (st == "已优化") enabled++;
                        // 缓存过期仍先按旧值计数、同时排后台刷新：
                        // 隐藏项/慢项旧状态不让计数长期停在假值。
                        double ageMs = (DateTime.Now - stAt).TotalMilliseconds;
                        if (ageMs > (CmdState.IsSlow(t) ? 30000 : 3000))
                        {
                            if (unknown == null) unknown = new List<TuneItem>();
                            unknown.Add(t);
                        }
                    }
                    else if (!CmdState.IsSlow(t))
                    {
                        // 计数永不同步探测：搜索过滤掉的隐藏项旧实现
                        // 在这里被 UI 线程逐个探完，过滤等于没省。
                        // 未知项排后台探，结果回填后计数自愈。
                        if (unknown == null) unknown = new List<TuneItem>();
                        unknown.Add(t);
                    }
                }
            }
            int shown = (list == null || list.IsDisposed) ? 0 : list.Items.Count;
            string countText = GlobalSearchActive()
                ? "全项目搜索「" + searchBox.Text.Trim() + "」显示 " + shown + " 项"
                : "本模块已优化 " + enabled + " / " + moduleTotal
                    + " 项（不含一次性动作，列表显示 " + shown + " 项）"
                    + (statePending > 0 ? "，状态检测中、未回项暂未计入已优化…" : "");
            if (countLabel.Text != countText) countLabel.Text = countText;
            if (unknown != null && unknown.Count > 0 && !applying
                && list != null && !list.IsDisposed)
            {
                // 只排未在途且本轮未计数的，重复 UpdateCount 不重复
                // 计数/入队（旧实现两处先后入队同项会把 statePending
                // 多加一份，「检测中」计数永远不归零）。
                List<TuneItem> fresh = new List<TuneItem>();
                lock (probeInFlight)
                    foreach (TuneItem t in unknown)
                        if (!probeInFlight.ContainsKey(t.Id)
                            && !pendingProbeIds.Contains(t.Id)) fresh.Add(t);
                if (fresh.Count > 0)
                {
                    foreach (TuneItem t in fresh) pendingProbeIds.Add(t.Id);
                    statePending = pendingProbeIds.Count;
                    QueueStateRefresh(stateSeq, fresh);
                }
            }
        }

        // 该勾选状态与当前优化状态一致、点优化不会执行任何动作。
        // 慢探测项状态未知时返回 false（保守保留 pending）。
        bool IsNoOpCheck(TuneItem t, bool check)
        {
            if (t.Entries.Count == 0 && t.StateProbe == null)
            {
                // 一次性动作：勾选=执行；取消勾选仅当本次已执行且
                // 有恢复命令时才是变更。
                if (check) return false;
                bool appliedCmd;
                lock (appliedCommandIds) appliedCmd = appliedCommandIds.Contains(t.Id);
                return !(t.CommandRestore != null && appliedCmd);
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
            bool slow = CmdState.IsSlow(t);
            lock (knownStates)
            {
                if (knownStates.TryGetValue(t.Id, out state))
                {
                    // 注册表项缓存超 3 秒重读（与 RebuildList 同口径）：
                    // 页面开着时在系统设置里改了状态，旧缓存不能让
                    // 优化预跳过误报「已全部优化」。慢项不在 UI 线程
                    // 同步探，缓存新鲜度由调用方按 KnownStateAgeMs 判。
                    if (slow) return true;
                    DateTime at;
                    if (knownStateAt.TryGetValue(t.Id, out at)
                        && (DateTime.Now - at).TotalMilliseconds <= 3000)
                        return true;
                }
            }
            if (slow) { state = null; return false; }
            try { state = Reg.State(t); }
            catch { state = "未知"; return true; }
            lock (knownStates)
            {
                knownStates[t.Id] = state;
                knownStateAt[t.Id] = DateTime.Now;
            }
            return true;
        }

        // 已知状态缓存年龄（毫秒），无缓存返回 -1。
        double KnownStateAgeMs(TuneItem t)
        {
            lock (knownStates)
            {
                DateTime at;
                if (!knownStates.ContainsKey(t.Id)
                    || !knownStateAt.TryGetValue(t.Id, out at)) return -1;
                return (DateTime.Now - at).TotalMilliseconds;
            }
        }

        // 当前窗口勾选项：只认当前列表里实际勾着的行（全局搜索时
        // 列表即搜索结果，可跨模块；非搜索时再按模块兜底过滤）。
        // 优化/还原/待应用计数都以此为准，跨页 pending 残留、
        // 被搜索过滤隐藏的勾选一律不带入执行。
        List<TuneItem> CurrentWindowCheckedItems()
        {
            List<TuneItem> items = new List<TuneItem>();
            if (list == null || list.IsDisposed) return items;
            bool globalSearch = GlobalSearchActive();
            HashSet<string> seen = new HashSet<string>();
            foreach (ListViewItem li in list.Items)
            {
                TuneItem t = li.Tag as TuneItem;
                if (t == null || !li.Checked) continue;
                if (!globalSearch && t.Module != currentModule) continue;
                if (seen.Add(t.Id)) items.Add(t);
            }
            return items;
        }

        // 待应用数只算当前窗口勾选里真正会执行的变更。
        int PendingCountForCurrentWindow()
        {
            int n = 0;
            foreach (TuneItem t in CurrentWindowCheckedItems())
            {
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

        // 已勾选=当前列表实际勾着的行数（含已优化项）；待应用=
        // 当前窗口勾选且点「优化」真会执行的项数（见
        // PendingCountForCurrentWindow）。随重建/慢探测回填/勾选更新。
        void UpdatePendingLabel()
        {
            if (detailLabel == null || detailLabel.IsDisposed) return;
            // 单遍同时数勾选数与待优化数（口径不变），不再三遍扫表
            int n = 0, pending = 0;
            if (list != null && !list.IsDisposed)
            {
                bool globalSearch = GlobalSearchActive();
                HashSet<string> seen = new HashSet<string>();
                foreach (ListViewItem li in list.Items)
                {
                    TuneItem t = li.Tag as TuneItem;
                    if (t == null || !li.Checked) continue;
                    n++;
                    if (!globalSearch && t.Module != currentModule) continue;
                    if (!seen.Add(t.Id)) continue;
                    string reason;
                    if (!Reg.Applicable(t, out reason)) continue;
                    if (IsNoOpCheck(t, true)) continue;
                    pending++;
                }
            }
            string pendingText = n == 0 && pending == 0
                ? "当前窗口未勾选任何项。勾选后点「优化」只优化勾选项；未勾选不还原，恢复默认勾选后点「还原」。"
                : "已勾选 " + n + " 项，待优化 " + pending + " 项，点「优化」只执行勾选项。";
            if (detailLabel.Text != pendingText) detailLabel.Text = pendingText;
        }

        void ApplyPreset(string key)
        {
            int gen;
            if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
            string moduleAtStart = currentModule;
            List<TuneItem> candidates = new List<TuneItem>();
            foreach (TuneItem t in allItems)
            {
                if (t.Module != moduleAtStart) continue;
                string reason;
                if (!Reg.Applicable(t, out reason)) continue;
                if (t.Presets != null && ("," + t.Presets + ",").IndexOf("," + key + ",") >= 0)
                    candidates.Add(t);
            }
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "正在检测当前状态…";
            ComputeStatesAsync(candidates, gen, delegate(Dictionary<string, string> states)
            {
                // 代次/模块/applying 任一不符：放弃本次预设，不动勾选。
                if (!IsCurrentOperation(gen) || currentModule != moduleAtStart
                    || applying)
                { EndOperation(gen); return; }
                // 预设只勾选，绝不取消/还原其它已优化项。
                List<TuneItem> items = new List<TuneItem>();
                foreach (TuneItem t in candidates)
                {
                    string st;
                    if (!states.TryGetValue(t.Id, out st) || st != "已优化")
                        items.Add(t);
                }
                EndOperation(gen);
                if (candidates.Count == 0)
                {
                    UpdatePendingLabel();
                    MessageBox.Show("当前系统没有适用的预设项目。", "WinTune");
                    return;
                }
                if (items.Count == 0)
                {
                    UpdatePendingLabel();
                    MessageBox.Show("预设项目都已开启。", "WinTune");
                    return;
                }
                foreach (TuneItem t in items)
                { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; }
                RebuildList();
                if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = "已勾选预设，当前窗口已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「优化」生效。";
            });
        }

        // 点分类组标题行：勾选该组全部项目，再点取消该组全部勾选。
        // 组标题区位于该组首项上方、上一组末项下方；空白区点击不处理。
        void ToggleGroupAt(Point pt)
        {
            if (list == null || list.IsDisposed) return;
            ListViewGroup target = null;
            // 列头区不算首组标题：点列头不得误切换首组勾选。
            int prevBottom = list.Font.Height + 8;
            if (pt.Y < prevBottom) return;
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
            bool wasRebuilding = rebuilding;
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
            finally { list.EndUpdate(); rebuilding = wasRebuilding; }
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = check
                    ? "已勾选「" + target.Header + "」组，当前窗口已勾选 " + CheckedCountForCurrentWindow()
                        + " 项（只勾选，未优化）。确认后点「优化」生效。"
                    : "已取消勾选「" + target.Header + "」组 " + applicable
                        + " 项（只清勾选，不还原已优化项）。";
        }

        void CheckAllVisible(bool check)
        {
            if (list == null || list.IsDisposed) return;
            bool wasRebuilding = rebuilding;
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
                    if (was != check) li.Checked = check;
                    if (check)
                    { bulkClearedIds.Remove(t.Id); pendingChecks[t.Id] = true; if (!was) n++; }
                    else
                    { pendingChecks.Remove(t.Id); bulkClearedIds.Add(t.Id); if (was) n++; }
                }
            }
            finally { list.EndUpdate(); rebuilding = wasRebuilding; }
            // 勾选不改变已优化计数，不重扫全表 UpdateCount
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = check
                    ? "已全选勾选当前窗口，已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「优化」生效。"
                    : "已取消当前窗口勾选 " + n + " 项（只清勾选，不还原已优化项）。当前已勾选 "
                        + CheckedCountForCurrentWindow() + " 项。";
        }

        void CheckRecommended()
        {
            if (list == null || list.IsDisposed) return;
            // 推荐只勾选，绝不取消/还原其它已优化项。
            int n = 0, cleared = 0;
            HashSet<string> recIds = new HashSet<string>();
            foreach (ListViewItem li in list.Items)
            {
                TuneItem t = li.Tag as TuneItem;
                if (t == null) continue;
                string reason;
                if (!Reg.Applicable(t, out reason))
                {
                    // 推荐后不适用项必须未勾选且不留 pending，
                    // 否则点优化整批被不适用拦截。
                    pendingChecks.Remove(t.Id);
                    continue;
                }
                bool rec = t.Risk == RiskLevel.Safe
                    || (t.Presets != null && ("," + t.Presets + ",").IndexOf(",conservative,") >= 0);
                if (t.Risk == RiskLevel.Caution) rec = false;
                // 不可逆项、一次性动作不算推荐优化；状态型命令项
                // （有探测）与注册表项一样可推荐
                if (t.Irreversible) rec = false;
                if (t.Entries.Count == 0 && t.StateProbe == null) rec = false;
                if (rec)
                {
                    recIds.Add(t.Id);
                    bool pendingVal;
                    bool wasChecked = pendingChecks.TryGetValue(t.Id, out pendingVal)
                        ? pendingVal : li.Checked;
                    bulkClearedIds.Remove(t.Id);
                    pendingChecks[t.Id] = true;
                    if (!wasChecked) n++;
                }
                else
                {
                    // 推荐 = 当前窗口只勾推荐项：手动勾的非推荐项清掉，
                    // 只清勾选不进待应用队列，不还原已优化项
                    bool pv;
                    bool wasChecked = pendingChecks.TryGetValue(t.Id, out pv) ? pv : li.Checked;
                    pendingChecks.Remove(t.Id);
                    bulkClearedIds.Add(t.Id);
                    if (wasChecked) cleared++;
                }
            }
            // 原地勾选，不全量重建重探
            bool wasRebuilding = rebuilding;
            rebuilding = true;
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem li in list.Items)
                {
                    TuneItem t = li.Tag as TuneItem;
                    if (t != null && li.Checked != recIds.Contains(t.Id))
                        li.Checked = recIds.Contains(t.Id);
                }
            }
            finally { list.EndUpdate(); rebuilding = wasRebuilding; }
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "已勾选当前窗口推荐优化（新增 " + n + " 项，清掉手动勾选 " + cleared + " 项），已勾选 " + CheckedCountForCurrentWindow() + " 项（只勾选，未优化）。确认后点「优化」生效。";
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

        // ApplyItemsAsync 结果：Ran=false 表示未执行（拦截/取消/过期），
        // Detail 为成功摘要（调用方重建后显示），Error 为批处理异常。
        class ApplyResult
        {
            public bool Ran;
            public string Detail;
            public string Error;
            public int Skipped; // 已优化/已是默认自动跳过数
            public int Ok; // 实际执行成功数（跳过不算），>0 才自动重载资源管理器
            public bool NeedReboot, NeedLogoff, NeedExplorer;
        }

        // 「还原」：只还原当前窗口勾选的项，恢复默认；已是默认的
        // 自动跳过（ApplyItemsAsync 按应用前状态判定）。注册表项写默认值，命令项跑恢复命令；无恢复命令
        // 的一次性动作跳过并说明。执行前弹确认清单，成功项清 pending。
        void RestoreChecked()
        {
            if (list == null || list.IsDisposed) return;
            List<TuneItem> items = new List<TuneItem>();
            int checkedCount = 0, skipped = 0;
            foreach (TuneItem t in CurrentWindowCheckedItems())
            {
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
            int gen;
            if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
            List<string> succeeded = new List<string>();
            ApplyItemsAsync(items, true, true, false, succeeded, gen, false,
                delegate(ApplyResult r)
                {
                    EndOperation(gen);
                    if (r.Error != null)
                        MessageBox.Show("还原过程中发生异常，未成功项的勾选已保留，可重试。\n"
                            + r.Error, "WinTune",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    if (!r.Ran) return;
                    foreach (string id in succeeded)
                    {
                        pendingChecks.Remove(id);
                        bulkClearedIds.Remove(id);
                    }
                    RebuildList();
                    if (detailLabel != null && !detailLabel.IsDisposed
                        && succeeded.Count == items.Count)
                        detailLabel.Text = "还原完成：成功 "
                            + (succeeded.Count - r.Skipped) + " 项"
                            + (r.Skipped > 0 ? "，跳过已是默认 " + r.Skipped + " 项" : "")
                            + (skipped > 0 ? "，跳过不可还原 " + skipped + " 项" : "")
                            + "。";
                    else if (r.Detail != null
                        && detailLabel != null && !detailLabel.IsDisposed)
                        detailLabel.Text = r.Detail;
                });
        }

        void ApplyPending()
        {
            int gen;
            if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
            List<TuneItem> toOptimize = new List<TuneItem>();
            int preSkipped = 0; // 已知已优化，自动跳过不重复执行
            List<string> doneKeys = new List<string>();
            // 只执行当前窗口实际勾选的项：跨页 pending 残留、
            // 搜索过滤隐藏项都不带入（全局搜索列表本身可跨模块）。
            int checkedApplicable = 0;
            foreach (TuneItem t in CurrentWindowCheckedItems())
            {
                string appReason;
                if (!Reg.Applicable(t, out appReason))
                {
                    pendingChecks.Remove(t.Id);
                    continue;
                }
                checkedApplicable++;
                doneKeys.Add(t.Id);
                if (t.Entries.Count == 0 && t.StateProbe == null)
                {
                    toOptimize.Add(t); // 一次性动作：勾选 = 执行
                    continue;
                }
                // 状态型项（注册表/命令）：勾选且未优化才执行。
                // 慢探测状态未知时不阻塞 UI 同步探，按勾选执行，
                // Verify 回读兜底。取消勾选不还原，还原只走
                // 「还原」按钮作用于勾选项。
                // 预跳过只认新鲜状态：注册表项 TryKnownState 已按
                // 3 秒重读；慢项缓存超 30 秒不预跳过，交
                // ApplyItemsAsync 后台复检后跳过，避免页面开着时
                // 外部改了状态仍误报「已全部优化」。
                string curState;
                bool knownState = TryKnownState(t, out curState);
                double ageMs = KnownStateAgeMs(t);
                bool fresh = ageMs >= 0 && ageMs <= 30000;
                if (!knownState || curState != "已优化" || !fresh)
                    toOptimize.Add(t);
                else preSkipped++;
            }
            if (toOptimize.Count == 0)
            {
                foreach (string k in doneKeys)
                {
                    pendingChecks.Remove(k);
                    // bulkCleared 只清本批处理过的项，其它页/未处理项
                    // 的批量取消状态保留，不自动重新勾选。
                    bulkClearedIds.Remove(k);
                }
                EndOperation(gen);
                RebuildList();
                if (detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = checkedApplicable == 0
                        ? "当前窗口未勾选任何项。勾选后点「优化」只优化勾选项。"
                        : preSkipped > 0
                        ? "勾选项已全部优化，自动跳过 " + preSkipped + " 项，无需重复执行。"
                        : "当前窗口勾选状态与优化状态一致，无需应用。";
                return;
            }
            // 不适用硬拦截：整批不执行，pending 保留。
            List<TuneItem> all = toOptimize;
            List<TuneItem> bad = InapplicableItems(all);
            if (bad.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("以下项目不适用当前系统，已整批拦截、未执行：");
                foreach (TuneItem t in bad) sb.AppendLine("· " + t.Name);
                Logger.Log("应用被不适用项拦截 " + bad.Count + " 项");
                EndOperation(gen);
                MessageBox.Show(sb.ToString(), "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 含谨慎/不可逆项：合并预览确认一次，取消不执行、pending 保留。
            if (NeedsConfirm(all))
            {
                StringBuilder pv = new StringBuilder();
                pv.AppendLine("将优化，共 " + toOptimize.Count + " 项：");
                AppendConfirmItems(pv, toOptimize);
                pv.AppendLine();
                pv.AppendLine("包含「谨慎」或「不可逆」项，请确认已了解其说明。");
                pv.AppendLine("应用前自动备份，失败项自动回滚。确定继续？");
                if (!ConfirmList("确认应用", pv.ToString()))
                {
                    Logger.Log("用户取消应用（谨慎/不可逆确认）");
                    EndOperation(gen);
                    return;
                }
            }
            HashSet<string> actionable = new HashSet<string>();
            foreach (TuneItem t in all) actionable.Add(t.Id);
            List<string> succeeded = new List<string>();
            StringBuilder detail = new StringBuilder();
            int aggOk = 0;
            bool aggReboot = false, aggLogoff = false, aggExplorer = false;
            Action<bool, string> finish = delegate(bool completed, string error)
            {
                SetApplying(false);
                // 只清已成功项；全部执行完才连无操作项一起清。
                // 取消/拦截/异常/失败项的 pending 一律保留。
                foreach (string id in succeeded) pendingChecks.Remove(id);
                if (completed)
                {
                    foreach (string k in doneKeys)
                    {
                        if (!actionable.Contains(k)) pendingChecks.Remove(k);
                        bulkClearedIds.Remove(k);
                    }
                }
                EndOperation(gen);
                RebuildList();
                if (preSkipped > 0 && completed)
                {
                    if (detail.Length > 0) detail.Append(" ");
                    detail.Append("另自动跳过已优化 " + preSkipped + " 项。");
                }
                if (detail.Length > 0
                    && detailLabel != null && !detailLabel.IsDisposed)
                    detailLabel.Text = detail.ToString();
                if (error != null)
                    MessageBox.Show("应用过程中发生异常，未成功项的勾选已保留，可重试。\n"
                        + error, "WinTune",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                // 全部结束后自动重载一次资源管理器，
                // 不弹注销/重启询问（退出时统一问）。
                if (aggOk > 0)
                    AfterApplyCompleted(aggReboot, aggLogoff, aggExplorer, false);
            };
            ApplyItemsAsync(toOptimize, false, false, true,
                succeeded, gen, true, delegate(ApplyResult r)
                {
                    aggOk += r.Ok;
                    aggReboot |= r.NeedReboot;
                    aggLogoff |= r.NeedLogoff;
                    aggExplorer |= r.NeedExplorer;
                    if (r.Detail != null)
                    {
                        if (detail.Length > 0) detail.Append(" ");
                        detail.Append(r.Detail);
                    }
                    if (r.Error != null) { finish(false, r.Error); return; }
                    if (!r.Ran) { finish(false, null); return; }
                    finish(true, null);
                });
        }

        void SaveProfile()
        {
            int gen;
            if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
            string moduleAtStart = currentModule;
            List<TuneItem> candidates = new List<TuneItem>();
            foreach (TuneItem t in allItems)
                if (t.Entries.Count > 0 || t.StateProbe != null) candidates.Add(t);
            if (detailLabel != null && !detailLabel.IsDisposed)
                detailLabel.Text = "正在检测全部项目状态…";
            ComputeStatesAsync(candidates, gen, delegate(Dictionary<string, string> states)
            {
                if (!IsCurrentOperation(gen) || currentModule != moduleAtStart
                    || applying)
                { EndOperation(gen); return; }
                // checkedIds 局部化：并发/过期回调不污染共享集合。
                List<string> checkedIds = new List<string>();
                int unknownCount = 0;
                foreach (TuneItem t in candidates)
                {
                    string st;
                    if (!states.TryGetValue(t.Id, out st) || st == "未知")
                        unknownCount++;
                    else if (st == "已优化")
                        checkedIds.Add(t.Id);
                }
                if (checkedIds.Count == 0)
                {
                    EndOperation(gen);
                    UpdatePendingLabel();
                    MessageBox.Show(unknownCount > 0
                        ? "有 " + unknownCount + " 项状态未能检测，未保存配置，请稍后重试。"
                        : "当前没有已开启的项目可保存。", "WinTune");
                    return;
                }
                try
                {
                    using (SaveFileDialog d = new SaveFileDialog())
                    {
                        d.Filter = "WinTune 配置 (*.json)|*.json";
                        d.InitialDirectory = AppPaths.ConfigDir;
                        d.FileName = "我的配置.json";
                        if (d.ShowDialog() != DialogResult.OK) return;
                        Profile.Save(d.FileName,
                            Path.GetFileNameWithoutExtension(d.FileName), checkedIds);
                        Logger.Log("保存配置 " + d.FileName + "（" + checkedIds.Count + " 项）");
                        MessageBox.Show(unknownCount > 0
                            ? "配置已保存（" + checkedIds.Count + " 项）；另有 "
                                + unknownCount + " 项状态未能检测，未包含在配置中。"
                            : "配置已保存。", "WinTune");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("保存配置失败: " + ex);
                    MessageBox.Show("保存配置失败：" + ex.Message, "WinTune",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    EndOperation(gen);
                    UpdatePendingLabel();
                }
            });
        }

        void LoadProfile()
        {
            int gen;
            if (!TryBeginOperation(out gen)) { NotifyBusy(); return; }
            string moduleAtStart = currentModule;
            try
            {
                List<TuneItem> candidates = new List<TuneItem>();
                string profileName = null;
                int skippedCount = 0;
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Filter = "WinTune 配置 (*.json)|*.json";
                    d.InitialDirectory = AppPaths.ConfigDir;
                    if (d.ShowDialog() != DialogResult.OK)
                    { EndOperation(gen); return; }
                    List<string> ids = Profile.Load(d.FileName);
                    // checkedIds 局部化并去重，不用共享字段。
                    HashSet<string> checkedIds = new HashSet<string>();
                    int skipped = 0;
                    foreach (string id in ids)
                    {
                        TuneItem t;
                        string reason;
                        if (byId.TryGetValue(id, out t)
                            && Reg.Applicable(t, out reason)) checkedIds.Add(id);
                        else skipped++;
                    }
                    Logger.Log("导入配置 " + d.FileName + "，" + checkedIds.Count
                        + " 项，跳过不适用 " + skipped + " 项");
                    foreach (string id in checkedIds)
                    {
                        TuneItem t;
                        if (byId.TryGetValue(id, out t)
                            && (t.Entries.Count > 0 || t.StateProbe != null))
                            candidates.Add(t);
                    }
                    profileName = Path.GetFileName(d.FileName);
                    skippedCount = skipped;
                }
                ComputeStatesAsync(candidates, gen,
                    delegate(Dictionary<string, string> states)
                {
                    if (!IsCurrentOperation(gen)
                        || currentModule != moduleAtStart || applying)
                    { EndOperation(gen); return; }
                    List<TuneItem> items = new List<TuneItem>();
                    foreach (TuneItem t in candidates)
                    {
                        string st;
                        if (!states.TryGetValue(t.Id, out st) || st != "已优化")
                            items.Add(t);
                    }
                    if (items.Count == 0)
                    {
                        EndOperation(gen);
                        MessageBox.Show(candidates.Count == 0
                            ? "配置中没有适用于当前系统的可优化项目（跳过 "
                                + skippedCount + " 项）。"
                            : "配置项目都已开启。", "WinTune");
                        return;
                    }
                    StringBuilder pv = new StringBuilder();
                    pv.AppendLine("导入配置：" + profileName);
                    pv.AppendLine("将优化 " + items.Count + " 项（跳过不适用/未知 "
                        + skippedCount + " 项，已开启的不重复执行）：");
                    pv.AppendLine();
                    AppendConfirmItems(pv, items);
                    if (NeedsConfirm(items))
                        pv.AppendLine("\n包含「谨慎」或「不可逆」项，请确认已了解其说明。");
                    pv.AppendLine("\n应用前自动备份，失败项自动回滚。确定导入并应用？");
                    if (!ConfirmList("导入配置预览", pv.ToString()))
                    {
                        Logger.Log("用户取消导入配置");
                        EndOperation(gen);
                        return;
                    }
                    ApplyItemsAsync(items, false, false, true, null, gen, false,
                        delegate(ApplyResult r)
                        {
                            EndOperation(gen);
                            if (r.Error != null)
                                MessageBox.Show("应用过程中发生异常，可重试。\n"
                                    + r.Error, "WinTune",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            if (!r.Ran) return;
                            RebuildList();
                            if (r.Detail != null
                                && detailLabel != null && !detailLabel.IsDisposed)
                                detailLabel.Text = r.Detail;
                        });
                });
            }
            catch (Exception ex)
            {
                EndOperation(gen);
                Logger.Log("导入配置失败: " + ex);
                MessageBox.Show("导入配置失败：" + ex.Message, "WinTune",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void ShowDetail(TuneItem t)
        {
            // 详情探测（状态/当前值/注册表回读）可能起进程/WMI：
            // 后台采集、弹窗先显示「读取中…」，双击不冻主窗。
            ShowTextDialogAsync("项目详情", delegate
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine(t.Name);
                sb.AppendLine();
                sb.AppendLine("分类：" + (t.Category ?? "") + "　风险：" + t.RiskText
                    + "　适用：" + t.OsText + "　生效：" + t.EffectText);
                sb.AppendLine("当前状态：" + DisplayState(Reg.State(t)));
                string probeDetail = CmdState.Detail(t);
                if (probeDetail != null) sb.AppendLine("检测当前值：" + probeDetail);
                else if (t.Entries.Count == 0)
                    sb.AppendLine("一次性动作：勾选后点「优化」执行一次，无持续状态可检测。");
                sb.AppendLine();
                sb.AppendLine(t.Description);
                sb.AppendLine();
                if (t.Entries.Count > 0) sb.AppendLine("注册表明细（优化值 / 默认值）：");
                foreach (RegEntry e in t.Entries)
                {
                    string cur = null;
                    try { cur = Reg.Read(e); } catch { }
                    sb.AppendLine((e.Hive ?? "") + "\\" + (e.Path ?? ""));
                    sb.AppendLine("  " + (string.IsNullOrEmpty(e.Name) ? "(默认)" : e.Name)
                        + " [" + e.Kind + "] 当前=" + (cur ?? "<无>")
                        + " 优化=" + (e.Optimized ?? "<删除>")
                        + " 默认=" + (e.Default ?? "<无>"));
                }
                if (!string.IsNullOrEmpty(t.Command))
                    sb.AppendLine("执行命令：" + t.Command);
                return sb.ToString();
            });
        }

        bool ConfirmList(string title, string text)
        {
            using (Form f = new Form())
            {
                f.Text = title; f.Width = 720; f.Height = 560;
                f.MinimumSize = new Size(420, 320);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Vertical;
                tb.Dock = DockStyle.Fill;
                tb.Text = text;
                f.Controls.Add(tb);
                Panel foot = new Panel(); foot.Dock = DockStyle.Bottom; foot.Height = 52;
                Button ok = MakeButton("确定", 0, 10);
                ok.BackColor = MintTheme.PrimaryMarker;
                ok.DialogResult = DialogResult.Yes;
                Button cancel = MakeButton("取消", 0, 10);
                cancel.DialogResult = DialogResult.No;
                foot.Controls.Add(ok); foot.Controls.Add(cancel);
                Action layoutFoot = delegate
                {
                    int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(foot, y, 12, ok, cancel);
                };
                layoutFoot = DedupLayout(layoutFoot, foot);
                foot.Resize += delegate { layoutFoot(); };
                layoutFoot();
                f.Controls.Add(foot);
                f.AcceptButton = ok; f.CancelButton = cancel;
                MintTheme.Apply(f);
                return f.ShowDialog(this) == DialogResult.Yes;
            }
        }

        // 优化/还原完成（有实际成功改动才调用）：自动重新加载
        // 资源管理器让桌面/任务栏/右键等立即刷新，不再弹注销/
        // 重启询问；只记标记，退出软件时统一询问是否重启。
        // needExplorer 保留参数供调用方聚合：按用户定版，
        // 所有优化/还原完成后一律自动重载资源管理器。
        void AfterApplyCompleted(bool needReboot, bool needLogoff,
            bool needExplorer, bool restoreToDefault)
        {
            string reason = needReboot ? "部分项目重启后生效。"
                : needLogoff ? "部分项目注销后生效（重启也可以）。"
                : (restoreToDefault ? "还原完成。" : "优化完成。")
                    + "部分设置重启后完全生效。";
            MarkRestartPending(reason);
            RestartExplorer();
        }

        // 批处理异步版：确认/拦截在 UI 线程，备份/探测/逐项执行/
        // 回滚/对比文件全在后台线程，进度经 BeginInvoke 节流回 UI，
        // 不再 DoEvents 泵消息。调用方须已持有 busy 代次 gen；
        // keepApplying=true 时批间保持 applying（多批串行用），
        // 完成回调在 UI 线程执行且只回调一次。重建由调用方统一做
        // 一次，本方法不再自行 RebuildList。
        void ApplyItemsAsync(List<TuneItem> items, bool restoreToDefault,
            bool preview, bool alreadyConfirmed, List<string> succeededIds,
            int gen, bool keepApplying, Action<ApplyResult> done)
        {
            ApplyResult early = new ApplyResult();
            if (items.Count == 0) { early.Ran = true; done(early); return; }
            if (!IsCurrentOperation(gen) || (applying && !keepApplying))
            { done(early); return; }

            // Precheck 不适用硬拦截：整批不执行。
            List<TuneItem> bad = InapplicableItems(items);
            if (bad.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("以下项目不适用当前系统，已整批拦截、未执行：");
                foreach (TuneItem t in bad) sb.AppendLine("· " + t.Name);
                Logger.Log("应用被不适用项拦截 " + bad.Count + " 项");
                MessageBox.Show(sb.ToString(), "WinTune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                done(early);
                return;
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
                    done(early);
                    return;
                }
            }

            StringBuilder pv = new StringBuilder();
            pv.AppendLine((restoreToDefault ? "将还原（恢复默认）" : "将优化") + "，共 " + items.Count + " 项：");
            pv.AppendLine();
            bool hasCaution = false, hasIrreversible = false;
            bool needExplorer = false, needReboot = false, needLogoff = false;
            foreach (TuneItem t in items)
            {
                if (t.Risk == RiskLevel.Caution) hasCaution = true;
                if (t.Irreversible) hasIrreversible = true;
                if (t.Effect == EffectKind.Explorer) needExplorer = true;
                if (t.Effect == EffectKind.Reboot) needReboot = true;
                if (t.Effect == EffectKind.Logoff) needLogoff = true;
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
                    done(early);
                    return;
                }
            }
            if (!IsCurrentOperation(gen)) { done(early); return; }

            if (!Reg.Sys.IsAdmin)
                MessageBox.Show("当前不是管理员权限，系统级项目可能失败。建议右键以管理员身份运行。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);

            SetApplying(true);
            MintProgressBar prog = progress;
            if (prog != null && !prog.IsDisposed)
            {
                prog.Minimum = 0; prog.Maximum = items.Count; prog.Value = 0;
            }
            // 进度节流：最多约每 100ms 投递一次，最后一项必投递。
            int[] lastReportTick = new int[] { 0 };
            Action<int> reportProgress = delegate(int doneCount)
            {
                int now = Environment.TickCount;
                if (doneCount < items.Count
                    && now - lastReportTick[0] < 100) return;
                lastReportTick[0] = now;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (prog != null && !prog.IsDisposed)
                            prog.Value = Math.Min(doneCount, prog.Maximum);
                    });
                }
                catch { }
            };

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                ApplyResult result = new ApplyResult();
                string failMessage = null;
                bool batchStarted = false;
                int okCount = 0, failCount = 0, skippedCount = 0;
                try
                {
                    List<BackupRecord> recs = Backup.Capture(items);
                    string backupFile = Backup.NewBackupFile(restoreToDefault ? "restore" : "apply");
                    Backup.Save(recs, backupFile, restoreToDefault ? "还原前备份" : "应用前备份");
                    Backup.Save(recs, AppPaths.JournalFile, "事务日志");
                    Logger.Log((restoreToDefault ? "开始禁用 " : "开始开启 ") + items.Count + " 项，备份 " + backupFile);

                    // 应用前状态并行探测（慢项同源去重）：后台等待 +
                    // 信号量限流 + 总超时。超时只影响对比文本的
                    // 「优化前」列记为未知，不死等、不阻塞批处理；
                    // 迟到结果只写已弃用的局部字典，不污染界面。
                    Dictionary<string, string> beforeRaw =
                        new Dictionary<string, string>();
                    {
                        int[] left = new int[] { items.Count };
                        long deadlineTicks = DateTime.UtcNow.Ticks
                            + 60L * TimeSpan.TicksPerSecond;
                        using (System.Threading.ManualResetEvent waitDone =
                            new System.Threading.ManualResetEvent(items.Count == 0))
                        {
                            foreach (TuneItem item in items)
                            {
                                TuneItem bt = item;
                                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                                {
                                    string st = "未知（探测超时）";
                                    bool acquired = false;
                                    try
                                    {
                                        long remainMs = (deadlineTicks
                                            - DateTime.UtcNow.Ticks)
                                            / TimeSpan.TicksPerMillisecond;
                                        if (remainMs > 0)
                                            acquired = ProbeSemaphore.WaitOne(
                                                (int)Math.Min(remainMs, 60000L));
                                        if (acquired)
                                        {
                                            try { st = Reg.State(bt); }
                                            catch { st = "可执行"; }
                                        }
                                    }
                                    finally
                                    {
                                        if (acquired) ProbeSemaphore.Release();
                                    }
                                    lock (beforeRaw) beforeRaw[bt.Id] = st;
                                    if (System.Threading.Interlocked.Decrement(ref left[0]) == 0)
                                    {
                                        try { waitDone.Set(); } catch { }
                                    }
                                });
                            }
                            waitDone.WaitOne(60000);
                        }
                    }
                    Dictionary<string, string> before =
                        new Dictionary<string, string>();
                    lock (beforeRaw)
                        foreach (KeyValuePair<string, string> kv in beforeRaw)
                            before[kv.Key] = kv.Value;
                    foreach (TuneItem t in items)
                        if (!before.ContainsKey(t.Id))
                            before[t.Id] = "未知（探测超时）";

                    List<string> compare = new List<string>();
                    int rollbackFail = 0, rolledBack = 0, irreversibleFail = 0;
                    bool execNeedReboot = false, execNeedLogoff = false, execNeedExplorer = false;
                    List<BackupRecord> journalRetry = new List<BackupRecord>();
                    batchStarted = true;
                    int doneCount = 0;
                    foreach (TuneItem t in items)
                    {
                        string itemResult;
                        // 已优化/已是默认自动跳过不重复执行（一次性动作除外：
                        // 无注册表条目且无状态探测的勾选即执行）。
                        bool oneShot = t.Entries.Count == 0 && t.StateProbe == null;
                        string beforeState = before[t.Id];
                        // 应用前探测超时/异常记未知时，执行前在后台线程
                        // 再探一次：已优化/已是默认仍自动跳过，不因
                        // 探测超时重复执行命令项。
                        if (!oneShot && (beforeState == null
                            || beforeState.StartsWith("未知")))
                        {
                            try { beforeState = Reg.State(t); before[t.Id] = beforeState; }
                            catch { }
                        }
                        if (!oneShot && ((!restoreToDefault && beforeState == "已优化")
                            || (restoreToDefault && beforeState == "默认")))
                        {
                            skippedCount++;
                            itemResult = restoreToDefault ? "跳过（已是默认）" : "跳过（已优化）";
                            if (succeededIds != null) succeededIds.Add(t.Id);
                            compare.Add(t.Name + "\t" + beforeState + "\t" + beforeState
                                + "\t" + itemResult);
                            Logger.Log((restoreToDefault ? "禁用 " : "开启 ") + t.Name
                                + " -> " + itemResult);
                            doneCount++;
                            reportProgress(doneCount);
                            continue;
                        }
                        if (t.Effect == EffectKind.Reboot) execNeedReboot = true;
                        else if (t.Effect == EffectKind.Logoff) execNeedLogoff = true;
                        else if (t.Effect == EffectKind.Explorer) execNeedExplorer = true;
                        try
                        {
                            foreach (string issue in TuneService.Precheck(t))
                                Logger.Log("预检 " + t.Name + "：" + issue);
                            TuneService.Apply(t, restoreToDefault);
                            string detail;
                            if (!TuneService.Verify(t, restoreToDefault, out detail))
                                throw new Exception(detail);
                            itemResult = t.Irreversible && !restoreToDefault ? "成功（不可逆，无回滚）" : "成功"; okCount++;
                            if (succeededIds != null) succeededIds.Add(t.Id);
                            if (t.Entries.Count == 0 && t.StateProbe == null && t.CommandRestore != null)
                            {
                                lock (appliedCommandIds)
                                {
                                    if (restoreToDefault) appliedCommandIds.Remove(t.Id);
                                    else appliedCommandIds.Add(t.Id);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            failCount++;
                            if (t.Irreversible)
                            {
                                irreversibleFail++;
                                itemResult = "失败（不可逆操作，无法可靠回滚）：" + ex.Message;
                            }
                            else if (t.Id == "net_ipv6_off")
                            {
                                // IPv6 两半只成一半时不回滚注册表，保留
                                // 已改的一半，重启后再补齐另一半。
                                itemResult = "失败（已改的一半保留、未回滚；请重启电脑后再点"
                                    + (restoreToDefault ? "「还原」补齐网卡绑定" : "「应用」补齐")
                                    + "）：" + ex.Message;
                            }
                            else
                            {
                                // 命令快照精确恢复 + 注册表回滚统一走
                                // TuneService.Rollback（旧实现只跑通用逆
                                // 命令，快照白抓、原静态 DNS 等恢复不了）。
                                List<BackupRecord> mine = new List<BackupRecord>();
                                foreach (BackupRecord r in recs) if (r.ItemId == t.Id) mine.Add(r);
                                int rbFail = TuneService.Rollback(t, mine);
                                InvalidateItemState(t.Id);
                                rollbackFail += rbFail;
                                if (rbFail == 0) { rolledBack++; itemResult = "失败已回滚：" + ex.Message; }
                                else
                                {
                                    journalRetry.AddRange(mine);
                                    itemResult = "失败，回滚失败 " + rbFail + " 条记录：" + ex.Message;
                                }
                            }
                            Logger.Log("失败 " + t.Name + " : " + ex.Message);
                        }
                        InvalidateItemState(t.Id);
                        string afterState;
                        try { afterState = Reg.State(t); }
                        catch { afterState = "未知"; }
                        compare.Add(t.Name + "\t" + before[t.Id] + "\t" + afterState + "\t" + itemResult);
                        Logger.Log((restoreToDefault ? "禁用 " : "开启 ") + t.Name + " -> " + itemResult);
                        doneCount++;
                        reportProgress(doneCount);
                    }
                    // journal 只保留「回滚也失败」的记录供下次启动重试。
                    bool journalKept = journalRetry.Count > 0;
                    if (!journalKept)
                    {
                        try { File.Delete(AppPaths.JournalFile); } catch { }
                    }
                    else
                    {
                        try { Backup.Save(journalRetry, AppPaths.JournalFile, "回滚失败重试"); }
                        catch (Exception ex) { Logger.Log("事务日志重写失败: " + ex.Message); }
                        Logger.Log("应用有失败（失败 " + failCount + " 项，回滚失败 " + rollbackFail
                            + " 条记录），事务日志只保留回滚失败记录");
                    }

                    string compareFile = Path.Combine(AppPaths.LogDir,
                        "对比-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                    StringBuilder csb = new StringBuilder();
                    csb.AppendLine("项目\t优化前\t优化后\t结果");
                    foreach (string c in compare) csb.AppendLine(c);
                    try { File.WriteAllText(compareFile, csb.ToString(), Encoding.UTF8); } catch { }

                    // 重启/注销提示只看实际执行的项，跳过的项不触发
                    needReboot = execNeedReboot;
                    needLogoff = execNeedLogoff;
                    needExplorer = execNeedExplorer;
                    result.Skipped = skippedCount;
                    result.Ok = okCount;
                    result.NeedReboot = needReboot;
                    result.NeedLogoff = needLogoff;
                    result.NeedExplorer = needExplorer;
                    StringBuilder msg = new StringBuilder();
                    msg.AppendLine("完成：成功 " + okCount + " 项，失败 " + failCount + " 项"
                        + (skippedCount > 0
                            ? "，跳过" + (restoreToDefault ? "已是默认 " : "已优化 ")
                                + skippedCount + " 项" : "") + "。");
                    if (failCount > 0)
                        msg.AppendLine("其中已回滚 " + rolledBack + " 项，回滚失败 " + rollbackFail
                            + " 条记录，不可逆失败 " + irreversibleFail + " 项。");
                    msg.AppendLine("备份：" + backupFile);
                    msg.AppendLine("前后对比：" + compareFile);
                    if (journalKept) msg.AppendLine("事务日志已保留，下次启动可按日志回滚。");
                    if (okCount > 0) msg.AppendLine("将自动重新加载资源管理器；退出软件时会询问是否重启。");
                    if (needReboot) msg.AppendLine("部分项目重启后生效。");
                    else if (needLogoff) msg.AppendLine("部分项目注销后生效。");
                    result.Ran = true;
                    if (failCount > 0) failMessage = msg.ToString();
                    else result.Detail = "完成：成功 " + okCount + " 项"
                        + (skippedCount > 0
                            ? "，跳过" + (restoreToDefault ? "已是默认 " : "已优化 ")
                                + skippedCount + " 项" : "")
                        + (okCount > 0 ? "，将自动重新加载资源管理器，退出软件时会询问是否重启" : "")
                        + (needReboot ? "，部分项目重启后生效"
                            : needLogoff ? "，部分项目注销后生效" : "") + "。";
                }
                catch (Exception ex)
                {
                    result.Ran = batchStarted;
                    // 批中途异常也保留已成功计数：调用方据此重载
                    // Explorer/记待重启，不把已改动当没发生。
                    result.Ok = okCount;
                    result.Skipped = skippedCount;
                    result.NeedReboot = needReboot;
                    result.NeedLogoff = needLogoff;
                    result.NeedExplorer = needExplorer;
                    result.Error = ex.Message;
                    Logger.Log("应用批处理异常: " + ex);
                }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        // 应用改了状态：清这批项旧状态，调用方重建后
                        // 后台重新探测；不在此重建，避免双重 RebuildList。
                        CmdState.Invalidate();
                        stateGen++;
                        lock (knownStates)
                            foreach (TuneItem t in items)
                        { knownStates.Remove(t.Id); knownStateAt.Remove(t.Id); }
                        if (!keepApplying) SetApplying(false);
                        if (failMessage != null)
                            MessageBox.Show(failMessage, "结果",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        // 有实际成功改动就自动重载资源管理器；
                        // 全跳过/全失败不重载。多批串行（keepApplying）
                        // 由 ApplyPending 全部结束后统一重载一次。
                        if (result.Ran && result.Ok > 0 && !keepApplying)
                            AfterApplyCompleted(needReboot, needLogoff,
                                needExplorer, restoreToDefault);
                        done(result);
                    });
                }
                catch { }
            });
        }


        // ---------- 断网修复（含 HOSTS 修复） ----------
        void ShowNetFixDialog()
        {
            using (Form f = new Form())
            {
                f.Text = "断网修复";
                f.Width = 720; f.Height = 560;
                // 最小高须容纳 9 勾选项+日志+按钮行，480 时日志与
                // 按钮重叠遮挡。
                f.MinimumSize = new Size(640, 600);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9.5f, false);
                f.MinimizeBox = false; f.MaximizeBox = false;
                f.Controls.Add(MakeLabel("断网修复", 24, 16, 16, true));
                Label desc = MakeLabel("点「检测」看网络状态；勾选修复项后点「修复」。HOSTS 修复会先备份原文件到 WinTuneData 再恢复默认内容。", 24, 48, 10, false);
                desc.AutoSize = false; desc.Height = 36;
                f.Controls.Add(desc);
                string[][] steps = new string[][] {
                    new string[] { "hosts", "HOSTS 修复（备份后恢复默认，清除劫持/错误映射）", "1" },
                    new string[] { "dns", "清理 DNS 缓存并重新注册 DNS", "1" },
                    new string[] { "winsock", "重置 Winsock 目录（修复 LSP 劫持，重启生效）", "1" },
                    new string[] { "tcpip", "重置 TCP/IP 协议栈（重启生效）", "1" },
                    new string[] { "dhcp", "释放并重新获取 IP 地址（DHCP）", "1" },
                    new string[] { "arp", "清除 ARP / NetBIOS 缓存", "1" },
                    new string[] { "svc", "重启网络服务（DHCP / DNS / 网络位置感知）", "1" },
                    new string[] { "proxy", "重置代理（WinHTTP + 系统代理，代理软件用户慎选）", "0" },
                    new string[] { "fw", "重置 Windows 防火墙为默认（自定义规则会丢失，慎选）", "0" },
                };
                List<CheckBox> boxes = new List<CheckBox>();
                int y = 92;
                foreach (string[] s in steps)
                {
                    CheckBox cb = new CheckBox();
                    cb.Text = s[1]; cb.Tag = s[0];
                    cb.Checked = s[2] == "1";
                    cb.Location = new Point(24, y); cb.AutoSize = true;
                    f.Controls.Add(cb); boxes.Add(cb);
                    y += 30;
                }
                TextBox log = new TextBox();
                log.Multiline = true; log.ReadOnly = true;
                log.ScrollBars = ScrollBars.Vertical;
                log.Font = SharedFont("Consolas", 9f, false);
                log.Location = new Point(24, y + 8);
                f.Controls.Add(log);
                Button check = MakeButton("检测", 0, 0);
                Button run = MakeButton("修复", 0, 0);
                run.BackColor = MintTheme.PrimaryMarker;
                f.Controls.Add(check); f.Controls.Add(run);
                Action layout = delegate
                {
                    int cw = f.ClientSize.Width, ch = f.ClientSize.Height;
                    if (cw <= 0 || ch <= 0) return;
                    int inner = Math.Max(320, cw - 48);
                    desc.Width = inner;
                    log.Width = inner;
                    log.Height = Math.Max(40, ch - 16 - BtnH - 12 - (y + 8));
                    RightAlignButtons(24 + inner, ch - 16 - BtnH, check, run);
                };
                f.Resize += delegate { layout(); };
                bool busy = false;
                GuardDialogClose(f, delegate { return busy; },
                    delegate { log.Text += "进行中，完成后才能关闭此窗口…\r\n"; });
                check.Click += delegate
                {
                    if (busy) return;
                    if (!TryBeginLongTask("断网检测")) return;
                    busy = true; check.Enabled = false; run.Enabled = false;
                    log.Text = "检测中…\r\n";
                    Thread th = new Thread(delegate()
                    {
                        string text;
                        try { text = NetDiag.LanDiagnose() + "\r\n" + NetDiag.WanDiagnose(); }
                        catch (Exception ex) { text = "检测失败：" + ex.Message; }
                        Logger.Log("断网检测完成");
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                log.Text = text.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
                                log.SelectionStart = 0; log.ScrollToCaret();
                                busy = false; check.Enabled = true; run.Enabled = true;
                                EndLongTask();
                            });
                        }
                        catch { EndLongTaskFromWorker(); }
                    });
                    th.IsBackground = true; th.Start();
                };
                run.Click += delegate
                {
                    if (busy) return;
                    List<string> chosen = new List<string>();
                    foreach (CheckBox cb in boxes) if (cb.Checked) chosen.Add(Convert.ToString(cb.Tag));
                    if (chosen.Count == 0) { log.Text = "先勾选要执行的修复项。"; return; }
                    if (!TryBeginLongTask("断网修复")) return;
                    busy = true; check.Enabled = false; run.Enabled = false;
                    foreach (CheckBox cb in boxes) cb.Enabled = false;
                    log.Text = "修复中，网络会短暂中断…\r\n";
                    Thread th = new Thread(delegate()
                    {
                        System.Text.StringBuilder sb = new System.Text.StringBuilder();
                        Action<string> add = delegate(string line)
                        {
                            sb.AppendLine(line);
                            string snapshot = sb.ToString();
                            try { f.BeginInvoke((MethodInvoker)delegate { log.Text = snapshot; log.SelectionStart = log.Text.Length; log.ScrollToCaret(); }); } catch { }
                        };
                        int cmdOk = 0, cmdFail = 0;
                        HashSet<string> okKeys = new HashSet<string>();
                        string currentKey = null;
                        Func<string, string, bool> cmd = delegate(string name, string command)
                        {
                            string output;
                            int code = Runner.Run(command, out output, 120);
                            add((code == 0 ? "✓ " : "✗ ") + name + "（退出码 " + code + "）");
                            Logger.Log("断网修复 " + name + " 退出码 " + code);
                            if (code == 0) { cmdOk++; if (currentKey != null) okKeys.Add(currentKey); }
                            else cmdFail++;
                            return code == 0;
                        };
                        foreach (string key in chosen)
                        {
                            currentKey = key;
                            try
                            {
                                if (key == "hosts")
                                {
                                    string hostsPath = System.IO.Path.Combine(
                                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                                        @"drivers\etc\hosts");
                                    string backupDir = System.IO.Path.Combine(AppPaths.BackupDir, "HostsBackup");
                                    System.IO.Directory.CreateDirectory(backupDir);
                                    string backup = System.IO.Path.Combine(backupDir,
                                        "hosts-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak");
                                    if (System.IO.File.Exists(hostsPath))
                                    {
                                        System.IO.File.Copy(hostsPath, backup, true);
                                        add("✓ HOSTS 已备份到 " + backup);
                                    }
                                    if (System.IO.File.Exists(hostsPath))
                                    {
                                        System.IO.FileAttributes attr = System.IO.File.GetAttributes(hostsPath);
                                        if ((attr & System.IO.FileAttributes.ReadOnly) != 0)
                                            System.IO.File.SetAttributes(hostsPath, attr & ~System.IO.FileAttributes.ReadOnly);
                                    }
                                    System.IO.File.WriteAllText(hostsPath,
                                        "# Copyright (c) 1993-2009 Microsoft Corp.\r\n#\r\n"
                                        + "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.\r\n#\r\n"
                                        + "# localhost name resolution is handled within DNS itself.\r\n"
                                        + "#\t127.0.0.1       localhost\r\n#\t::1             localhost\r\n",
                                        System.Text.Encoding.ASCII);
                                    add("✓ HOSTS 已恢复默认内容");
                                    cmdOk++; okKeys.Add("hosts");
                                    Logger.Log("断网修复 HOSTS 已备份并恢复默认");
                                }
                                else if (key == "dns")
                                { cmd("清理 DNS 缓存", "ipconfig.exe /flushdns"); cmd("重新注册 DNS", "ipconfig.exe /registerdns"); }
                                else if (key == "winsock") cmd("重置 Winsock", "netsh.exe winsock reset");
                                else if (key == "tcpip") cmd("重置 TCP/IP", "netsh.exe int ip reset");
                                else if (key == "dhcp")
                                { cmd("释放 IP", "ipconfig.exe /release"); cmd("重新获取 IP", "ipconfig.exe /renew"); }
                                else if (key == "arp")
                                { cmd("清除 ARP 缓存", "arp.exe -d *"); cmd("清除 NetBIOS 缓存", "nbtstat.exe -R"); }
                                else if (key == "svc")
                                    cmd("重启网络服务",
                                        "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                                        + "$f=0; foreach($s in @('Dhcp','Dnscache','NlaSvc')){ try{ Restart-Service $s -Force -ErrorAction Stop; Write-Output ($s+' 已重启') }catch{ $f++; Write-Output ($s+' 重启失败: '+$_.Exception.Message) } }; if($f -gt 0){ exit 1 }\"");
                                else if (key == "proxy")
                                {
                                    cmd("重置 WinHTTP 代理", "netsh.exe winhttp reset proxy");
                                    cmd("关闭系统代理",
                                        "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \""
                                        + "$k='HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings'; "
                                        + "Set-ItemProperty -Path $k -Name ProxyEnable -Value 0 -ErrorAction Stop\"");
                                }
                                else if (key == "fw")
                                {
                                    // 重置前先导出全部规则备份，导出失败不重置，
                                    // 防自定义放行规则（如代理客户端）无声丢失。
                                    string fwDir = System.IO.Path.Combine(AppPaths.BackupDir, "FirewallBackup");
                                    System.IO.Directory.CreateDirectory(fwDir);
                                    string fwFile = System.IO.Path.Combine(fwDir,
                                        "firewall-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".wfw");
                                    if (cmd("备份防火墙规则", "netsh.exe advfirewall export \"" + fwFile + "\""))
                                    {
                                        add("✓ 防火墙规则已备份到 " + fwFile + "（恢复：netsh advfirewall import 该文件）");
                                        cmd("重置防火墙（清空全部自定义放行规则）", "netsh.exe advfirewall reset");
                                    }
                                    else add("✗ 防火墙规则备份失败，已取消重置");
                                }
                            }
                            catch (Exception ex) { cmdFail++; add("✗ " + key + " 失败：" + ex.Message); }
                        }
                        add(cmdFail == 0
                            ? "修复完成。重置 Winsock/TCP/IP 后建议重启电脑。"
                            : cmdOk == 0
                                ? "修复未成功：全部步骤失败，未做有效改动（可能需要管理员权限）。"
                                : "修复部分完成：成功 " + cmdOk + " 步，失败 " + cmdFail + " 步。重置 Winsock/TCP/IP 后建议重启电脑。");
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                busy = false; check.Enabled = true; run.Enabled = true;
                                foreach (CheckBox cb in boxes) cb.Enabled = true;
                                EndLongTask();
                                // 全失败不记待重启；重启理由只认实际
                                // 成功重置 Winsock/TCP/IP 的步骤。
                                if (cmdOk > 0)
                                    MarkRestartPending((okKeys.Contains("winsock") || okKeys.Contains("tcpip"))
                                            ? "断网修复完成，重置 Winsock/TCP/IP 需重启生效。"
                                            : "断网修复完成。部分修复注销或重启后完全生效。");
                            });
                        }
                        catch { EndLongTaskFromWorker(); }
                    });
                    th.IsBackground = true; th.Start();
                };
                MintTheme.Apply(f);
                layout();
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

        // 先开窗显示「读取中…」，后台采集完再填充，不冻主窗口。
        // 纳入全局 busy：采集未完成前关窗只取消回填，busy 仍持有到
        // 后台真正结束，期间应用/预设/保存/导入/另一次采集都不并发
        // （采集可能带副作用，如清 DNS 缓存）。
        void ShowTextDialogAsync(string title, Func<string> collect)
        {
            int gen;
            if (!TryBeginOperation(out gen))
            {
                NotifyBusy();
                if (detailLabel == null || detailLabel.IsDisposed)
                    MessageBox.Show("正在处理上一项操作，请等它完成后再试。", "WinTune");
                return;
            }
            int[] cancelled = new int[] { 0 };
            using (Form f = new Form())
            {
                f.Text = title; f.Width = 820; f.Height = 620;
                f.MinimumSize = new Size(420, 320);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = SharedFont(9f, false);
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both;
                tb.Dock = DockStyle.Fill;
                tb.Font = SharedFont("Consolas", 9.5f, false);
                tb.Text = "读取中…";
                f.Controls.Add(tb);
                Panel foot = new Panel(); foot.Dock = DockStyle.Bottom; foot.Height = 48;
                Button copy = MakeButton("复制全部", 0, 8);
                copy.Enabled = false; // 读取中不复制占位文本
                copy.Click += delegate
                {
                    try { Clipboard.SetText(tb.Text); }
                    catch (Exception ex)
                    {
                        MessageBox.Show("复制失败：" + ex.Message, "WinTune",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };
                Button close = MakeButton("关闭", 0, 8);
                close.Click += delegate { f.Close(); };
                foot.Controls.Add(copy); foot.Controls.Add(close);
                Action layoutFoot = delegate
                {
                    int y = Math.Max(0, (foot.ClientSize.Height - BtnH) / 2);
                    LayoutRightRow(foot, y, 12, copy, close);
                };
                layoutFoot = DedupLayout(layoutFoot, foot);
                foot.Resize += delegate { layoutFoot(); };
                layoutFoot();
                f.Controls.Add(foot);
                MintTheme.Apply(f);
                f.FormClosed += delegate
                {
                    System.Threading.Interlocked.Exchange(ref cancelled[0], 1);
                };
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string text;
                    try { text = collect(); }
                    catch (Exception ex) { text = "读取失败：" + ex.Message; }
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            EndOperation(gen);
                            if (cancelled[0] == 0 && !tb.IsDisposed)
                            {
                                tb.Text = text;
                                if (!copy.IsDisposed) copy.Enabled = true;
                            }
                        });
                    }
                    catch { }
                });
                f.ShowDialog(this);
            }
        }


        static void RunShutdown(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("shutdown.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                Logger.Log("执行 shutdown.exe " + args);
            }
            catch (Exception ex)
            {
                MessageBox.Show("执行失败：" + ex.Message + "\n请手动操作。", "WinTune");
            }
        }
        // 自动重新加载资源管理器：只杀当前会话的 explorer（不误伤
        // 其它用户/RDP 会话），等它退出再拉起；并发调用合并为一次。
        void RestartExplorer()
        {
            if (System.Threading.Interlocked.Exchange(
                    ref explorerRestarting, 1) == 1)
            {
                Logger.Log("资源管理器重载已在进行，跳过重复调用");
                return;
            }
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    int session = Process.GetCurrentProcess().SessionId;
                    bool found = false, killed = false, stillAlive = false;
                    foreach (Process proc in Process.GetProcessesByName("explorer"))
                    {
                        try
                        {
                            if (proc.SessionId == session)
                            {
                                found = true;
                                proc.Kill();
                                if (proc.WaitForExit(5000)) killed = true;
                                else stillAlive = true;
                            }
                        }
                        catch { stillAlive = true; }
                        proc.Dispose();
                    }
                    if (stillAlive && !killed)
                    {
                        // 旧 explorer 没杀掉就不拉新的，避免双 shell/
                        // 假报已重载。
                        Logger.Log("重新加载资源管理器失败: 旧进程未能结束");
                        return;
                    }
                    System.Threading.Thread.Sleep(800);
                    Process.Start("explorer.exe");
                    Logger.Log(found
                        ? "已自动重新加载资源管理器"
                        : "资源管理器未运行，已启动");
                }
                catch (Exception ex)
                { Logger.Log("重新加载资源管理器失败: " + ex.Message); }
                finally
                {
                    System.Threading.Interlocked.Exchange(
                        ref explorerRestarting, 0);
                }
            });
        }
    }
}
