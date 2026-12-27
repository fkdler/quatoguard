using System.Collections.Generic;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// A Windows GUI entry point for the scheduled task. Only the Node worker reads Codex data.
internal sealed class QuotaGuardTray : ApplicationContext
{
    private sealed class Window
    {
        public string name { get; set; }
        public string muteId { get; set; }
        public string label { get; set; }
        public long? reset { get; set; }
    }

    private sealed class LimitingWindow
    {
        public string label { get; set; }
        public double remaining { get; set; }
        public long? reset { get; set; }
    }

    private sealed class Reading
    {
        public string state { get; set; }
        public long sampledAt { get; set; }
        public long validUntil { get; set; }
        public string level { get; set; }
        public Window[] windows { get; set; }
        public bool alert { get; set; }
        public string muteId { get; set; }
        public LimitingWindow limiting { get; set; }
        public double wrapUp { get; set; }
    }

    private sealed class SuppressRule
    {
        public long until { get; set; }
        public long reset { get; set; }
    }

    private sealed class MuteRecord
    {
        public string id { get; set; }
        public Dictionary<string, long> windows { get; set; }
        public Dictionary<string, SuppressRule> alerts { get; set; }
        public Dictionary<string, SuppressRule> paused { get; set; }
    }

    private sealed class DurationOption
    {
        public string ShortLabel;
        public string MenuLabel;
        public long DurationMs;
        public DurationOption(string shortLabel, string menuLabel, long durationMs)
        {
            ShortLabel = shortLabel;
            MenuLabel = menuLabel;
            DurationMs = durationMs;
        }
    }

