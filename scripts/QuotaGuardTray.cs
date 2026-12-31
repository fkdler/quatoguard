using System.Collections.Generic;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfPrimitives = System.Windows.Controls.Primitives;
using WpfInput = System.Windows.Input;
using WpfInterop = System.Windows.Interop;
using WpfMedia = System.Windows.Media;
using WpfThreading = System.Windows.Threading;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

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
        public string failureLabel { get; set; }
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

    private sealed class ModeOption
    {
        public string Key;
        public string ShortLabel;
        public string MenuLabel;
        public string Description;
        public ModeOption(string key, string shortLabel, string menuLabel, string description)
        {
            Key = key;
            ShortLabel = shortLabel;
            MenuLabel = menuLabel;
            Description = description;
        }
    }

    private static readonly ModeOption[] ModeOptions = new ModeOption[] {
        new ModeOption("remind", "提醒模式", "提醒模式（仅同步额度，不干预节奏）", "仅向模型同步剩余额度与趋势，不催促收尾"),
        new ModeOption("default", "默认模式", "默认模式（避免新开，临界优先收尾）", "低额度避免新开大阶段，临界优先安全收尾并告知用户"),
        new ModeOption("block", "尝试阻止", "尝试阻止（临界时强约束立即收尾）", "低额度仅完成当前最小步，临界强指令停手收尾并交接"),
    };

    private static readonly DurationOption[] DurationOptions = new DurationOption[] {
        new DurationOption("直到重置", "直到下次重置（默认）", 0),
        new DurationOption("30 分钟", "30 分钟后自动恢复", 30L * 60000),
        new DurationOption("1 小时", "1 小时后自动恢复", 60L * 60000),
        new DurationOption("2 小时", "2 小时后自动恢复", 120L * 60000),
    };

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private sealed class AlertCard : Wpf.Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMWCP_ROUND = 2;
        private const int DWMSBT_TRANSIENTWINDOW = 3; // Windows 11 native Fluent Acrylic
        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int TotalSeconds = 10;

        private readonly bool dark;
        private readonly WpfControls.Border rootBorder;
        private readonly WpfControls.Button dismissButton;
        private readonly WpfControls.Button durationButton;
        private readonly WpfControls.ContextMenu durationMenu;
        private readonly WpfThreading.DispatcherTimer countdown;
        private int remainingTicks = TotalSeconds * 4;
        private int lastDisplayedSeconds = TotalSeconds;
        private int selectedDurationIndex;
        private bool dropdownOpen;
        private bool closing;

        public bool IsClosed { get; private set; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins margins);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rect);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out WinPoint pt);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(WinPoint pt, uint flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private double GetCurrentDpiScaleX()
        {
            var src = Wpf.PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null && src.CompositionTarget.TransformToDevice.M11 > 0) {
                return src.CompositionTarget.TransformToDevice.M11;
            }
            try {
                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                IntPtr monitor = MonitorFromPoint(new WinPoint { X = area.Left + 1, Y = area.Top + 1 }, 1);
                uint dpiX, dpiY;
                if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) == 0 && dpiX > 0) {
                    return dpiX / 96.0;
                }
            } catch {
                // Fall back to system DPI on older Windows versions without shcore.dll.
            }
            return 1.0;
        }

        private double GetCurrentDpiScaleY()
        {
            var src = Wpf.PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null && src.CompositionTarget.TransformToDevice.M22 > 0) {
                return src.CompositionTarget.TransformToDevice.M22;
            }
            return GetCurrentDpiScaleX();
        }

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

        private static WpfMedia.SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new WpfMedia.SolidColorBrush(WpfMedia.Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        private static WpfControls.Button CreateButton(
            string text,
            WpfMedia.Brush normalBg,
            WpfMedia.Brush hoverBg,
            WpfMedia.Brush pressBg,
            WpfMedia.Brush fg,
            WpfMedia.Brush border,
            double minWidth,
            double height,
            double cornerRadius,
            Wpf.FontWeight weight,
            Wpf.Thickness padding,
            string fontFamily,
            double fontSize)
        {
            var btn = new WpfControls.Button {
                Content = text,
                Foreground = fg,
                Background = normalBg,
                BorderBrush = border,
                BorderThickness = border == WpfMedia.Brushes.Transparent ? new Wpf.Thickness(0) : new Wpf.Thickness(1),
                FontFamily = new WpfMedia.FontFamily(fontFamily),
                FontSize = fontSize,
                FontWeight = weight,
                Height = height,
                MinWidth = minWidth,
                Padding = padding,
                Cursor = WpfInput.Cursors.Hand,
                Focusable = false,
                FocusVisualStyle = null,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var tpl = new WpfControls.ControlTemplate(typeof(WpfControls.Button));
            var bd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border));
            bd.Name = "bd";
            bd.SetValue(WpfControls.Border.BackgroundProperty, new Wpf.TemplateBindingExtension(WpfControls.Button.BackgroundProperty));
            bd.SetValue(WpfControls.Border.BorderBrushProperty, new Wpf.TemplateBindingExtension(WpfControls.Button.BorderBrushProperty));
            bd.SetValue(WpfControls.Border.BorderThicknessProperty, new Wpf.TemplateBindingExtension(WpfControls.Button.BorderThicknessProperty));
            bd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(cornerRadius));
            bd.SetValue(WpfControls.Border.PaddingProperty, new Wpf.TemplateBindingExtension(WpfControls.Button.PaddingProperty));
            bd.SetValue(Wpf.UIElement.SnapsToDevicePixelsProperty, true);

            var cp = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
            cp.SetValue(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Center);
            cp.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            var hoverTrigger = new Wpf.Trigger { Property = Wpf.UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, hoverBg, "bd"));
            tpl.Triggers.Add(hoverTrigger);

            var pressTrigger = new Wpf.Trigger { Property = WpfPrimitives.ButtonBase.IsPressedProperty, Value = true };
            pressTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, pressBg, "bd"));
            tpl.Triggers.Add(pressTrigger);

            btn.Template = tpl;
            return btn;
        }

        private WpfControls.ContextMenu CreateDurationMenu(Action<int> onSelect)
        {
            WpfMedia.Brush menuBg = dark ? FrozenBrush(248, 32, 35, 43) : FrozenBrush(252, 250, 251, 254);
            WpfMedia.Brush menuBorder = dark ? FrozenBrush(80, 255, 255, 255) : FrozenBrush(95, 148, 163, 184);
            WpfMedia.Brush itemFg = dark ? FrozenBrush(255, 240, 243, 248) : FrozenBrush(255, 24, 28, 36);
            WpfMedia.Brush itemHover = dark ? FrozenBrush(255, 56, 62, 76) : FrozenBrush(255, 229, 236, 246);

            var menu = new WpfControls.ContextMenu {
                Background = menuBg,
                BorderBrush = menuBorder,
                BorderThickness = new Wpf.Thickness(1),
                Padding = new Wpf.Thickness(4),
                HasDropShadow = true,
                FontFamily = new WpfMedia.FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var menuTpl = new WpfControls.ControlTemplate(typeof(WpfControls.ContextMenu));
            var menuBd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border));
            menuBd.SetValue(WpfControls.Border.BackgroundProperty, new Wpf.TemplateBindingExtension(WpfControls.ContextMenu.BackgroundProperty));
            menuBd.SetValue(WpfControls.Border.BorderBrushProperty, new Wpf.TemplateBindingExtension(WpfControls.ContextMenu.BorderBrushProperty));
            menuBd.SetValue(WpfControls.Border.BorderThicknessProperty, new Wpf.TemplateBindingExtension(WpfControls.ContextMenu.BorderThicknessProperty));
            menuBd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(7));
            menuBd.SetValue(WpfControls.Border.PaddingProperty, new Wpf.TemplateBindingExtension(WpfControls.ContextMenu.PaddingProperty));
            var itemsPresenter = new Wpf.FrameworkElementFactory(typeof(WpfControls.ItemsPresenter));
            menuBd.AppendChild(itemsPresenter);
            menuTpl.VisualTree = menuBd;
            menu.Template = menuTpl;

            var itemTpl = new WpfControls.ControlTemplate(typeof(WpfControls.MenuItem));
            var itemBd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border));
            itemBd.Name = "itemBd";
            itemBd.SetValue(WpfControls.Border.BackgroundProperty, WpfMedia.Brushes.Transparent);
            itemBd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(5));
            itemBd.SetValue(WpfControls.Border.PaddingProperty, new Wpf.Thickness(10, 6, 12, 6));
            var headerPresenter = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
            headerPresenter.SetValue(WpfControls.ContentPresenter.ContentSourceProperty, "Header");
            headerPresenter.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
            itemBd.AppendChild(headerPresenter);
            itemTpl.VisualTree = itemBd;
            var hl = new Wpf.Trigger { Property = WpfControls.MenuItem.IsHighlightedProperty, Value = true };
            hl.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, itemHover, "itemBd"));
            itemTpl.Triggers.Add(hl);

            for (int i = 0; i < DurationOptions.Length; i++) {
                int idx = i;
                var mi = new WpfControls.MenuItem {
                    Header = (i == selectedDurationIndex ? "✓  " : "     ") + DurationOptions[i].MenuLabel,
                    Foreground = itemFg,
                    FontFamily = new WpfMedia.FontFamily("Microsoft YaHei UI"),
                    FontSize = 12,
                    Template = itemTpl,
                    Cursor = WpfInput.Cursors.Hand
                };
                mi.Click += (s, e) => onSelect(idx);
                menu.Items.Add(mi);
            }

            menu.Opened += (s, e) => {
                dropdownOpen = true;
                var src = Wpf.PresentationSource.FromVisual(menu) as WpfInterop.HwndSource;
                if (src != null) SetForegroundWindow(src.Handle);
            };
            menu.Closed += (s, e) => { dropdownOpen = false; };
            return menu;
        }

        private bool EnableLegacyAcrylicBlur(IntPtr hwnd, uint abgrTint)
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
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            } finally {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private void PositionBottomRight()
        {
            Rectangle areaPx = Screen.PrimaryScreen.WorkingArea;
            double scaleX = GetCurrentDpiScaleX();
            double scaleY = GetCurrentDpiScaleY();
            IntPtr hwnd = new WpfInterop.WindowInteropHelper(this).Handle;
            WinRect rect;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out rect)) {
                int winW = rect.Right - rect.Left;
                int winH = rect.Bottom - rect.Top;
                if (winW > 0 && winH > 0) {
                    int marginX = (int)Math.Round(18 * scaleX);
                    int marginY = (int)Math.Round(18 * scaleY);
                    SetWindowPos(hwnd, IntPtr.Zero, areaPx.Right - winW - marginX, areaPx.Bottom - winH - marginY,
                        0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    return;
                }
            }
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double h = ActualHeight > 0 ? ActualHeight : 124;
            Left = (areaPx.Right / scaleX) - w - 18;
            Top = (areaPx.Bottom / scaleY) - h - 18;
        }

        protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            WpfMedia.TextOptions.SetTextFormattingMode(this,
                newDpi.DpiScaleX < 1.5 ? WpfMedia.TextFormattingMode.Display : WpfMedia.TextFormattingMode.Ideal);
            PositionBottomRight();
        }

        private bool IsCursorInside()
        {
            IntPtr hwnd = new WpfInterop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return false;
            WinRect rect;
            WinPoint pt;
            if (!GetWindowRect(hwnd, out rect) || !GetCursorPos(out pt)) return false;
            return pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        }

        public void CloseImmediately()
        {
            if (IsClosed) return;
            closing = true;
            countdown.Stop();
            if (durationMenu != null) durationMenu.IsOpen = false;
            Close();
        }

        public void Dismiss()
        {
            if (closing || IsClosed) return;
            closing = true;
            countdown.Stop();
            if (durationMenu != null) durationMenu.IsOpen = false;
            Dispatcher.BeginInvoke(WpfThreading.DispatcherPriority.Normal, new Action(() => {
                if (!IsClosed) Close();
            }));
        }

        private void RunActionAndClose(Action action)
        {
            if (closing || IsClosed) return;
            closing = true;
            countdown.Stop();
            if (durationMenu != null) durationMenu.IsOpen = false;
            Dispatcher.BeginInvoke(WpfThreading.DispatcherPriority.Normal, new Action(() => {
                if (action != null) action();
                if (!IsClosed) Close();
            }));
        }

        public AlertCard(string level, string metric, string summary, bool canControl, Action<long> onMuteAlerts, Action<long> onPauseGuard)
            : this(level, metric, summary, canControl, onMuteAlerts, onPauseGuard, DetectDarkTheme())
        {
        }

        internal AlertCard(string level, string metric, string summary, bool canControl, Action<long> onMuteAlerts, Action<long> onPauseGuard, bool darkTheme)
        {
            dark = darkTheme;
            bool isCritical = level == "critical";
            bool isLow = level == "low";
            string badgeText = isCritical ? "临界预警" : isLow ? "低额度" : "额度预警";

            WpfMedia.Brush titleFg;
            WpfMedia.Brush summaryFg;
            WpfMedia.Brush closeFg;
            WpfMedia.Brush accentFg;
            WpfMedia.Brush badgeBg;
            WpfMedia.Brush badgeFg;
            WpfMedia.Brush primaryBg;
            WpfMedia.Brush primaryHover;
            WpfMedia.Brush primaryPress;
            WpfMedia.Brush pauseHover;
            WpfMedia.Brush pausePress;
            WpfMedia.Brush pauseBorder;

            if (dark) {
                titleFg = FrozenBrush(255, 252, 253, 255);
                summaryFg = FrozenBrush(255, 236, 240, 248);
                closeFg = FrozenBrush(255, 196, 202, 214);
                if (isCritical) {
                    accentFg = FrozenBrush(255, 248, 92, 92);
                    badgeBg = FrozenBrush(215, 92, 30, 34);
                    badgeFg = FrozenBrush(255, 255, 192, 192);
                    primaryBg = FrozenBrush(255, 226, 62, 62);
                    primaryHover = FrozenBrush(255, 240, 78, 78);
                    primaryPress = FrozenBrush(255, 198, 48, 48);
                    pauseHover = FrozenBrush(235, 118, 38, 42);
                    pausePress = FrozenBrush(250, 138, 46, 52);
                    pauseBorder = FrozenBrush(175, 248, 92, 92);
                } else if (isLow) {
                    accentFg = FrozenBrush(255, 251, 140, 52);
                    badgeBg = FrozenBrush(215, 92, 46, 18);
                    badgeFg = FrozenBrush(255, 255, 205, 150);
                    primaryBg = FrozenBrush(255, 234, 108, 28);
                    primaryHover = FrozenBrush(255, 246, 124, 44);
                    primaryPress = FrozenBrush(255, 206, 92, 20);
                    pauseHover = FrozenBrush(235, 114, 58, 24);
                    pausePress = FrozenBrush(250, 134, 68, 30);
                    pauseBorder = FrozenBrush(175, 251, 140, 52);
                } else {
                    accentFg = FrozenBrush(255, 245, 178, 36);
                    badgeBg = FrozenBrush(215, 86, 60, 18);
                    badgeFg = FrozenBrush(255, 254, 224, 126);
                    primaryBg = FrozenBrush(255, 217, 125, 12);
                    primaryHover = FrozenBrush(255, 232, 142, 24);
                    primaryPress = FrozenBrush(255, 192, 108, 8);
                    pauseHover = FrozenBrush(235, 108, 76, 24);
                    pausePress = FrozenBrush(250, 126, 90, 28);
                    pauseBorder = FrozenBrush(175, 245, 178, 36);
                }
            } else {
                titleFg = FrozenBrush(255, 18, 20, 26);
                summaryFg = FrozenBrush(255, 32, 37, 48);
                closeFg = FrozenBrush(255, 80, 88, 102);
                if (isCritical) {
                    accentFg = FrozenBrush(255, 220, 38, 38);
                    badgeBg = FrozenBrush(245, 254, 226, 226);
                    badgeFg = FrozenBrush(255, 185, 28, 28);
                    primaryBg = FrozenBrush(255, 220, 38, 38);
                    primaryHover = FrozenBrush(255, 200, 30, 30);
                    primaryPress = FrozenBrush(255, 178, 24, 24);
                    pauseHover = FrozenBrush(255, 254, 208, 208);
                    pausePress = FrozenBrush(255, 252, 190, 190);
                    pauseBorder = FrozenBrush(175, 220, 38, 38);
                } else if (isLow) {
                    accentFg = FrozenBrush(255, 234, 88, 12);
                    badgeBg = FrozenBrush(245, 255, 237, 213);
                    badgeFg = FrozenBrush(255, 194, 65, 12);
                    primaryBg = FrozenBrush(255, 234, 88, 12);
                    primaryHover = FrozenBrush(255, 214, 76, 8);
                    primaryPress = FrozenBrush(255, 190, 66, 6);
                    pauseHover = FrozenBrush(255, 254, 224, 192);
                    pausePress = FrozenBrush(255, 252, 208, 168);
                    pauseBorder = FrozenBrush(175, 234, 88, 12);
                } else {
                    accentFg = FrozenBrush(255, 217, 119, 6);
                    badgeBg = FrozenBrush(245, 254, 243, 199);
                    badgeFg = FrozenBrush(255, 180, 83, 9);
                    primaryBg = FrozenBrush(255, 217, 119, 6);
                    primaryHover = FrozenBrush(255, 198, 106, 4);
                    primaryPress = FrozenBrush(255, 176, 92, 4);
                    pauseHover = FrozenBrush(255, 254, 234, 172);
                    pausePress = FrozenBrush(255, 252, 222, 142);
                    pauseBorder = FrozenBrush(175, 217, 119, 6);
                }
            }

            Width = 440;
            SizeToContent = Wpf.SizeToContent.Height;
            WindowStyle = Wpf.WindowStyle.None;
            ResizeMode = Wpf.ResizeMode.NoResize;
            ShowActivated = false;
            ShowInTaskbar = false;
            Topmost = true;
            Background = WpfMedia.Brushes.Transparent;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            WpfMedia.TextOptions.SetTextRenderingMode(this, WpfMedia.TextRenderingMode.ClearType);
            WpfMedia.TextOptions.SetTextFormattingMode(this, WpfMedia.TextFormattingMode.Display);

            rootBorder = new WpfControls.Border {
                Background = dark ? FrozenBrush(65, 22, 24, 30) : FrozenBrush(65, 250, 251, 254),
                Padding = new Wpf.Thickness(18, 14, 16, 15),
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };
            WpfMedia.RenderOptions.SetClearTypeHint(rootBorder, WpfMedia.ClearTypeHint.Enabled);

            var stack = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Vertical };

            // Header row: QuotaGuard + severity pill + metric + close
            var header = new WpfControls.DockPanel { LastChildFill = false };
            var leftHeader = new WpfControls.StackPanel {
                Orientation = WpfControls.Orientation.Horizontal,
                VerticalAlignment = Wpf.VerticalAlignment.Center
            };
            leftHeader.Children.Add(new WpfControls.TextBlock {
                Text = "QuotaGuard",
                FontFamily = new WpfMedia.FontFamily("Segoe UI, Microsoft YaHei UI"),
                FontSize = 14,
                FontWeight = Wpf.FontWeights.SemiBold,
                Foreground = titleFg,
                VerticalAlignment = Wpf.VerticalAlignment.Center
            });
            leftHeader.Children.Add(new WpfControls.Border {
                Background = badgeBg,
                CornerRadius = new Wpf.CornerRadius(10),
                Padding = new Wpf.Thickness(8, 2, 8, 2),
                Margin = new Wpf.Thickness(8, 0, 0, 0),
                VerticalAlignment = Wpf.VerticalAlignment.Center,
                Child = new WpfControls.TextBlock {
                    Text = badgeText,
                    FontFamily = new WpfMedia.FontFamily("Microsoft YaHei UI"),
                    FontSize = 11,
                    FontWeight = Wpf.FontWeights.SemiBold,
                    Foreground = badgeFg
                }
            });
            WpfControls.DockPanel.SetDock(leftHeader, WpfControls.Dock.Left);
            header.Children.Add(leftHeader);

            var rightHeader = new WpfControls.StackPanel {
                Orientation = WpfControls.Orientation.Horizontal,
                VerticalAlignment = Wpf.VerticalAlignment.Center
            };
            if (!String.IsNullOrEmpty(metric)) {
                rightHeader.Children.Add(new WpfControls.TextBlock {
                    Text = metric,
                    FontFamily = new WpfMedia.FontFamily("Segoe UI"),
                    FontSize = 20,
                    FontWeight = Wpf.FontWeights.Bold,
                    Foreground = accentFg,
                    VerticalAlignment = Wpf.VerticalAlignment.Center,
                    Margin = new Wpf.Thickness(0, -1, 8, 0)
                });
            }
            var closeButton = CreateButton(
                "×",
                WpfMedia.Brushes.Transparent,
                dark ? FrozenBrush(42, 255, 255, 255) : FrozenBrush(28, 15, 23, 42),
                dark ? FrozenBrush(68, 255, 255, 255) : FrozenBrush(46, 15, 23, 42),
                closeFg,
                WpfMedia.Brushes.Transparent,
                26, 26, 6,
                Wpf.FontWeights.Normal,
                new Wpf.Thickness(0),
                "Segoe UI", 15);
            closeButton.Width = 26;
            closeButton.Click += (s, e) => Dismiss();
            rightHeader.Children.Add(closeButton);
            WpfControls.DockPanel.SetDock(rightHeader, WpfControls.Dock.Right);
            header.Children.Add(rightHeader);
            stack.Children.Add(header);

            // Reset time summary row
            stack.Children.Add(new WpfControls.TextBlock {
                Text = summary ?? "",
                FontFamily = new WpfMedia.FontFamily("Microsoft YaHei UI"),
                FontSize = 13,
                FontWeight = Wpf.FontWeights.Normal,
                Foreground = summaryFg,
                Margin = new Wpf.Thickness(0, 8, 0, 0),
                TextTrimming = Wpf.TextTrimming.CharacterEllipsis
            });

            // Action row
            var actions = new WpfControls.DockPanel {
                LastChildFill = false,
                Margin = new Wpf.Thickness(0, 14, 0, 0)
            };

            if (canControl && (onMuteAlerts != null || onPauseGuard != null)) {
                WpfMedia.Brush secBg = dark ? FrozenBrush(190, 52, 56, 68) : FrozenBrush(225, 242, 245, 250);
                WpfMedia.Brush secHover = dark ? FrozenBrush(225, 66, 72, 86) : FrozenBrush(245, 228, 235, 245);
                WpfMedia.Brush secPress = dark ? FrozenBrush(245, 78, 86, 102) : FrozenBrush(255, 214, 224, 238);
                WpfMedia.Brush secBorder = dark ? FrozenBrush(85, 255, 255, 255) : FrozenBrush(110, 148, 163, 184);
                WpfMedia.Brush secFg = dark ? FrozenBrush(255, 244, 246, 250) : FrozenBrush(255, 28, 32, 40);

                var leftButtons = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Horizontal };

                durationMenu = CreateDurationMenu(idx => {
                    selectedDurationIndex = idx;
                    for (int j = 0; j < durationMenu.Items.Count; j++) {
                        var mi = durationMenu.Items[j] as WpfControls.MenuItem;
                        if (mi != null) mi.Header = (j == idx ? "✓  " : "     ") + DurationOptions[j].MenuLabel;
                    }
                    if (durationButton != null) durationButton.Content = DurationOptions[idx].ShortLabel + " ▾";
                });

                durationButton = CreateButton(
                    DurationOptions[0].ShortLabel + " ▾",
                    secBg, secHover, secPress, secFg, secBorder,
                    92, 30, 6,
                    Wpf.FontWeights.Normal,
                    new Wpf.Thickness(10, 0, 10, 0),
                    "Microsoft YaHei UI", 12);
                durationButton.ToolTip = "选择免打扰或暂不工作的自动恢复时间（默认在下次额度重置后恢复）";
                WpfControls.ToolTipService.SetInitialShowDelay(durationButton, 250);
                WpfControls.ToolTipService.SetShowDuration(durationButton, 5000);
                durationButton.Click += (s, e) => {
                    if (closing || IsClosed || durationMenu == null) return;
                    durationMenu.PlacementTarget = durationButton;
                    durationMenu.Placement = WpfPrimitives.PlacementMode.Bottom;
                    durationMenu.VerticalOffset = 4;
                    durationMenu.IsOpen = true;
                };
                leftButtons.Children.Add(durationButton);

                if (onMuteAlerts != null) {
                    var muteAlertsButton = CreateButton(
                        "免打扰",
                        secBg, secHover, secPress, secFg, secBorder,
                        70, 30, 6,
                        Wpf.FontWeights.Normal,
                        new Wpf.Thickness(11, 0, 11, 0),
                        "Microsoft YaHei UI", 12);
                    muteAlertsButton.Margin = new Wpf.Thickness(8, 0, 0, 0);
                    muteAlertsButton.ToolTip = "仅关闭桌面弹窗提醒，仍继续向 Codex 模型同步低额度提示";
                    WpfControls.ToolTipService.SetInitialShowDelay(muteAlertsButton, 250);
                    WpfControls.ToolTipService.SetShowDuration(muteAlertsButton, 5000);
                    muteAlertsButton.Click += (s, e) => {
                        long ms = DurationOptions[selectedDurationIndex].DurationMs;
                        RunActionAndClose(() => onMuteAlerts(ms));
                    };
                    leftButtons.Children.Add(muteAlertsButton);
                }

                if (onPauseGuard != null) {
                    var pauseButton = CreateButton(
                        "暂不工作",
                        badgeBg, pauseHover, pausePress, badgeFg, pauseBorder,
                        82, 30, 6,
                        Wpf.FontWeights.Normal,
                        new Wpf.Thickness(11, 0, 11, 0),
                        "Microsoft YaHei UI", 12);
                    pauseButton.Margin = new Wpf.Thickness(8, 0, 0, 0);
                    pauseButton.ToolTip = "同时暂停桌面弹窗和 Codex 模型提醒，到期或下次重置后自动恢复";
                    WpfControls.ToolTipService.SetInitialShowDelay(pauseButton, 250);
                    WpfControls.ToolTipService.SetShowDuration(pauseButton, 5000);
                    pauseButton.Click += (s, e) => {
                        long ms = DurationOptions[selectedDurationIndex].DurationMs;
                        RunActionAndClose(() => onPauseGuard(ms));
                    };
                    leftButtons.Children.Add(pauseButton);
                }

                WpfControls.DockPanel.SetDock(leftButtons, WpfControls.Dock.Left);
                actions.Children.Add(leftButtons);
            }

            dismissButton = CreateButton(
                "知道了 · 10s",
                primaryBg, primaryHover, primaryPress,
                WpfMedia.Brushes.White,
                WpfMedia.Brushes.Transparent,
                98, 30, 6,
                Wpf.FontWeights.SemiBold,
                new Wpf.Thickness(12, 0, 12, 0),
                "Microsoft YaHei UI", 12);
            dismissButton.Click += (s, e) => Dismiss();
            WpfControls.DockPanel.SetDock(dismissButton, WpfControls.Dock.Right);
            actions.Children.Add(dismissButton);

            stack.Children.Add(actions);
            rootBorder.Child = stack;
            Content = rootBorder;

            PositionBottomRight();

            SourceInitialized += (s, e) => {
                IntPtr hwnd = new WpfInterop.WindowInteropHelper(this).Handle;
                var src = WpfInterop.HwndSource.FromHwnd(hwnd);
                if (src != null && src.CompositionTarget != null) {
                    src.CompositionTarget.BackgroundColor = WpfMedia.Colors.Transparent;
                    double dpiScale = src.CompositionTarget.TransformToDevice.M11;
                    WpfMedia.TextOptions.SetTextFormattingMode(this,
                        dpiScale < 1.5 ? WpfMedia.TextFormattingMode.Display : WpfMedia.TextFormattingMode.Ideal);
                }
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW);

                bool dwmRounded = false;
                bool frosted = false;
                try {
                    int darkFlag = dark ? 1 : 0;
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

                    int pref = DWMWCP_ROUND;
                    dwmRounded = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0;

                    var margins = new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    int backdrop = DWMSBT_TRANSIENTWINDOW;
                    frosted = DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0
                        && DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0;
                    if (!frosted) {
                        uint legacyTint = dark ? 0xCC181A20u : 0xD8FAFBFDu;
                        frosted = DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0
                            && EnableLegacyAcrylicBlur(hwnd, legacyTint);
                        if (frosted) rootBorder.Background = WpfMedia.Brushes.Transparent;
                    }
                } catch {
                    // Fall back to solid high-contrast card on older Windows versions.
                }
                if (!frosted) {
                    rootBorder.Background = dark ? FrozenBrush(255, 26, 28, 35) : FrozenBrush(255, 250, 251, 254);
                    rootBorder.BorderBrush = dark ? FrozenBrush(75, 255, 255, 255) : FrozenBrush(95, 148, 163, 184);
                    rootBorder.BorderThickness = new Wpf.Thickness(1);
                }
                if (!dwmRounded) {
                    rootBorder.CornerRadius = new Wpf.CornerRadius(8);
                }
            };

            Loaded += (s, e) => PositionBottomRight();

            countdown = new WpfThreading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            countdown.Tick += (s, e) => {
                if (closing || IsClosed) {
                    countdown.Stop();
                    return;
                }
                if (dropdownOpen || IsCursorInside()) return;
                remainingTicks--;
                if (remainingTicks <= 0) {
                    Dismiss();
                } else {
                    int sec = (int)Math.Ceiling(remainingTicks / 4.0);
                    if (sec != lastDisplayedSeconds) {
                        lastDisplayedSeconds = sec;
                        dismissButton.Content = "知道了 · " + sec + "s";
                    }
                }
            };
            countdown.Start();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            closing = true;
            countdown.Stop();
            if (durationMenu != null) durationMenu.IsOpen = false;
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            IsClosed = true;
            closing = true;
            countdown.Stop();
            base.OnClosed(e);
        }
    }

    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem health = new ToolStripMenuItem();
    private readonly ToolStripMenuItem balance = new ToolStripMenuItem();
    private readonly ToolStripMenuItem sampled = new ToolStripMenuItem();
    private readonly ToolStripMenuItem modeItem = new ToolStripMenuItem("模型干预模式");
    private readonly ToolStripMenuItem muteItem = new ToolStripMenuItem("提醒控制");
    private readonly Timer timer = new Timer { Interval = 2000 };
    private readonly ConcurrentQueue<string> messages = new ConcurrentQueue<string>();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Process worker = new Process();
    private readonly string pauseFile;
    private readonly string muteFile;
    private readonly string settingsFile;
    private const uint WM_NULL = 0x0000;
    private static readonly MethodInfo NotifyIconShowContextMenu =
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);

    private AlertCard activeCard;
    private Process client;
    private Reading current;
    private Color color;
    private int menuClosedTick;
    private bool hasMenuClosed;
    private bool closing;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private void ShowState(Color next, string title, string nextBalance)
    {
        string nextHealth = "QuotaGuard · " + title;
        if (health.Text != nextHealth) health.Text = nextHealth;
        if (balance.Text != nextBalance) balance.Text = nextBalance;
        string tooltip = nextHealth + (nextBalance.Length > 0 ? "\n" + nextBalance : "");
        string clipped = tooltip.Length > 63 ? tooltip.Substring(0, 63) : tooltip;
        if (tray.Text != clipped) tray.Text = clipped;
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
        if (activeCard != null && !activeCard.IsClosed) activeCard.CloseImmediately();
        activeCard = null;
    }

    private void ShowTrayMenu()
    {
        if (NotifyIconShowContextMenu != null) {
            try {
                NotifyIconShowContextMenu.Invoke(tray, null);
                return;
            } catch {
                // Fall back to explicit Win32 foregrounding below.
            }
        }
        IntPtr handle = menu.Handle;
        SetForegroundWindow(handle);
        menu.Show(Cursor.Position);
        PostMessage(handle, WM_NULL, IntPtr.Zero, IntPtr.Zero);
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
        bool canControl = !String.IsNullOrEmpty(reading.muteId) && reading.limiting != null && reading.limiting.reset.HasValue;
        string targetId = reading.muteId;
        long targetReset = canControl ? reading.limiting.reset.Value : 0;
        activeCard = new AlertCard(level, metric, summary, canControl,
            durationMs => SetSuppress(targetId, targetReset, "alerts", durationMs),
            durationMs => SetSuppress(targetId, targetReset, "paused", durationMs));
        activeCard.Closed += (sender, e) => {
            if (activeCard == sender) activeCard = null;
        };
        activeCard.Show();
    }

    private string ReadAdvisoryMode()
    {
        try {
            if (!File.Exists(settingsFile)) return "default";
            var map = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsFile, Encoding.UTF8));
            object raw;
            if (map != null && map.TryGetValue("advisoryMode", out raw) && raw is string) {
                string val = (string)raw;
                foreach (var opt in ModeOptions) {
                    if (opt.Key == val) return val;
                }
            }
        } catch (Exception) {
            // Missing or unreadable settings fall back to default mode.
        }
        return "default";
    }

    private void SetAdvisoryMode(string mode)
    {
        Dictionary<string, object> map;
        try {
            if (File.Exists(settingsFile)) {
                map = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsFile, Encoding.UTF8));
                if (map == null) map = new Dictionary<string, object>();
            } else {
                map = new Dictionary<string, object>();
            }
        } catch (Exception error) {
            MessageBox.Show("无法解析现有配置文件：" + error.Message, "无法保存模式设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        map["advisoryMode"] = mode;
        string dir = Path.GetDirectoryName(settingsFile);
        if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = settingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp, json.Serialize(map), new UTF8Encoding(false));
            if (File.Exists(settingsFile)) File.Replace(temp, settingsFile, null);
            else File.Move(temp, settingsFile);
            UpdateModeMenu();
        } catch (Exception error) {
            MessageBox.Show(error.Message, "无法保存模式设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        } finally {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private void UpdateModeMenu()
    {
        while (modeItem.DropDownItems.Count > 0) modeItem.DropDownItems[0].Dispose();
        string active = ReadAdvisoryMode();
        string activeShort = "默认模式";
        foreach (var opt in ModeOptions) {
            if (opt.Key == active) activeShort = opt.ShortLabel;
            string key = opt.Key;
            var item = new ToolStripMenuItem(opt.MenuLabel) {
                Checked = (opt.Key == active),
                ToolTipText = opt.Description
            };
            item.Click += (sender, e) => SetAdvisoryMode(key);
            modeItem.DropDownItems.Add(item);
        }
        modeItem.Text = "模型干预模式 · " + activeShort;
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
            if (muteItem.Enabled) muteItem.Enabled = false;
            CloseActiveCard();
            ShowState(Color.Firebrick, "监控已退出，请检查登录和配置", "");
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
        string nextSampled = "上次采样 " + DateTimeOffset.FromUnixTimeMilliseconds(current.sampledAt).LocalDateTime.ToString("MM-dd HH:mm:ss");
        if (sampled.Text != nextSampled) sampled.Text = nextSampled;
        if (now >= current.validUntil || now < current.sampledAt) {
            if (muteItem.Enabled) muteItem.Enabled = false;
            ShowState(Color.DarkOrange, "运行中，数据已过期", "");
        } else if (current.state != "ok" || current.windows == null || current.windows.Length == 0) {
            if (muteItem.Enabled) muteItem.Enabled = false;
            string fallback = current.state == "unavailable" ? "额度不可用，请检查登录" : "读取失败，等待重试";
            ShowState(Color.Firebrick, current.failureLabel ?? fallback, "");
        } else {
            var labels = new System.Collections.Generic.List<string>();
            foreach (var window in current.windows) {
                if (window.reset == null || window.reset > now) labels.Add(window.label);
            }
            string nextBalance = String.Join("  ·  ", labels);
            if (labels.Count == 0) {
                if (muteItem.Enabled) muteItem.Enabled = false;
                ShowState(Color.DarkOrange, "等待重置后的新数据", "");
                return;
            }
            var record = ReadMute();
            long unusedUntil;
            bool muted = TryGetAlertMutedUntil(record, current.muteId, current.limiting == null ? null : current.limiting.reset, now, out unusedUntil);
            int pausedCount = 0;
            int quietCount = 0;
            bool nextMuteEnabled = false;
            foreach (var window in current.windows) {
                if (String.IsNullOrEmpty(window.muteId) || !(window.reset > now)) continue;
                nextMuteEnabled = true;
                if (TryGetGuardPausedUntil(record, window.muteId, window.reset, now, out unusedUntil)) pausedCount++;
                else if (TryGetAlertMutedUntil(record, window.muteId, window.reset, now, out unusedUntil)) quietCount++;
            }
            if (muteItem.Enabled != nextMuteEnabled) muteItem.Enabled = nextMuteEnabled;
            string statusTitle = pausedCount > 0 ? "监控中 · " + pausedCount + " 个窗口已暂停"
                : quietCount > 0 ? "监控中 · " + quietCount + " 个窗口免打扰"
                : "监控中";
            ShowState(current.level == "normal" ? Color.SeaGreen : Color.DarkOrange, statusTitle, nextBalance);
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

    private QuotaGuardTray(string[] args, Process active, string pausePath, string mutePath, string settingsPath)
    {
        client = active;
        pauseFile = pausePath;
        muteFile = mutePath;
        settingsFile = settingsPath;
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
        UpdateModeMenu();
        menu.Items.AddRange(new ToolStripItem[] { health, balance, sampled, new ToolStripSeparator(), modeItem, muteItem });
        menu.Items.Add("退出监控…", null, (sender, e) => {
            if (MessageBox.Show("本次暂停监控。新启动 Codex 后将自动恢复。", "退出 QuotaGuard？",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
                File.WriteAllText(pauseFile, "");
                ExitThread();
            }
        });
        menu.Opening += (sender, e) => { RefreshStatus(); UpdateModeMenu(); UpdateMuteMenu(); };
        menu.Closed += (sender, e) => {
            menuClosedTick = Environment.TickCount;
            hasMenuClosed = true;
        };
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (sender, e) => {
            if (e.Button != MouseButtons.Left) return;
            if (menu.Visible) {
                menu.Close();
                return;
            }
            if (hasMenuClosed && unchecked(Environment.TickCount - menuClosedTick) < 250) {
                return;
            }
            ShowTrayMenu();
        };
        ShowState(Color.SteelBlue, "正在启动", "");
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

    [DllImport("user32.dll")]
    private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    private static void EnableDpiAwareness()
    {
        try {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4)) != IntPtr.Zero) return;
        } catch {
        }
        try { SetProcessDPIAware(); } catch { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 2;
        try {
            EnableDpiAwareness();
            string pause = Path.Combine(args[2], "quota-guard", "paused");
            string mute = Path.Combine(args[2], "quota-guard", "mute.json");
            string settings = Path.Combine(args[2], "quota-guard", "settings.json");
            DateTime pausedAt = File.Exists(pause) ? File.GetLastWriteTimeUtc(pause) : DateTime.MinValue;
            Process active = FindClient(0, pausedAt);
            if (active == null) return 0;
            Application.EnableVisualStyles();
            using (var app = new QuotaGuardTray(args, active, pause, mute, settings)) Application.Run(app);
            return 0;
        } catch (Exception error) {
            MessageBox.Show(error.Message, "Codex Quota Guard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
