using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinTune
{
    // 薄荷绿主题，配色取自 CF-DoH-UI；浅色/深色跟随系统 AppsUseLightTheme。
    static class MintTheme
    {
        public static bool Dark;
        // 旧代码用这两个 BackColor 标记主按钮/危险按钮，主题据此画渐变。
        public static readonly Color PrimaryMarker = Color.FromArgb(0, 120, 110);
        public static readonly Color DangerMarker = Color.FromArgb(200, 60, 0);

        static Color Hex(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static Color Salt { get { return Hex(Dark ? 0x07231D : 0xF4FBF8); } }
        public static Color Mint50 { get { return Hex(Dark ? 0x0A2E26 : 0xE6F7F0); } }
        public static Color Mint100 { get { return Hex(Dark ? 0x0E3D31 : 0xCDEEDD); } }
        public static Color Mint300 { get { return Hex(Dark ? 0x2F8A6D : 0x8FD8BD); } }
        public static Color Mint500 { get { return Hex(Dark ? 0x4FD3A5 : 0x3DBB8F); } }
        public static Color Teal700 { get { return Hex(Dark ? 0x7FE3C3 : 0x14705C); } }
        public static Color Teal900 { get { return Hex(Dark ? 0xD9FFF1 : 0x0B3D34); } }
        public static Color Ink { get { return Hex(Dark ? 0xE2FFF4 : 0x173F36); } }
        public static Color Muted { get { return Hex(Dark ? 0x93C4B2 : 0x5B8578); } }
        public static Color Card { get { return Hex(Dark ? 0x0A2E26 : 0xF7FCF9); } }
        public static Color Border { get { return Hex(Dark ? 0x1E4A3E : 0xBFE6D6); } }
        public static Color Danger { get { return Hex(Dark ? 0xFF8A7A : 0xC0392B); } }
        // 浅色白字: 起点加深到 #177A5E(对白对比度约 4.9:1), 原 Mint500 仅约 2.3:1。
        public static Color PrimaryStart { get { return Dark ? Mint300 : Hex(0x177A5E); } }
        public static Color PrimaryEnd { get { return Dark ? Mint500 : Hex(0x0F5C4B); } }
        // 禁用态: 灰绿底 + 灰字 + 明显描边, 与可用态一眼可分。
        public static Color DisabledBg { get { return Hex(Dark ? 0x16332B : 0xDCE6E1); } }
        public static Color DisabledFg { get { return Hex(Dark ? 0x648276 : 0x72857D); } }
        public static Color OnPrimary { get { return Dark ? Salt : Color.White; } }

        // 读取系统深浅色；返回是否与上次不同。
        public static bool Refresh()
        {
            bool dark = false;
            try
            {
                // 经 Reg 读 HKCU: 提权进程的 HKCU 是管理员时, Reg 会映射到桌面用户 SID。
                using (RegistryKey k = Reg.OpenKey("HKCU",
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    if (v != null) dark = Convert.ToInt32(v) == 0;
                }
            }
            catch { }
            bool changed = dark != Dark;
            Dark = dark;
            return changed;
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // 句柄未创建时先登记, HandleCreated 后补应用(只登记一次, 防重复订阅)。
        static readonly HashSet<Control> pendingNative = new HashSet<Control>();

        static readonly Dictionary<IntPtr, bool> nativeThemeCache =
            new Dictionary<IntPtr, bool>();
        // 已挂清理钩子的控件：主题切换多次 Apply 不重复订阅 Disposed。
        static readonly HashSet<Control> nativeHooked = new HashSet<Control>();
        static readonly Dictionary<Control, IntPtr> nativeHandleOf =
            new Dictionary<Control, IntPtr>();

        static void NativeTheme(Control c)
        {
            try
            {
                if (c.IsHandleCreated)
                {
                    bool appliedDark;
                    if (nativeThemeCache.TryGetValue(c.Handle, out appliedDark)
                        && appliedDark == Dark && !(c is Form))
                        return;
                }
                if (!c.IsHandleCreated)
                {
                    if (pendingNative.Add(c))
                    {
                        EventHandler h = null;
                        h = delegate
                        {
                            c.HandleCreated -= h;
                            pendingNative.Remove(c);
                            if (!c.IsDisposed) NativeTheme(c);
                        };
                        c.HandleCreated += h;
                        // 句柄创建前就被销毁的控件从登记表摘掉，
                        // 不让静态 HashSet 长期持有已销毁控件。
                        c.Disposed += delegate { pendingNative.Remove(c); };
                    }
                    return;
                }
                SetWindowTheme(c.Handle, Dark ? "DarkMode_Explorer" : "Explorer", null);
                if (!(c is Form))
                {
                    nativeThemeCache[c.Handle] = Dark;
                    nativeHandleOf[c] = c.Handle;
                    if (nativeHooked.Add(c))
                    {
                        Control hooked = c;
                        // 句柄销毁即清缓存：句柄值会被系统复用给别的
                        // 控件，残留缓存会让新控件误判已应用主题而跳过。
                        // 不读 hooked.Handle（已销毁时读会重建句柄），
                        // 用登记的句柄值清。
                        hooked.HandleDestroyed += delegate
                        {
                            IntPtr old;
                            if (nativeHandleOf.TryGetValue(hooked, out old))
                                nativeThemeCache.Remove(old);
                        };
                        hooked.Disposed += delegate
                        {
                            IntPtr old;
                            if (nativeHandleOf.TryGetValue(hooked, out old))
                                nativeThemeCache.Remove(old);
                            nativeHandleOf.Remove(hooked);
                            nativeHooked.Remove(hooked);
                            pendingNative.Remove(hooked);
                        };
                    }
                }
                if (c is Form)
                {
                    // 深色标题栏: Win11/新 Win10 用 20, 旧 Win10(1809~1909)用 19。
                    int dark = Dark ? 1 : 0;
                    if (DwmSetWindowAttribute(c.Handle, 20, ref dark, 4) != 0)
                        DwmSetWindowAttribute(c.Handle, 19, ref dark, 4);
                }
            }
            catch { }
        }

        public static void Apply(Control root)
        {
            if (root == null || root.IsDisposed) return;
            ApplyOne(root);
            // 快照遍历：Apply 触发布局/句柄创建可能增删子控件，
            // 直接枚举 Controls 会抛集合已修改、整树主题中断。
            Control[] children = new Control[root.Controls.Count];
            root.Controls.CopyTo(children, 0);
            foreach (Control c in children) Apply(c);
        }

        // 同色不重设：BackColor/ForeColor 赋值即使同值也触发失效与
        // AutoSize 重测，切页全树 Apply 时逐控件浪费。
        static void SetColors(Control c, Color back, Color fore)
        {
            if (c.BackColor != back) c.BackColor = back;
            if (c.ForeColor != fore) c.ForeColor = fore;
        }

        static void ApplyOne(Control c)
        {
            MintButton btn = c as MintButton;
            if (btn != null)
            {
                if (btn.BackColor == PrimaryMarker)
                { if (btn.ForeColor != OnPrimary) btn.ForeColor = OnPrimary; }
                else if (btn.BackColor == DangerMarker)
                {
                    Color fg = Dark ? Salt : Color.White;
                    if (btn.ForeColor != fg) btn.ForeColor = fg;
                }
                else SetColors(btn, Card, Teal700);
                btn.Invalidate();
                return;
            }
            if (c is MintGradientPanel)
            {
                // 透明标签透出的是父控件 BackColor 而非 OnPaint 渐变，
                // 底色必须同步为深绿，否则白字落在浅灰底上看不清。
                if (c.BackColor != PrimaryEnd) c.BackColor = PrimaryEnd;
                c.Invalidate();
                return;
            }
            Form f = c as Form;
            if (f != null) { SetColors(f, Salt, Ink); NativeTheme(f); return; }
            Label lb = c as Label;
            if (lb != null)
            {
                string tag = Convert.ToString(lb.Tag);
                SetColors(lb, Color.Transparent,
                    tag == "onprimary" ? OnPrimary
                    : tag == "muted" ? Muted : Ink);
                return;
            }
            if (c is ListView || c is ListBox || c is TreeView)
            {
                SetColors(c,
                    c is ListBox && Convert.ToString(c.Tag) == "nav" ? Mint50 : Card,
                    Ink);
                NativeTheme(c);
                c.Invalidate();
                return;
            }
            if (c is TextBox || c is ComboBox || c is NumericUpDown || c is DateTimePicker)
            {
                // 禁用态保持灰绿：切页全树 Apply 不把禁用输入框
                // 刷回可用配色（看着能填实际不能填）。
                SetColors(c,
                    c.Enabled ? Salt : DisabledBg,
                    c.Enabled ? Ink : DisabledFg);
                NativeTheme(c);
                return;
            }
            if (c is CheckBox || c is RadioButton || c is GroupBox)
            {
                SetColors(c, Color.Transparent, c.Enabled ? Ink : DisabledFg);
                return;
            }
            if (c is MintProgressBar || c is MintSearchPanel || c is MintDropDown)
            { c.Invalidate(); return; }
            ProgressBar pb = c as ProgressBar;
            if (pb != null) { SetColors(pb, Mint100, Mint500); return; }
            if (c is Panel || c is TableLayoutPanel || c is TabPage || c is SplitContainer)
            {
                SetColors(c, Mint50, Ink);
            }
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0) return p;
            // 半径钳制到短边一半, 否则小尺寸下弧线交叉抛异常/画坏。
            radius = Math.Max(0, Math.Min(radius, Math.Min(r.Width, r.Height) / 2));
            if (radius == 0) { p.AddRectangle(r); return p; }
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // 薄荷渐变主按钮 / 描边幽灵按钮（与 DoH 的 button / button.ghost 对应）。
    class MintButton : Button
    {
        bool hover, down;
        // 缩字号字体共享缓存：OnPaint 高频触发，逐次 new/Dispose
        // 浪费 GDI 对象；同族/字号/样式只建一份，永不 Dispose。
        static readonly Dictionary<string, Font> SmallerFontCache =
            new Dictionary<string, Font>();
        static Font SharedSmallerFont(Font baseFont, float size)
        {
            string key = baseFont.FontFamily.Name + "|"
                + size.ToString("0.0") + "|" + (int)baseFont.Style;
            Font f;
            lock (SmallerFontCache)
            {
                if (!SmallerFontCache.TryGetValue(key, out f))
                {
                    f = new Font(baseFont.FontFamily, size, baseFont.Style);
                    SmallerFontCache[key] = f;
                }
            }
            return f;
        }
        // 长文字换行显示（Windows 工具按钮），不截断。
        public bool WrapText;

        public MintButton()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            hover = false; down = false;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

        Size regionSize;
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0)
            {
                if (regionSize.Width == Width && regionSize.Height == Height
                    && Region != null) return;
                regionSize = new Size(Width, Height);
                Region old = Region;
                using (GraphicsPath p = MintTheme.Rounded(new Rectangle(0, 0, Width, Height), 8))
                    Region = new Region(p);
                if (old != null) old.Dispose();
            }
            else
            {
                Region old = Region; Region = null; regionSize = Size.Empty;
                if (old != null) old.Dispose();
            }
        }

        string fitKey;
        Font fitFont;
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return; // 零/极小尺寸不建渐变, 防崩
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            bool primary = BackColor == MintTheme.PrimaryMarker;
            bool danger = BackColor == MintTheme.DangerMarker;
            using (GraphicsPath path = MintTheme.Rounded(r, 8))
            {
                if (!Enabled)
                {
                    using (Brush b = new SolidBrush(MintTheme.DisabledBg)) g.FillPath(b, path);
                    using (Pen pen = new Pen(MintTheme.DisabledFg)) g.DrawPath(pen, path);
                }
                else if (primary || danger)
                {
                    Color start = danger ? MintTheme.Danger : MintTheme.PrimaryStart;
                    Color end = danger
                        ? (MintTheme.Dark ? Color.FromArgb(192, 57, 43) : Color.FromArgb(146, 43, 33))
                        : MintTheme.PrimaryEnd;
                    using (LinearGradientBrush b = new LinearGradientBrush(r, start, end, 45f))
                        g.FillPath(b, path);
                }
                else
                {
                    using (Brush b = new SolidBrush(hover ? MintTheme.Mint100 : MintTheme.Card))
                        g.FillPath(b, path);
                    using (Pen pen = new Pen(Focused ? MintTheme.Mint500 : MintTheme.Border))
                        g.DrawPath(pen, path);
                }
                if (Enabled && (hover || down))
                {
                    int alpha = down ? 36 : 18;
                    Color overlay = MintTheme.Dark
                        ? Color.FromArgb(alpha, 255, 255, 255)
                        : Color.FromArgb(alpha, 11, 61, 52);
                    using (Brush b = new SolidBrush(overlay)) g.FillPath(b, path);
                }
            }
            Color textColor = !Enabled ? MintTheme.DisabledFg
                : primary ? MintTheme.OnPrimary
                : danger ? (MintTheme.Dark ? MintTheme.Salt : Color.White)
                : MintTheme.Teal700;
            Rectangle textRect = Rectangle.Inflate(ClientRectangle, -6, -2);
            // 长文字同宽不截断：先自动缩字号（最低 7pt），仍放不下则换行显示。
            Font drawFont = Font;
            string text = Text ?? "";
            if (!WrapText && text.Length > 0)
            {
                // 缩字号结果按文本+宽度+字号缓存，悬停/滚动重绘
                // 不再逐帧 MeasureText 循环。
                string key = text + "|" + textRect.Width + "x" + textRect.Height
                    + "|" + Font.FontFamily.Name + "|"
                    + Font.Size.ToString("0.0") + "|" + (int)Font.Style;
                if (fitKey == key && fitFont != null) drawFont = fitFont;
                else
                {
                    float size = Font.Size;
                    while (size > 7f && TextRenderer.MeasureText(text, drawFont).Width > textRect.Width)
                    {
                        size -= 0.5f;
                        drawFont = SharedSmallerFont(Font, size);
                    }
                    fitKey = key; fitFont = drawFont;
                }
            }
            TextRenderer.DrawText(g, text, drawFont, textRect, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
            // drawFont 或为控件 Font 或为共享缓存字体，均不得 Dispose。
        }
    }

    // 圆角输入框外框：内嵌无边框 TextBox / 下拉框，悬停、聚焦时
    // 边框逐级变薄荷绿，禁用时灰绿底，与 MintButton 同圆角同描边。
    class MintSearchPanel : Panel
    {
        bool hover;

        public MintSearchPanel()
        {
            DoubleBuffered = true;
            BackColor = MintTheme.Salt;
            Cursor = Cursors.IBeam;
        }

        protected override void OnMouseEnter(EventArgs e)
        { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e)
        {
            // 移到内嵌控件上也会触发外框 MouseLeave：指针仍在框内
            // 时保持悬停边框，不闪回普通描边。
            hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
            Invalidate(); base.OnMouseLeave(e);
        }

        // 点框内边距(控件外区域)也聚焦到内嵌控件；文本框光标置末尾。
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            foreach (Control c in Controls)
            {
                if (!c.Enabled) continue;
                c.Focus();
                MintDropDown dd = c as MintDropDown;
                if (dd != null) { dd.OpenDropDown(); break; }
                TextBox tb = c as TextBox;
                if (tb != null)
                {
                    tb.SelectionStart = tb.Text.Length;
                    tb.SelectionLength = 0;
                }
                break;
            }
        }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            Control c = e.Control;
            c.GotFocus += delegate { Invalidate(); };
            c.LostFocus += delegate { Invalidate(); };
            c.MouseEnter += delegate { hover = true; Invalidate(); };
            c.MouseLeave += delegate
            {
                hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
                Invalidate();
            };
            c.EnabledChanged += delegate
            {
                // 内嵌控件底色跟随外框，禁用时不露原生灰块。
                c.BackColor = c.Enabled ? MintTheme.Salt : MintTheme.DisabledBg;
                c.ForeColor = c.Enabled ? MintTheme.Ink : MintTheme.DisabledFg;
                Invalidate();
            };
        }

        Size regionSize;
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0)
            {
                if (regionSize.Width != Width || regionSize.Height != Height
                    || Region == null)
                {
                    regionSize = new Size(Width, Height);
                    Region old = Region;
                    using (GraphicsPath p = MintTheme.Rounded(new Rectangle(0, 0, Width, Height), 8))
                        Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            }
            else
            {
                Region old = Region; Region = null; regionSize = Size.Empty;
                if (old != null) old.Dispose();
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            bool focused = false, enabled = Enabled;
            foreach (Control c in Controls)
            {
                if (c.Focused) focused = true;
                if (!c.Enabled) enabled = false;
            }
            using (GraphicsPath path = MintTheme.Rounded(r, 8))
            {
                using (Brush b = new SolidBrush(
                    enabled ? MintTheme.Salt : MintTheme.DisabledBg))
                    g.FillPath(b, path);
                Color border = !enabled ? MintTheme.Border
                    : focused ? MintTheme.Mint500
                    : hover ? MintTheme.Mint300 : MintTheme.Border;
                using (Pen pen = new Pen(border, focused && enabled ? 1.5f : 1f))
                    g.DrawPath(pen, path);
            }
        }
    }

    // 无箭头下拉选择框：自绘当前项文字（不画下三角），点击弹出菜单选择。
    // 接口与 ComboBox 常用成员一致（Items.Add / SelectedIndex），
    // 内嵌在 MintSearchPanel 圆角外框里使用，底色跟随外框。
    class MintDropDown : Control
    {
        public readonly List<string> Items = new List<string>();
        int selectedIndex = -1;
        ContextMenuStrip menu;

        public MintDropDown()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
                | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set
            {
                selectedIndex = value >= 0 && value < Items.Count ? value : -1;
                Text = selectedIndex >= 0 ? Items[selectedIndex] : "";
                Invalidate();
            }
        }

        public void OpenDropDown()
        {
            if (!Enabled || Items.Count == 0 || IsDisposed
                || !IsHandleCreated) return;
            if (menu != null) { menu.Dispose(); menu = null; }
            menu = new ContextMenuStrip();
            menu.Font = Font;
            menu.BackColor = MintTheme.Card;
            menu.ForeColor = MintTheme.Ink;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = true;
            for (int i = 0; i < Items.Count; i++)
            {
                int idx = i;
                ToolStripMenuItem item = new ToolStripMenuItem(Items[i]);
                item.Checked = i == selectedIndex;
                item.BackColor = MintTheme.Card;
                item.ForeColor = MintTheme.Ink;
                item.Click += delegate { if (!IsDisposed) SelectedIndex = idx; };
                menu.Items.Add(item);
            }
            // 菜单与外框同宽，贴外框左下弹出（无外框时贴自身）。
            Control host = Parent != null && !Parent.IsDisposed ? Parent : this;
            if (!host.IsHandleCreated) return;
            menu.MinimumSize = new Size(host.Width, 0);
            Point p = host.PointToScreen(new Point(0, host.Height + 2));
            menu.Show(p);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { Focus(); OpenDropDown(); }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Space || keyData == Keys.Enter
                || keyData == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter
                || e.KeyCode == Keys.Down)
            {
                OpenDropDown();
                e.Handled = true;
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (Brush b = new SolidBrush(
                Enabled ? MintTheme.Salt : MintTheme.DisabledBg))
                g.FillRectangle(b, ClientRectangle);
            // 只画文字，不画下三角箭头。
            TextRenderer.DrawText(g, Text, Font, ClientRectangle,
                Enabled ? MintTheme.Ink : MintTheme.DisabledFg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && menu != null) menu.Dispose();
            base.Dispose(disposing);
        }
    }

    // 圆角进度条：薄荷轨道 + 渐变填充，接口与 ProgressBar 常用成员一致。
    class MintProgressBar : Control
    {
        int minimum, maximum = 100, curValue;
        ProgressBarStyle style = ProgressBarStyle.Continuous;
        readonly Timer marqueeTimer;
        int marqueePos;

        public MintProgressBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            marqueeTimer = new Timer();
            marqueeTimer.Interval = 50;
            marqueeTimer.Tick += delegate
            {
                marqueePos += 6;
                if (marqueePos > Width + MarqueeWidth) marqueePos = -MarqueeWidth;
                Invalidate();
            };
        }

        int MarqueeWidth { get { return Math.Max(40, Width / 4); } }

        public int Minimum
        {
            get { return minimum; }
            set { minimum = value; if (value > maximum) maximum = value; Value = curValue; }
        }

        public int Maximum
        {
            get { return maximum; }
            set { maximum = value; if (value < minimum) minimum = value; Value = curValue; }
        }

        public int Value
        {
            get { return curValue; }
            set
            {
                int v = Math.Max(minimum, Math.Min(maximum, value));
                if (v != curValue) { curValue = v; Invalidate(); }
            }
        }

        public ProgressBarStyle Style
        {
            get { return style; }
            set
            {
                style = value;
                if (style == ProgressBarStyle.Marquee) { marqueePos = -MarqueeWidth; marqueeTimer.Start(); }
                else marqueeTimer.Stop();
                Invalidate();
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // 隐藏时停跑马灯定时器：切页后旧页进度条不再 50ms
            // 空转 Invalidate；重新显示且仍 Marquee 再恢复。
            if (!Visible) marqueeTimer.Stop();
            else if (style == ProgressBarStyle.Marquee) marqueeTimer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                marqueeTimer.Stop();
                marqueeTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return; // 零尺寸建渐变会抛异常
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Min(Height / 2, 10);
            using (GraphicsPath track = MintTheme.Rounded(r, radius))
            {
                using (Brush b = new SolidBrush(MintTheme.Mint100)) g.FillPath(b, track);
                Rectangle fill;
                if (style == ProgressBarStyle.Marquee)
                {
                    fill = new Rectangle(marqueePos, 0, MarqueeWidth, Height);
                }
                else
                {
                    double frac = maximum > minimum
                        ? (double)(curValue - minimum) / (maximum - minimum) : 0;
                    fill = new Rectangle(0, 0, (int)Math.Round(Width * frac), Height);
                }
                if (fill.Width > 0)
                {
                    GraphicsState state = g.Save();
                    g.SetClip(track);
                    using (LinearGradientBrush b = new LinearGradientBrush(
                        new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height)),
                        MintTheme.PrimaryStart, MintTheme.PrimaryEnd, 0f))
                        g.FillRectangle(b, fill);
                    g.Restore(state);
                }
                using (Pen pen = new Pen(MintTheme.Border)) g.DrawPath(pen, track);
            }
        }
    }

    // 分组列表：点分类组标题行勾选该组全部项目，再点取消该组全部勾选。
    // 原生 ListView 点组标题行为不可控，这里拦截标题区左键点击，交给
    // 上层按组切换勾选；项目行与勾选框点击照常。双击/右键标题区吞掉，
    // 避免双击把刚切换的勾选又切回去。
    class MintGroupListView : ListView
    {
        public event Action<Point> GroupAreaClicked;

        public MintGroupListView()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.AllPaintingInWmPaint, true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // LVS_EX_DOUBLEBUFFER：原生列表双缓冲，滚动/重建不闪烁
            try
            {
                SendMessage(Handle, 0x1036 /*LVM_SETEXTENDEDLISTVIEWSTYLE*/,
                    (IntPtr)0x00010000, (IntPtr)0x00010000);
            }
            catch { }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override void WndProc(ref Message m)
        {
            const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONDBLCLK = 0x0203;
            const int WM_RBUTTONDOWN = 0x0204, WM_RBUTTONDBLCLK = 0x0206;
            if (m.Msg == WM_LBUTTONDOWN || m.Msg == WM_LBUTTONDBLCLK
                || m.Msg == WM_RBUTTONDOWN || m.Msg == WM_RBUTTONDBLCLK)
            {
                int x = (short)(m.LParam.ToInt64() & 0xFFFF);
                int y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                // 列头区/滚动条区点击交回原生处理，不当组标题吞掉
                // （点列头曾误切换首组勾选）。
                if (y < Font.Height + 8
                    || x >= ClientSize.Width
                        - SystemInformation.VerticalScrollBarWidth)
                {
                    base.WndProc(ref m);
                    return;
                }
                ListViewHitTestInfo hit;
                try { hit = HitTest(x, y); }
                catch { base.WndProc(ref m); return; }
                if (hit.Item == null)
                {
                    if (m.Msg == WM_LBUTTONDOWN && GroupAreaClicked != null)
                        GroupAreaClicked(new Point(x, y));
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }

    // 顶栏薄荷渐变（mint-500 -> teal-700，深色 mint-300 -> mint-500）。
    class MintGradientPanel : Panel
    {
        public MintGradientPanel()
        {
            DoubleBuffered = true;
            // 缩放时整面重绘渐变，不留拉伸残影/透明标签色块。
            SetStyle(ControlStyles.ResizeRedraw, true);
            // 同 ApplyOne：透明子标签透出 BackColor，须为深绿而非默认浅灰。
            BackColor = MintTheme.PrimaryEnd;
        }

        // 渐变画在背景层：透明标签模拟透明时只重绘父控件背景，
        // 画在 OnPaint 里标签处会透出 BackColor 形成浅色块。
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Rectangle r = ClientRectangle;
            if (r.Width <= 0 || r.Height <= 0) return; // 零尺寸渐变抛异常
            Rectangle grad = new Rectangle(0, 0, Math.Max(1, r.Width), Math.Max(1, r.Height));
            using (LinearGradientBrush b = new LinearGradientBrush(
                grad, MintTheme.PrimaryStart, MintTheme.PrimaryEnd, 45f))
                e.Graphics.FillRectangle(b, r);
        }
    }
}