    private static readonly DurationOption[] DurationOptions = new DurationOption[] {
        new DurationOption("直到重置", "直到下次重置（默认）", 0),
        new DurationOption("30 分钟", "30 分钟后自动恢复", 30L * 60000),
        new DurationOption("1 小时", "1 小时后自动恢复", 60L * 60000),
        new DurationOption("2 小时", "2 小时后自动恢复", 120L * 60000),
    };

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int r = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2);
        int d = r * 2;
        if (d <= 0) {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class PillButton : Control
    {
        private readonly Color normalBg;
        private readonly Color hoverBg;
        private readonly Color pressBg;
        private readonly Color borderColor;
        private readonly int cornerRadius;
        private bool hovered;
        private bool pressed;

        public event Action Activated;

        public PillButton(string text, Font font, Color fore, Color surface, Color bg, Color hover, Color press, Color border, int radius)
        {
            Text = text;
            Font = font;
            ForeColor = fore;
            normalBg = bg;
            hoverBg = hover;
            pressBg = press;
            borderColor = border;
            cornerRadius = radius;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = surface;
        }

        public void SetLabel(string value)
        {
            if (Text == value) return;
            Text = value;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) {
                pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool fire = pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            pressed = false;
            if (!IsDisposed) Invalidate();
            if (fire && Activated != null) Activated();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill = pressed ? pressBg : hovered ? hoverBg : normalBg;
            using (var path = RoundedRect(rect, cornerRadius)) {
                if (fill.A > 0) {
                    using (var brush = new SolidBrush(fill)) e.Graphics.FillPath(brush, path);
                }
                if (borderColor.A > 0) {
                    using (var pen = new Pen(borderColor, 1)) e.Graphics.DrawPath(pen, path);
                }
            }
            using (var textBrush = new SolidBrush(Color.FromArgb(255, ForeColor.R, ForeColor.G, ForeColor.B)))
            using (var sf = new StringFormat {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            }) {
                e.Graphics.DrawString(Text, Font, textBrush, new RectangleF(0, 0, Width, Height), sf);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    private sealed class AlertCard : Form
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int CS_DROPSHADOW = 0x00020000;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMWCP_ROUND = 2;
        private const int DWMSBT_TRANSIENTWINDOW = 3; // Windows 11 Acrylic frosted glass
        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int TotalSeconds = 10;

        private readonly bool dark;
        private readonly Color fallbackBg;
        private readonly Color cardBorder;
        private readonly Color titleColor;
        private readonly Color summaryColor;
        private readonly Color detailColor;
        private readonly Color accent;
        private readonly Color badgeBg;
        private readonly Color badgeFg;
        private readonly string badgeText;
        private readonly string metricText;
        private readonly string summaryText;
        private readonly string detailText;
        private readonly Font brandFont;
        private readonly Font badgeFont;
        private readonly Font metricFont;
        private readonly Font summaryFont;
        private readonly Font detailFont;
        private readonly Font buttonFont;
        private readonly Font closeFont;
        private readonly PillButton dismissButton;
        private readonly PillButton durationButton;
        private readonly ContextMenuStrip durationMenu;
        private readonly ToolTip tip = new ToolTip { InitialDelay = 250, AutoPopDelay = 5000 };
        private readonly Timer countdown = new Timer { Interval = 250 };
        private double baseOpacity = 0.65;
        private double hoverOpacity = 0.94;
        private int remainingTicks = TotalSeconds * 4;
        private int selectedDurationIndex;
        private bool dropdownOpen;
        private bool closing;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins margins);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        protected override bool ShowWithoutActivation { get { return true; } }

        private static bool DetectDarkTheme()
        {
            try {
                object value = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                return value is int && (int)value == 0;
            } catch {
                return true;
            }
        }

        private void Dismiss()
        {
            if (closing || IsDisposed) return;
            closing = true;
            countdown.Stop();
            if (IsHandleCreated) BeginInvoke(new Action(Close));
            else Close();
        }

        private void RunActionAndClose(Action action)
        {
            if (closing || IsDisposed) return;
            closing = true;
            countdown.Stop();
            Action finish = () => {
                if (action != null) action();
                if (!IsDisposed) Close();
            };
            if (IsHandleCreated) BeginInvoke(finish);
            else finish();
        }

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                cp.ClassStyle |= CS_DROPSHADOW;
                return cp;
            }
        }

        private bool EnableAcrylicBlur(uint abgrTint)
        {
            var accentPolicy = new AccentPolicy {
                AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = abgrTint,
                AnimationId = 0
            };
            int size = Marshal.SizeOf(accentPolicy);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try {
                Marshal.StructureToPtr(accentPolicy, ptr, false);
                var data = new WindowCompositionAttributeData {
                    Attribute = WCA_ACCENT_POLICY,
                    Data = ptr,
                    SizeOfData = size
                };
                return SetWindowCompositionAttribute(Handle, ref data) != 0;
            } finally {
                Marshal.FreeHGlobal(ptr);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            bool dwmRounded = false;
            try {
                int darkFlag = dark ? 1 : 0;
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

                int pref = DWMWCP_ROUND;
                dwmRounded = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0;

                // ~55-60% frosted tint (AABBGGRR): dark slate 0x8C201A16 / light mist 0x96FBF7F4
                uint tint = dark ? 0x8C201A16u : 0x96FBF7F4u;
                var margins = new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                bool frosted = DwmExtendFrameIntoClientArea(Handle, ref margins) == 0 && EnableAcrylicBlur(tint);
                if (!frosted) {
                    int backdrop = DWMSBT_TRANSIENTWINDOW;
                    frosted = DwmSetWindowAttribute(Handle, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0
                        && DwmExtendFrameIntoClientArea(Handle, ref margins) == 0;
                }
                if (frosted) {
                    BackColor = Color.Black;
                    foreach (Control child in Controls) child.BackColor = Color.Black;
                    // Keep Opacity = 1.0 so DWM blurs 100% of what is behind without leaking unblurred text.
                    baseOpacity = 1.0;
                    hoverOpacity = 1.0;
                    Opacity = 1.0;
                }
            } catch {
                // Fall back to translucent rounded card on older Windows versions.
            }
            if (!dwmRounded) {
                using (var path = RoundedRect(new Rectangle(0, 0, Width, Height), 12)) {
                    Region = new Region(path);
                }
            }
        }

        public AlertCard(string level, string metric, string summary, string detail, bool canControl, Action<long> onMuteAlerts, Action<long> onPauseGuard)
            : this(level, metric, summary, detail, canControl, onMuteAlerts, onPauseGuard, DetectDarkTheme())
        {
        }

        internal AlertCard(string level, string metric, string summary, string detail, bool canControl, Action<long> onMuteAlerts, Action<long> onPauseGuard, bool darkTheme)
        {
            dark = darkTheme;
            metricText = metric ?? "";
            summaryText = summary ?? "";
            detailText = detail ?? "";

            bool isCritical = level == "critical";
            bool isLow = level == "low";
            badgeText = isCritical ? "临界预警" : isLow ? "低额度" : "额度预警";

            if (dark) {
                fallbackBg = Color.FromArgb(24, 26, 32);
                cardBorder = Color.FromArgb(95, 255, 255, 255);
                titleColor = Color.FromArgb(250, 251, 253);
                summaryColor = Color.FromArgb(236, 239, 244);
                detailColor = Color.FromArgb(196, 202, 214);
                if (isCritical) {
                    accent = Color.FromArgb(248, 82, 82);
                    badgeBg = Color.FromArgb(185, 76, 26, 30);
                    badgeFg = Color.FromArgb(254, 184, 184);
                } else if (isLow) {
                    accent = Color.FromArgb(251, 130, 42);
                    badgeBg = Color.FromArgb(185, 76, 38, 18);
                    badgeFg = Color.FromArgb(254, 200, 140);
                } else {
                    accent = Color.FromArgb(245, 168, 22);
                    badgeBg = Color.FromArgb(185, 72, 50, 16);
                    badgeFg = Color.FromArgb(253, 220, 108);
                }
            } else {
                fallbackBg = Color.FromArgb(248, 250, 253);
                cardBorder = Color.FromArgb(110, 148, 163, 184);
                titleColor = Color.FromArgb(18, 20, 26);
                summaryColor = Color.FromArgb(30, 34, 42);
                detailColor = Color.FromArgb(72, 80, 94);
                if (isCritical) {
                    accent = Color.FromArgb(220, 38, 38);
                    badgeBg = Color.FromArgb(215, 254, 226, 226);
                    badgeFg = Color.FromArgb(185, 28, 28);
                } else if (isLow) {
                    accent = Color.FromArgb(234, 88, 12);
                    badgeBg = Color.FromArgb(215, 255, 237, 213);
                    badgeFg = Color.FromArgb(194, 65, 12);
                } else {
                    accent = Color.FromArgb(217, 119, 6);
                    badgeBg = Color.FromArgb(215, 254, 243, 199);
                    badgeFg = Color.FromArgb(180, 83, 9);
                }
            }

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = fallbackBg;
            Opacity = baseOpacity;
            ClientSize = new Size(444, 152);
            DoubleBuffered = true;

            brandFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            badgeFont = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold);
            metricFont = new Font("Segoe UI", 14.5f, FontStyle.Bold);
            summaryFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            detailFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            buttonFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            closeFont = new Font("Segoe UI", 10f, FontStyle.Regular);

            var closeButton = new PillButton(
                "×", closeFont, detailColor, fallbackBg,
                Color.Transparent,
                dark ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(65, 15, 23, 42),
                dark ? Color.FromArgb(180, 255, 255, 255) : Color.FromArgb(95, 15, 23, 42),
                Color.Transparent, 6);
            closeButton.Size = new Size(26, 26);
            closeButton.Location = new Point(406, 11);
            closeButton.Activated += Dismiss;
            Controls.Add(closeButton);

            Color primaryFill = (dark && level == "warn") ? Color.FromArgb(235, 217, 119, 6) : Color.FromArgb(235, accent.R, accent.G, accent.B);
            Color primaryHover = dark
                ? Color.FromArgb(250, Math.Min(255, primaryFill.R + 14), Math.Min(255, primaryFill.G + 14), Math.Min(255, primaryFill.B + 14))
                : Color.FromArgb(250, Math.Max(0, primaryFill.R - 18), Math.Max(0, primaryFill.G - 14), Math.Max(0, primaryFill.B - 10));
            Color primaryPress = Color.FromArgb(255, Math.Max(0, primaryFill.R - 30), Math.Max(0, primaryFill.G - 24), Math.Max(0, primaryFill.B - 18));

            dismissButton = new PillButton(
                "知道了 · 10s", buttonFont, Color.White, fallbackBg,
                primaryFill, primaryHover, primaryPress, Color.Transparent, 7);
            dismissButton.Size = new Size(104, 30);
            dismissButton.Location = new Point(322, 108);
            dismissButton.Activated += Dismiss;
            Controls.Add(dismissButton);

            if (canControl && (onMuteAlerts != null || onPauseGuard != null)) {
                Color secBg = dark ? Color.FromArgb(150, 44, 48, 58) : Color.FromArgb(190, 248, 250, 253);
                Color secHover = dark ? Color.FromArgb(195, 60, 66, 80) : Color.FromArgb(230, 234, 240, 248);
                Color secPress = dark ? Color.FromArgb(225, 74, 82, 98) : Color.FromArgb(245, 220, 228, 240);
                Color secBorder = dark ? Color.FromArgb(115, 255, 255, 255) : Color.FromArgb(135, 148, 163, 184);

                durationMenu = new ContextMenuStrip();
                durationMenu.ShowImageMargin = false;
                durationMenu.Opened += (s, e) => { dropdownOpen = true; Opacity = hoverOpacity; };
                durationMenu.Closed += (s, e) => { dropdownOpen = false; };
                for (int i = 0; i < DurationOptions.Length; i++) {
                    int idx = i;
                    var item = new ToolStripMenuItem(DurationOptions[i].MenuLabel);
                    item.Checked = (i == selectedDurationIndex);
                    item.Click += (s, e) => {
                        selectedDurationIndex = idx;
                        for (int j = 0; j < durationMenu.Items.Count; j++) {
                            var mi = durationMenu.Items[j] as ToolStripMenuItem;
                            if (mi != null) mi.Checked = (j == idx);
                        }
                        if (durationButton != null && !durationButton.IsDisposed) {
                            durationButton.SetLabel(DurationOptions[idx].ShortLabel + " ▾");
                        }
                    };
                    durationMenu.Items.Add(item);
                }

                durationButton = new PillButton(
                    DurationOptions[0].ShortLabel + " ▾", buttonFont, summaryColor, fallbackBg,
                    dark ? Color.FromArgb(125, 36, 40, 50) : Color.FromArgb(180, 252, 253, 255),
                    secHover, secPress, secBorder, 7);
                durationButton.Size = new Size(96, 30);
                durationButton.Location = new Point(18, 108);
                durationButton.Activated += () => {
                    if (closing || IsDisposed || durationMenu == null) return;
                    durationMenu.Show(durationButton, new Point(0, durationButton.Height + 2));
                };
                tip.SetToolTip(durationButton, "选择免打扰或暂不工作的自动恢复时间（默认在下次额度重置后恢复）");
                Controls.Add(durationButton);

                if (onMuteAlerts != null) {
                    var muteAlertsButton = new PillButton(
                        "免打扰", buttonFont, summaryColor, fallbackBg,
                        secBg, secHover, secPress, secBorder, 7);
                    muteAlertsButton.Size = new Size(76, 30);
                    muteAlertsButton.Location = new Point(122, 108);
                    muteAlertsButton.Activated += () => {
                        long ms = DurationOptions[selectedDurationIndex].DurationMs;
                        RunActionAndClose(() => onMuteAlerts(ms));
                    };
                    tip.SetToolTip(muteAlertsButton, "仅关闭桌面弹窗提醒，仍继续向 Codex 模型同步低额度提示");
                    Controls.Add(muteAlertsButton);
                }

                if (onPauseGuard != null) {
                    Color pauseBorder = dark
                        ? Color.FromArgb(165, accent.R, accent.G, accent.B)
                        : Color.FromArgb(165, accent.R, accent.G, accent.B);
                    var pauseButton = new PillButton(
                        "暂不工作", buttonFont, badgeFg, fallbackBg,
                        badgeBg, secHover, secPress, pauseBorder, 7);
                    pauseButton.Size = new Size(88, 30);
                    pauseButton.Location = new Point(204, 108);
                    pauseButton.Activated += () => {
                        long ms = DurationOptions[selectedDurationIndex].DurationMs;
                        RunActionAndClose(() => onPauseGuard(ms));
                    };
                    tip.SetToolTip(pauseButton, "同时暂停桌面弹窗和 Codex 模型提醒，到期或下次重置后自动恢复");
                    Controls.Add(pauseButton);
                }
            }

            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - 18, area.Bottom - Height - 18);

            countdown.Tick += (sender, e) => {
                if (closing || IsDisposed || dismissButton.IsDisposed) {
                    countdown.Stop();
                    return;
                }
                bool hovered = dropdownOpen || ClientRectangle.Contains(PointToClient(Cursor.Position));
                double targetOpacity = hovered ? hoverOpacity : baseOpacity;
                if (Math.Abs(Opacity - targetOpacity) > 0.01) Opacity = targetOpacity;
                if (hovered) return;
                remainingTicks--;
                if (remainingTicks <= 0) {
                    Dismiss();
                } else {
                    int sec = (int)Math.Ceiling(remainingTicks / 4.0);
                    dismissButton.SetLabel("知道了 · " + sec + "s");
                }
            };
            countdown.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            closing = true;
            countdown.Stop();
            base.OnFormClosing(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            // Clean header: QuotaGuard + severity pill (no Q icon, no dot)
            SizeF brandSizeF = g.MeasureString("QuotaGuard", brandFont);
            int brandWidth = (int)Math.Ceiling(brandSizeF.Width) + 4;
            using (var titleBrush = new SolidBrush(Color.FromArgb(255, titleColor.R, titleColor.G, titleColor.B)))
            using (var leftCenter = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString("QuotaGuard", brandFont, titleBrush, new RectangleF(18, 12, brandWidth, 24), leftCenter);
            }

            SizeF badgeSizeF = g.MeasureString(badgeText, badgeFont);
            var badgeRect = new Rectangle(18 + brandWidth + 6, 14, (int)Math.Ceiling(badgeSizeF.Width) + 14, 20);
            using (var badgePath = RoundedRect(badgeRect, 10))
            using (var pillBrush = new SolidBrush(badgeBg)) {
                g.FillPath(pillBrush, badgePath);
            }
            using (var badgeBrush = new SolidBrush(Color.FromArgb(255, badgeFg.R, badgeFg.G, badgeFg.B)))
            using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(badgeText, badgeFont, badgeBrush, badgeRect, center);
            }

            if (metricText.Length > 0) {
                using (var metricBrush = new SolidBrush(Color.FromArgb(255, accent.R, accent.G, accent.B)))
                using (var rightCenter = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                    g.DrawString(metricText, metricFont, metricBrush, new RectangleF(296, 10, 100, 28), rightCenter);
                }
            }

            using (var summaryBrush = new SolidBrush(Color.FromArgb(255, summaryColor.R, summaryColor.G, summaryColor.B)))
            using (var leftEllipsis = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(summaryText, summaryFont, summaryBrush, new RectangleF(18, 44, 408, 22), leftEllipsis);
            }

            using (var detailBrush = new SolidBrush(Color.FromArgb(255, detailColor.R, detailColor.G, detailColor.B)))
            using (var wrap = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisWord }) {
                g.DrawString(detailText, detailFont, detailBrush, new RectangleF(18, 69, 408, 34), wrap);
            }

            // Subtle glass rim border (no bottom progress bar)
            using (var borderPath = RoundedRect(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), 8))
            using (var borderPen = new Pen(cardBorder, 1)) {
                g.DrawPath(borderPen, borderPath);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                countdown.Dispose();
                tip.Dispose();
                if (durationMenu != null) durationMenu.Dispose();
                brandFont.Dispose();
                badgeFont.Dispose();
                metricFont.Dispose();
                summaryFont.Dispose();
                detailFont.Dispose();
                buttonFont.Dispose();
                closeFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem health = new ToolStripMenuItem();
    private readonly ToolStripMenuItem balance = new ToolStripMenuItem();
    private readonly ToolStripMenuItem sampled = new ToolStripMenuItem();
    private readonly ToolStripMenuItem muteItem = new ToolStripMenuItem("提醒控制");
    private readonly Timer timer = new Timer { Interval = 2000 };
    private readonly ConcurrentQueue<string> messages = new ConcurrentQueue<string>();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Process worker = new Process();
    private readonly string pauseFile;
    private readonly string muteFile;
    private AlertCard activeCard;
    private Process client;
    private Reading current;
    private Color color;
    private bool closing;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private void ShowState(Color next, string title)
    {
        health.Text = "QuotaGuard · " + title;
        string tooltip = health.Text + (balance.Text.Length > 0 ? "\n" + balance.Text : "");
        tray.Text = tooltip.Length > 63 ? tooltip.Substring(0, 63) : tooltip;
        if (color == next) return;
        using (var image = new Bitmap(32, 32))
        using (var drawing = Graphics.FromImage(image))
        using (var brush = new SolidBrush(next))
        using (var pen = new Pen(Color.White, 3))
        {
            drawing.SmoothingMode = SmoothingMode.AntiAlias;
            drawing.FillEllipse(brush, 0, 0, 32, 32);
            drawing.DrawEllipse(pen, 7, 6, 17, 18);
            drawing.DrawLine(pen, 17, 18, 25, 26);
            IntPtr handle = image.GetHicon();
            try {
                var old = tray.Icon;
                using (var icon = Icon.FromHandle(handle)) tray.Icon = (Icon)icon.Clone();
                if (old != null) old.Dispose();
            } finally { DestroyIcon(handle); }
        }
        color = next;
    }

    private MuteRecord ReadMute()
    {
        try {
            var record = json.Deserialize<MuteRecord>(File.ReadAllText(muteFile, Encoding.UTF8));
            if (record != null) return record;
        } catch (Exception) {
            // Missing or invalid preferences leave notifications enabled.
        }
        return new MuteRecord();
    }

    private static bool IsRuleActive(SuppressRule rule, long? reset, long now)
    {
        if (rule == null || now >= rule.until) return false;
        if (reset.HasValue && Math.Abs(rule.reset - reset.Value) > 120000) return false;
        return true;
    }

    private static bool TryGetGuardPausedUntil(MuteRecord record, string id, long? reset, long now, out long until)
    {
        until = 0;
        if (String.IsNullOrEmpty(id)) return false;
        if (record.id == id && (!reset.HasValue || now < reset.Value)) {
            until = reset.HasValue ? reset.Value : 0;
            return true;
        }
        long legacy;
        if (record.windows != null && record.windows.TryGetValue(id, out legacy) && now < legacy
            && (!reset.HasValue || Math.Abs(legacy - reset.Value) <= 120000)) {
            until = legacy;
            return true;
        }
        SuppressRule rule;
        if (record.paused != null && record.paused.TryGetValue(id, out rule) && IsRuleActive(rule, reset, now)) {
            until = rule.until;
            return true;
        }
        return false;
    }

    private static bool TryGetAlertMutedUntil(MuteRecord record, string id, long? reset, long now, out long until)
    {
        if (TryGetGuardPausedUntil(record, id, reset, now, out until)) return true;
        SuppressRule rule;
        if (!String.IsNullOrEmpty(id) && record.alerts != null && record.alerts.TryGetValue(id, out rule)
            && IsRuleActive(rule, reset, now)) {
            until = rule.until;
            return true;
        }
        until = 0;
        return false;
    }

    private static void PruneRules(Dictionary<string, SuppressRule> map, long now)
    {
        if (map == null) return;
        foreach (string key in new List<string>(map.Keys)) {
            if (map[key] == null || map[key].until <= now) map.Remove(key);
        }
    }

    private void SetSuppress(string id, long reset, string mode, long durationMs)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (String.IsNullOrEmpty(id) || reset <= now) return;
        var record = ReadMute();
        if (record.windows == null) record.windows = new Dictionary<string, long>();
        if (record.alerts == null) record.alerts = new Dictionary<string, SuppressRule>();
        if (record.paused == null) record.paused = new Dictionary<string, SuppressRule>();
        foreach (string key in new List<string>(record.windows.Keys)) {
            if (record.windows[key] <= now) record.windows.Remove(key);
        }
        PruneRules(record.alerts, now);
        PruneRules(record.paused, now);
        if (record.id == id) record.id = null;
        record.windows.Remove(id);
        record.alerts.Remove(id);
        record.paused.Remove(id);

        long until = durationMs > 0 ? Math.Min(now + durationMs, reset) : reset;
        if (mode == "alerts") {
            record.alerts[id] = new SuppressRule { until = until, reset = reset };
        } else if (mode == "paused") {
            record.paused[id] = new SuppressRule { until = until, reset = reset };
        }

        string temp = muteFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp, json.Serialize(record), new UTF8Encoding(false));
            if (File.Exists(muteFile)) File.Replace(temp, muteFile, null);
            else File.Move(temp, muteFile);
            CloseActiveCard();
            RefreshStatus();
        } catch (Exception error) {
            MessageBox.Show(error.Message, "无法保存提醒设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        } finally {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static string FormatUntil(long untilMs)
    {
        if (untilMs <= 0) return "下次重置";
        return DateTimeOffset.FromUnixTimeMilliseconds(untilMs).LocalDateTime.ToString("HH:mm");
    }

    private void CloseActiveCard()
    {
        if (activeCard != null && !activeCard.IsDisposed) activeCard.Close();
        activeCard = null;
    }

    private static string FormatReset(long? resetMs, long nowMs)
    {
        if (!resetMs.HasValue) return "重置时间未知";
        DateTime local = DateTimeOffset.FromUnixTimeMilliseconds(resetMs.Value).LocalDateTime;
        long diffMs = resetMs.Value - nowMs;
        if (diffMs <= 60000) return "即将重置 (" + local.ToString("HH:mm") + ")";
        long totalMinutes = (long)Math.Ceiling(diffMs / 60000.0);
        if (totalMinutes < 60) return "距重置还有 " + totalMinutes + " 分钟 (" + local.ToString("HH:mm") + ")";
        if (totalMinutes < 24 * 60) {
            long hours = totalMinutes / 60;
            long mins = totalMinutes % 60;
            return "距重置还有 " + hours + " 小时" + (mins > 0 ? " " + mins + " 分钟" : "") + " (" + local.ToString("HH:mm") + ")";
        }
        long days = totalMinutes / (24 * 60);
        long remHours = (totalMinutes % (24 * 60)) / 60;
        return "距重置还有 " + days + " 天" + (remHours > 0 ? " " + remHours + " 小时" : "") + " (" + local.ToString("MM-dd HH:mm") + ")";
    }

    private void ShowAlertCard(Reading reading, long now)
    {
        CloseActiveCard();
        string level = reading.level ?? "warn";
        string metric = reading.limiting != null ? reading.limiting.remaining + "%" : "";
        string summary = balance.Text;
        if (reading.limiting != null) {
            summary = reading.limiting.label + "额度 · " + FormatReset(reading.limiting.reset, now);
        }
        double wrapUp = reading.wrapUp > 0 ? reading.wrapUp : 10;
        string detail = level == "critical"
            ? "额度紧张，建议及时保存进度。Codex 可结合剩余工作和重置时间决定是否继续。"
            : level == "low"
            ? "建议提前安排可恢复的检查点。Codex 会在适用的工具完成事件收到额度提示。"
            : "剩余 " + wrapUp + "% 时将提示 Codex 评估剩余工作。可选择仅免打扰或暂不工作，到期自动恢复。";
        bool canControl = !String.IsNullOrEmpty(reading.muteId) && reading.limiting != null && reading.limiting.reset.HasValue;
        string targetId = reading.muteId;
        long targetReset = canControl ? reading.limiting.reset.Value : 0;
        activeCard = new AlertCard(level, metric, summary, detail, canControl,
            durationMs => SetSuppress(targetId, targetReset, "alerts", durationMs),
            durationMs => SetSuppress(targetId, targetReset, "paused", durationMs));
        activeCard.FormClosed += (sender, e) => {
            if (activeCard == sender) activeCard = null;
        };
        activeCard.Show();
    }

    private void UpdateMuteMenu()
    {
        while (muteItem.DropDownItems.Count > 0) muteItem.DropDownItems[0].Dispose();
        if (current == null || current.windows == null) return;
        var record = ReadMute();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var window in current.windows) {
            if (String.IsNullOrEmpty(window.muteId) || !(window.reset > now)) continue;
            long pausedUntil = 0;
            long alertUntil = 0;
            bool paused = TryGetGuardPausedUntil(record, window.muteId, window.reset, now, out pausedUntil);
            bool alertMuted = !paused && TryGetAlertMutedUntil(record, window.muteId, window.reset, now, out alertUntil);
            string stateLabel = paused ? " · 已暂停至 " + FormatUntil(pausedUntil)
                : alertMuted ? " · 免打扰至 " + FormatUntil(alertUntil)
                : "";
            var windowMenu = new ToolStripMenuItem(window.name + stateLabel);
            string id = window.muteId;
            long reset = window.reset.Value;

            if (paused || alertMuted) {
                var resume = new ToolStripMenuItem("恢复正常监控");
                resume.Click += (sender, e) => SetSuppress(id, reset, "clear", 0);
                windowMenu.DropDownItems.Add(resume);
                windowMenu.DropDownItems.Add(new ToolStripSeparator());
            }

            var muteSub = new ToolStripMenuItem("免打扰（仅不弹窗，仍提醒模型）");
            var pauseSub = new ToolStripMenuItem("QG 暂不工作（停弹窗与模型提醒）");
            foreach (var opt in DurationOptions) {
                long ms = opt.DurationMs;
                var mItem = new ToolStripMenuItem(opt.MenuLabel);
                mItem.Click += (sender, e) => SetSuppress(id, reset, "alerts", ms);
                muteSub.DropDownItems.Add(mItem);

                var pItem = new ToolStripMenuItem(opt.MenuLabel);
                pItem.Click += (sender, e) => SetSuppress(id, reset, "paused", ms);
                pauseSub.DropDownItems.Add(pItem);
            }
            windowMenu.DropDownItems.Add(muteSub);
            windowMenu.DropDownItems.Add(pauseSub);
            muteItem.DropDownItems.Add(windowMenu);
        }
    }

    private void RefreshStatus()
    {
        if (client.HasExited) {
            client.Dispose();
            client = FindClient(worker.Id, DateTime.MinValue);
            if (client == null) {
                ExitThread();
                return;
            }
        }
        if (worker.HasExited) {
            balance.Text = "";
            muteItem.Enabled = false;
            CloseActiveCard();
            ShowState(Color.Firebrick, "监控已退出，请检查登录和配置");
            return;
        }
        string line;
        bool alert = false;
        while (messages.TryDequeue(out line)) {
            current = json.Deserialize<Reading>(line);
            alert = current.alert;
            CloseActiveCard();
        }
        if (current == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        muteItem.Enabled = false;
        sampled.Text = "上次采样 " + DateTimeOffset.FromUnixTimeMilliseconds(current.sampledAt).LocalDateTime.ToString("MM-dd HH:mm:ss");
        balance.Text = "";
        if (now >= current.validUntil || now < current.sampledAt) {
            ShowState(Color.DarkOrange, "运行中，数据已过期");
        } else if (current.state != "ok" || current.windows == null || current.windows.Length == 0) {
            ShowState(Color.Firebrick, current.state == "unavailable" ? "额度不可用，请检查登录" : "读取失败，等待重试");
        } else {
            var labels = new System.Collections.Generic.List<string>();
            foreach (var window in current.windows) {
                if (window.reset == null || window.reset > now) labels.Add(window.label);
            }
            balance.Text = String.Join("  ·  ", labels);
            if (labels.Count == 0) {
                ShowState(Color.DarkOrange, "等待重置后的新数据");
                return;
            }
            var record = ReadMute();
            long unusedUntil;
            bool muted = TryGetAlertMutedUntil(record, current.muteId, current.limiting == null ? null : current.limiting.reset, now, out unusedUntil);
            int pausedCount = 0;
            int quietCount = 0;
            foreach (var window in current.windows) {
                if (String.IsNullOrEmpty(window.muteId) || !(window.reset > now)) continue;
                muteItem.Enabled = true;
                if (TryGetGuardPausedUntil(record, window.muteId, window.reset, now, out unusedUntil)) pausedCount++;
                else if (TryGetAlertMutedUntil(record, window.muteId, window.reset, now, out unusedUntil)) quietCount++;
            }
            string statusTitle = pausedCount > 0 ? "监控中 · " + pausedCount + " 个窗口已暂停"
                : quietCount > 0 ? "监控中 · " + quietCount + " 个窗口免打扰"
                : "监控中";
            ShowState(current.level == "normal" ? Color.SeaGreen : Color.DarkOrange, statusTitle);
            if (alert && !muted && current.limiting != null && !(current.limiting.reset <= now)) ShowAlertCard(current, now);
        }
    }

    private static string QuotePath(string path)
    {
        string trimmed = path.TrimEnd('\\');
        return "\"" + trimmed + new string('\\', 2 * (path.Length - trimmed.Length)) + "\"";
    }

    // Codex installed through npm can put a Node shim between the worker and codex.exe.
    internal static bool BelongsToWorker(int pid, int workerId, System.Collections.Generic.Dictionary<int, int> parents)
    {
        if (workerId == 0) return false;
        for (int depth = 0; depth < parents.Count; depth++) {
            if (!parents.TryGetValue(pid, out pid)) break;
            if (pid == workerId) return true;
        }
        return false;
    }

    private static Process FindClient(int workerId, DateTime pausedAt)
    {
        int session = Process.GetCurrentProcess().SessionId;
        var parents = new System.Collections.Generic.Dictionary<int, int>();
        var clients = new System.Collections.Generic.List<int>();
        string query = "SELECT ProcessId,ParentProcessId,Name FROM Win32_Process WHERE SessionId=" + session
            + " AND (Name='codex.exe' OR Name='codex-app-server.exe' OR Name='node.exe')";
        using (var search = new ManagementObjectSearcher(query))
        using (var results = search.Get()) {
            foreach (ManagementObject item in results) {
                int id = Convert.ToInt32(item["ProcessId"]);
                parents[id] = Convert.ToInt32(item["ParentProcessId"]);
                if (!String.Equals((string)item["Name"], "node.exe", StringComparison.OrdinalIgnoreCase)) clients.Add(id);
            }
        }
        foreach (int id in clients) {
            if (BelongsToWorker(id, workerId, parents)) continue;
            Process candidate = null;
            try {
                candidate = Process.GetProcessById(id);
                if (candidate.SessionId == session && candidate.StartTime.ToUniversalTime() > pausedAt
                    && !candidate.HasExited) return candidate;
            } catch (ArgumentException) {
                // The process exited between enumeration and opening its handle.
            } catch (InvalidOperationException) {
            } catch (System.ComponentModel.Win32Exception) {
            }
            if (candidate != null) candidate.Dispose();
        }
        return null;
    }

    private QuotaGuardTray(string[] args, Process active, string pausePath, string mutePath)
    {
        client = active;
        pauseFile = pausePath;
        muteFile = mutePath;
        worker.StartInfo = new ProcessStartInfo {
            FileName = args[0],
            Arguments = QuotePath(args[1]) + " run " + QuotePath(args[2]) + " --tray",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        worker.OutputDataReceived += (sender, e) => { if (e.Data != null) messages.Enqueue(e.Data); };
        worker.Start();
        worker.BeginOutputReadLine();
        muteItem.Enabled = false;
        menu.Items.AddRange(new ToolStripItem[] { health, balance, sampled, new ToolStripSeparator(), muteItem });
        menu.Items.Add("退出监控…", null, (sender, e) => {
            if (MessageBox.Show("本次暂停监控。新启动 Codex 后将自动恢复。", "退出 QuotaGuard？",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
                File.WriteAllText(pauseFile, "");
                ExitThread();
            }
        });
        menu.Opening += (sender, e) => { RefreshStatus(); UpdateMuteMenu(); };
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (sender, e) => {
            if (e.Button == MouseButtons.Left) menu.Show(Cursor.Position);
        };
        ShowState(Color.SteelBlue, "正在启动");
        tray.Visible = true;
        timer.Tick += (sender, e) => RefreshStatus();
        timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closing) {
            closing = true;
            timer.Dispose();
            CloseActiveCard();
            tray.Visible = false;
            if (tray.Icon != null) tray.Icon.Dispose();
            tray.Dispose();
            menu.Dispose();
            if (client != null) client.Dispose();
            try {
                if (!worker.HasExited) {
                    worker.StandardInput.Close();
                    if (!worker.WaitForExit(3000)) worker.Kill();
                }
            } catch (InvalidOperationException) {
                // The worker can finish while the tray is shutting down.
            } catch (System.ComponentModel.Win32Exception) {
                if (!worker.HasExited) throw;
            }
            worker.Dispose();
        }
        base.Dispose(disposing);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 2;
        try {
            string pause = Path.Combine(args[2], "quota-guard", "paused");
            string mute = Path.Combine(args[2], "quota-guard", "mute.json");
            DateTime pausedAt = File.Exists(pause) ? File.GetLastWriteTimeUtc(pause) : DateTime.MinValue;
            Process active = FindClient(0, pausedAt);
            if (active == null) return 0;
            Application.EnableVisualStyles();
            using (var app = new QuotaGuardTray(args, active, pause, mute)) Application.Run(app);
            return 0;
        } catch (Exception error) {
            MessageBox.Show(error.Message, "Codex Quota Guard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
