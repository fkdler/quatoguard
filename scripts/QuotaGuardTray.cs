using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// A Windows GUI entry point for the scheduled task. Only the Node worker reads Codex data.
internal sealed class QuotaGuardTray : ApplicationContext
{
    private sealed class Window
    {
        public string label { get; set; }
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
    }

    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem health = new ToolStripMenuItem();
    private readonly ToolStripMenuItem balance = new ToolStripMenuItem();
    private readonly ToolStripMenuItem sampled = new ToolStripMenuItem();
    private readonly Timer timer = new Timer { Interval = 2000 };
    private readonly ConcurrentQueue<string> messages = new ConcurrentQueue<string>();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Process worker = new Process();
    private Reading current;
    private Color color;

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

    private void RefreshStatus()
    {
        if (worker.HasExited) {
            balance.Text = "";
            ShowState(Color.Firebrick, "监控已退出，请检查登录和配置");
            timer.Stop();
            return;
        }
        string line;
        bool alert = false;
        while (messages.TryDequeue(out line)) {
            current = json.Deserialize<Reading>(line);
            alert = current.alert;
        }
        if (current == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        sampled.Text = "上次采样 " + DateTimeOffset.FromUnixTimeMilliseconds(current.sampledAt).LocalDateTime.ToString("MM-dd HH:mm:ss");
        balance.Text = "";
        if (now >= current.validUntil || now < current.sampledAt) {
            ShowState(Color.DarkOrange, "运行中，数据已过期");
        } else if (current.state != "ok" || current.windows.Length == 0) {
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
            ShowState(current.level == "normal" ? Color.SeaGreen : Color.DarkOrange, "监控中");
            if (alert) tray.ShowBalloonTip(5000, "Codex Quota Guard", balance.Text, ToolTipIcon.Warning);
        }
    }

    private static string QuotePath(string path)
    {
        string trimmed = path.TrimEnd('\\');
        return "\"" + trimmed + new string('\\', 2 * (path.Length - trimmed.Length)) + "\"";
    }

    private QuotaGuardTray(string[] args)
    {
        worker.StartInfo = new ProcessStartInfo {
            FileName = args[0],
            Arguments = QuotePath(args[1]) + " run " + QuotePath(args[2]) + " --tray",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        worker.OutputDataReceived += (sender, e) => { if (e.Data != null) messages.Enqueue(e.Data); };
        worker.Start();
        worker.BeginOutputReadLine();
        menu.Items.AddRange(new ToolStripItem[] { health, balance, sampled, new ToolStripSeparator() });
        menu.Items.Add("退出监控…", null, (sender, e) => {
            if (MessageBox.Show("退出后将暂停额度刷新，下次登录时自动启动。", "退出 QuotaGuard？",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                ExitThread();
        });
        menu.Opening += (sender, e) => RefreshStatus();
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
        if (disposing) {
            timer.Dispose();
            tray.Visible = false;
            if (tray.Icon != null) tray.Icon.Dispose();
            tray.Dispose();
            menu.Dispose();
            if (!worker.HasExited) {
                worker.StandardInput.Close();
                if (!worker.WaitForExit(3000)) worker.Kill();
            }
            worker.Dispose();
        }
        base.Dispose(disposing);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 2;
        Application.EnableVisualStyles();
        try {
            using (var app = new QuotaGuardTray(args)) Application.Run(app);
            return 0;
        } catch (Exception error) {
            MessageBox.Show(error.Message, "Codex Quota Guard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
