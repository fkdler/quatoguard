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

    private sealed class MuteRecord
    {
        public string id { get; set; }
        public Dictionary<string, long> windows { get; set; }
    }

    private sealed class AlertCard : Form
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private readonly Color accent;
        private readonly Font titleFont;
        private readonly Button dismissButton;
        private readonly Timer countdown = new Timer { Interval = 1000 };
        private int remainingSeconds = 10;
        private bool closing;

        protected override bool ShowWithoutActivation { get { return true; } }

        private void Dismiss()
        {
            if (closing || IsDisposed) return;
            closing = true;
            countdown.Stop();
            if (IsHandleCreated) BeginInvoke(new Action(Close));
            else Close();
        }

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        public AlertCard(string title, string summary, string detail, Color accentColor, bool canMute, Action onMute)
        {
            accent = accentColor;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.White;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(376, 152);
            DoubleBuffered = true;

            titleFont = new Font(Font, FontStyle.Bold);
            var titleLabel = new Label {
                Text = title,
                Font = titleFont,
                ForeColor = Color.FromArgb(24, 24, 27),
                Location = new Point(16, 14),
                Size = new Size(344, 22),
                AutoEllipsis = true
            };
            var summaryLabel = new Label {
                Text = summary,
                ForeColor = Color.FromArgb(39, 39, 42),
                Location = new Point(16, 40),
                Size = new Size(344, 22),
                AutoEllipsis = true
            };
            var detailLabel = new Label {
                Text = detail,
                ForeColor = Color.FromArgb(82, 82, 91),
                Location = new Point(16, 66),
                Size = new Size(344, 36)
            };

            dismissButton = new Button {
                Text = "知道了 (" + remainingSeconds + "s)",
                Size = new Size(104, 30),
                Location = new Point(256, 108)
            };
            dismissButton.Click += (sender, e) => Dismiss();

            Controls.Add(titleLabel);
            Controls.Add(summaryLabel);
            Controls.Add(detailLabel);
            Controls.Add(dismissButton);

            if (canMute && onMute != null) {
                var muteButton = new Button {
                    Text = "本窗口免打扰",
                    Size = new Size(116, 30),
                    Location = new Point(132, 108)
                };
                muteButton.Click += (sender, e) => {
                    if (closing || IsDisposed) return;
                    closing = true;
                    countdown.Stop();
                    Action finish = () => {
                        onMute();
                        if (!IsDisposed) Close();
                    };
                    if (IsHandleCreated) BeginInvoke(finish);
                    else finish();
                };
                Controls.Add(muteButton);
            }

            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);

            countdown.Tick += (sender, e) => {
                if (closing || IsDisposed || dismissButton.IsDisposed) {
                    countdown.Stop();
                    return;
                }
                if (ClientRectangle.Contains(PointToClient(Cursor.Position))) return;
                remainingSeconds--;
                if (remainingSeconds <= 0) {
                    Dismiss();
                } else {
                    dismissButton.Text = "知道了 (" + remainingSeconds + "s)";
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
            using (var bar = new SolidBrush(accent)) {
                e.Graphics.FillRectangle(bar, 0, 0, ClientSize.Width, 4);
            }
            using (var border = new Pen(Color.FromArgb(212, 212, 216), 1)) {
                e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                countdown.Dispose();
                titleFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem health = new ToolStripMenuItem();
    private readonly ToolStripMenuItem balance = new ToolStripMenuItem();
    private readonly ToolStripMenuItem sampled = new ToolStripMenuItem();
    private readonly ToolStripMenuItem muteItem = new ToolStripMenuItem("额度窗口免打扰");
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

    private static bool IsMuted(MuteRecord record, string id, long? reset)
    {
        long saved;
        return !String.IsNullOrEmpty(id) && (record.id == id ||
            (record.windows != null && record.windows.TryGetValue(id, out saved) && saved == reset));
    }

    private void SetMuted(string id, long reset, bool enabled)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (String.IsNullOrEmpty(id) || reset <= now) return;
        var record = ReadMute();
        if (record.windows == null) record.windows = new Dictionary<string, long>();
        foreach (string key in new List<string>(record.windows.Keys)) {
            if (record.windows[key] <= now) record.windows.Remove(key);
        }
        if (record.id == id) record.id = null;
        if (enabled) record.windows[id] = reset;
        else record.windows.Remove(id);

        string temp = muteFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp, json.Serialize(record), new UTF8Encoding(false));
            if (File.Exists(muteFile)) File.Replace(temp, muteFile, null);
            else File.Move(temp, muteFile);
            CloseActiveCard();
            RefreshStatus();
        } catch (Exception error) {
            MessageBox.Show(error.Message, "无法保存免打扰设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        } finally {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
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
        string title = level == "critical" ? "Codex Quota Guard · 临界额度提醒"
            : level == "low" ? "Codex Quota Guard · 低额度收尾提醒"
            : "Codex Quota Guard · 额度预警";
        Color accent = level == "critical" ? Color.Firebrick : Color.DarkOrange;
        string summary = balance.Text;
        if (reading.limiting != null) {
            summary = reading.limiting.label + "剩余 " + reading.limiting.remaining + "% · " + FormatReset(reading.limiting.reset, now);
        }
        double wrapUp = reading.wrapUp > 0 ? reading.wrapUp : 10;
        string detail = level == "critical"
            ? "额度紧张，建议及时保存进度。Codex 可结合剩余工作和重置时间决定是否继续。"
            : level == "low"
            ? "建议提前安排可恢复的检查点。Codex 会在适用的工具完成事件收到额度提示。"
            : "剩余 " + wrapUp + "% 时将提示 Codex 评估剩余工作。免打扰会同时关闭该窗口的弹窗和模型提醒。";
        bool canMute = !String.IsNullOrEmpty(reading.muteId) && reading.limiting != null && reading.limiting.reset.HasValue;
        activeCard = new AlertCard(title, summary, detail, accent, canMute,
            () => SetMuted(reading.muteId, reading.limiting.reset.Value, true));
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
            bool muted = IsMuted(record, window.muteId, window.reset);
            var item = new ToolStripMenuItem(window.name + (muted ? " · 点击恢复" : " · 点击静音"));
            item.Checked = muted;
            string id = window.muteId;
            long reset = window.reset.Value;
            item.Click += (sender, e) => SetMuted(id, reset, !muted);
            muteItem.DropDownItems.Add(item);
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
            bool muted = IsMuted(record, current.muteId, current.limiting == null ? null : current.limiting.reset);
            int quiet = 0;
            foreach (var window in current.windows) {
                if (String.IsNullOrEmpty(window.muteId) || !(window.reset > now)) continue;
                muteItem.Enabled = true;
                if (IsMuted(record, window.muteId, window.reset)) quiet++;
            }
            string statusTitle = quiet > 0 ? "监控中 · " + quiet + " 个窗口已静音" : "监控中";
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
