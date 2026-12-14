using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static class Setup
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0].StartsWith("--extract", StringComparison.Ordinal))
            {
                bool fromImage = args.Length == 3 && args[0] == "--extract-image";
                bool fromDrive = args.Length == 3 && args[0] == "--extract-drive";
                if (!fromImage && !fromDrive && !(args.Length == 2 && args[0] == "--extract"))
                    return 2;
                using (var reader = new DiscReader(fromImage ? args[1] : null, fromDrive ? args[1] : null))
                    DiscExtractor.Extract(reader, args[args.Length - 1], _ => { }, CancellationToken.None);
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool elevated = args.Length == 2 && args[0] == "--elevated-drive";
            bool image = args.Length == 2 && args[0] == "--image";
            if (args.Length != 0 && !elevated && !image && !(args.Length == 2 && args[0] == "--drive"))
                return 2;

            // A normal launch always reads the disc that contains this executable.
            string drive = args.Length == 0 ? Path.GetPathRoot(Application.ExecutablePath) : args[1];
            try
            {
                using var reader = image ? new DiscReader(args[1]) : new DiscReader(null, drive);
                using var form = new SetupWindow(reader);
                Application.Run(form);
            }
            catch (System.ComponentModel.Win32Exception ex) when (!image && !elevated && ex.NativeErrorCode == 5)
            {
                if (MessageBox.Show("Windows 要求提升权限才能读取光驱。以管理员身份重新打开？", "读取光驱",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return 1;
                string letter = Path.GetPathRoot(drive).Substring(0, 2);
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--elevated-drive " + letter)
                    { UseShellExecute = true, Verb = "runas" });
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (args.Length == 0 || !args[0].StartsWith("--extract"))
                MessageBox.Show(ex.Message, "光盘文件", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else
                Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}

internal sealed class SetupWindow : Form
{
    static readonly Color Ink = Color.FromArgb(26, 26, 26);
    static readonly Color Muted = Color.FromArgb(93, 93, 93);
    static readonly Color Accent = Color.FromArgb(0, 103, 192);
    static readonly Color Line = Color.FromArgb(224, 224, 224);
    readonly DiscReader reader;
    readonly Action<string> launch;
    readonly TextBox target = new TextBox { BorderStyle = BorderStyle.None };
    readonly Button browse = new SetupButton(), start = new SetupButton(true), cancel = new SetupButton();
    readonly Label status = new Label(), percent = new Label();
    readonly SetupProgress bar = new SetupProgress();
    CancellationTokenSource? operation;
    bool closeAfterCancel;
    bool completed;

    internal SetupWindow(DiscReader reader, Action<string>? openFile = null)
    {
        this.reader = reader;
        launch = openFile ?? (path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" }));
        var profile = reader.Info.Reader;
        bool direct = profile.DirectOpen;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        ForeColor = Ink;
        BackColor = Color.White;
        Text = profile.Name;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        int progressTop = direct ? 74 : 116;
        ClientSize = new Size(504, progressTop + 126);
        var title = new Label
        {
            Text = direct ? "正在打开 " + (profile.HasMedia ? Path.GetFileName(profile.Media) : reader.Info.Title)
                : "解压到",
            Font = new Font(Font.FontFamily, 13, FontStyle.Bold),
            AutoEllipsis = true,
            UseMnemonic = false,
            Bounds = new Rectangle(21, 21, 462, 32),
        };
        Controls.Add(title);
        if (!direct)
        {
            var field = new Panel { Bounds = new Rectangle(24, 61, 360, 34), BackColor = Color.White };
            field.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var outline = Rounded(field.Width, field.Height, 4);
                using var pen = new Pen(Line);
                e.Graphics.DrawPath(pen, outline);
                using var bottom = new Pen(target.Focused ? Accent : Color.FromArgb(135, 135, 135), target.Focused ? 2 : 1);
                e.Graphics.DrawLine(bottom, 3, field.Height - 2, field.Width - 4, field.Height - 2);
            };
            target.SetBounds(10, 7, 340, 22);
            target.AccessibleName = "解压位置";
            target.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), reader.Info.Title);
            target.GotFocus += (s, e) => field.Invalidate();
            target.LostFocus += (s, e) => field.Invalidate();
            field.Controls.Add(target);
            browse.Text = "浏览…";
            browse.SetBounds(392, 61, 88, 34);
            browse.Click += (s, e) =>
            {
                using var dialog = new FolderBrowserDialog { Description = "选择解压位置，将在其中新建文件夹" };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    target.Text = Path.Combine(dialog.SelectedPath, reader.Info.Title);
            };
            Controls.AddRange(new Control[] { field, browse });
        }

        status.ForeColor = percent.ForeColor = Muted;
        status.AutoEllipsis = true;
        status.UseMnemonic = false;
        status.Text = "准备就绪";
        status.SetBounds(21, progressTop, 388, 24);
        percent.Text = "0%";
        percent.TextAlign = ContentAlignment.TopRight;
        percent.SetBounds(410, progressTop, 72, 24);
        bar.SetBounds(24, progressTop + 27, 456, 5);

        var footer = new Panel { Bounds = new Rectangle(0, progressTop + 54, 504, 72), BackColor = Color.FromArgb(246, 246, 246) };
        footer.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Line });
        cancel.Text = "取消";
        cancel.SetBounds(388, 19, 92, 33);
        cancel.Click += (s, e) => Close();
        footer.Controls.Add(cancel);
        if (!direct)
        {
            start.Text = "解压";
            start.SetBounds(288, 19, 92, 33);
            start.Click += async (s, e) => await StartAsync();
            footer.Controls.Add(start);
            AcceptButton = start;
        }
        CancelButton = cancel;
        Controls.AddRange(new Control[] { status, percent, bar, footer });
        Shown += async (s, e) =>
        {
            if (direct)
                await StartAsync();
            else
                start.Focus();
        };
        FormClosing += (s, e) =>
        {
            if (operation == null)
                return;
            e.Cancel = true;
            closeAfterCancel = true;
            operation.Cancel();
            cancel.Enabled = false;
            status.Text = "正在取消…";
        };
        ResumeLayout(false);
        PerformLayout();
    }

    async Task StartAsync()
    {
        if (operation != null || completed)
            return;
        var profile = reader.Info.Reader;
        if (!profile.DirectOpen && string.IsNullOrWhiteSpace(target.Text))
        {
            status.Text = "请选择解压位置。";
            return;
        }
        operation = new CancellationTokenSource();
        var token = operation.Token;
        start.Enabled = target.Enabled = browse.Enabled = false;
        double completedWork = 0;
        var clock = Stopwatch.StartNew();
        var estimate = new SetupTimeEstimate();
        using var timer = new System.Windows.Forms.Timer { Interval = 500 };
        timer.Tick += (_, _) =>
        {
            if (token.IsCancellationRequested || completed) return;
            double value = Volatile.Read(ref completedWork);
            SetProgress((int)value, estimate.Remaining(clock.Elapsed.TotalSeconds, value));
        };
        SetProgress(0);
        timer.Start();
        try
        {
            string requested = profile.DirectOpen
                ? Path.Combine(Path.GetTempPath(), "DiscImageStudio-" + Guid.NewGuid().ToString("N"))
                : target.Text.Trim();
            string destination = await Task.Run(() => DiscExtractor.Extract(reader, requested, p => Volatile.Write(ref completedWork, p), token,
                mediaOnly: profile.DirectOpen && profile.HasMedia));
            completed = true;
            SetProgress(100);
            if (!token.IsCancellationRequested && profile.Action != DvdReaderAction.Recover)
            {
                try
                {
                    string path = destination;
                    if (profile.HasMedia)
                    {
                        path = Path.GetFullPath(Path.Combine(destination, profile.Media));
                        if (!path.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            || !DvdReaderProfile.Matches(profile.Action, path) || !File.Exists(path))
                            throw new FileNotFoundException("未找到指定的媒体文件。");
                    }
                    launch(path);
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, "文件已解压，但无法自动打开。\r\n" + destination + "\r\n\r\n" + error.Message,
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            timer.Stop();
            status.Text = "解压未完成";
            if (!token.IsCancellationRequested)
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            timer.Stop();
            operation.Dispose();
            operation = null;
            if (profile.DirectOpen || closeAfterCancel || (completed && profile.Action != DvdReaderAction.Recover))
                Close();
            else if (completed)
            {
                start.Visible = false;
                cancel.Text = "完成";
                AcceptButton = cancel;
                cancel.Focus();
            }
            else
                start.Enabled = target.Enabled = browse.Enabled = true;
        }
    }

    void SetProgress(int value, string? remaining = null)
    {
        bar.Value = value;
        bar.Invalidate();
        percent.Text = value + "%";
        string phase = value < 80 ? "正在读取文件" : value < 85 ? "正在校验文件" : "正在解压";
        status.Text = value >= 100 ? "解压完成" : phase + " · " + (remaining ?? "正在估算剩余时间…");
    }

    static GraphicsPath Rounded(int width, int height, int radius)
    {
        var shape = new GraphicsPath();
        int d = 2 * radius;
        shape.AddArc(0, 0, d, d, 180, 90);
        shape.AddArc(width - d - 1, 0, d, d, 270, 90);
        shape.AddArc(width - d - 1, height - d - 1, d, d, 0, 90);
        shape.AddArc(0, height - d - 1, d, d, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    sealed class SetupProgress : ProgressBar
    {
        public SetupProgress()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.White;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var track = Rounded(Width, Height, Math.Max(1, (Height - 1) / 2));
            using var background = new SolidBrush(Line);
            using var fill = new SolidBrush(Accent);
            e.Graphics.FillPath(background, track);
            e.Graphics.SetClip(track);
            e.Graphics.FillRectangle(fill, 0, 0, Width * Value / Maximum, Height);
        }
    }

    sealed class SetupButton : Button
    {
        readonly bool primary;
        bool hover, down;

        public SetupButton(bool primary = false)
        {
            this.primary = primary;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color surface = primary ? Accent : Color.White;
            if (!Enabled)
                surface = Color.FromArgb(237, 237, 237);
            else if (down || hover)
                surface = primary ? ControlPaint.Light(Accent, down ? .28f : .12f)
                    : Color.FromArgb(down ? 232 : 246, down ? 232 : 246, down ? 232 : 246);
            using var outline = Rounded(Width, Height, 4);
            using var fill = new SolidBrush(surface);
            using var pen = new Pen(Focused && ShowFocusCues ? Ink : primary && Enabled ? surface : Line);
            e.Graphics.FillPath(fill, outline);
            e.Graphics.DrawPath(pen, outline);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, !Enabled ? Muted : primary ? Color.White : Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
