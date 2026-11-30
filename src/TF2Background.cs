// TF2Background - pick the background of the Jonsbo TF2-360SC cooler screen.
// Writes <exe dir>\tf2lite.ini (background=<path>, layout=1..8 for your own images); the running "TF2Lite.exe monitor" picks it up
// within a few seconds, pushes the file and re-sends the data theme. Never talks to the device itself
// (the player accepts a single TCP client, which the monitor owns).
// C#5 syntax only - compiled with .NET Framework csc.exe
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

static class Palette
{
    public static readonly Color Bg = Color.FromArgb(0x1C, 0x1C, 0x1C);
    public static readonly Color Card = Color.FromArgb(0x2B, 0x2B, 0x2B);
    public static readonly Color CardBorder = Color.FromArgb(0x35, 0x35, 0x35);
    public static readonly Color Control = Color.FromArgb(0x3A, 0x3A, 0x3A);
    public static readonly Color ControlHover = Color.FromArgb(0x47, 0x47, 0x47);
    public static readonly Color Text = Color.White;
    public static readonly Color Subtle = Color.FromArgb(0xA8, 0xA8, 0xA8);
    public static readonly Color Accent = Color.FromArgb(0x4C, 0xC2, 0xFF);
    public static readonly Color AccentText = Color.Black;
    public static readonly Color Ok = Color.FromArgb(0x6C, 0xCB, 0x5F);

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

class Background
{
    public string Path;
    public string Title;
    public bool Bundled;
    public bool Animated;
    public Image Image;      // kept open (GIF animation needs its stream)
    public Bitmap Thumb;
}

class Tile : Control
{
    public Background Item;
    public bool Selected, OnScreen, IsAdd;
    bool hover;

    public Tile()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(112, 138);
        Margin = new Padding(6);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(Palette.Card);
        RectangleF img = new RectangleF(6, 6, Width - 12, Width - 12);
        using (GraphicsPath p = Palette.Rounded(img, 8))
        {
            if (IsAdd)
            {
                using (SolidBrush b = new SolidBrush(hover ? Palette.ControlHover : Palette.Control)) g.FillPath(b, p);
                using (Pen dash = new Pen(Palette.Subtle, 1.5f))
                {
                    dash.DashStyle = DashStyle.Dash;
                    g.DrawPath(dash, p);
                }
                using (Font f = new Font("Segoe UI", 28, FontStyle.Regular, GraphicsUnit.Pixel))
                using (SolidBrush b = new SolidBrush(Palette.Text))
                using (StringFormat c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("+", f, b, img, c);
            }
            else
            {
                Region old = g.Clip;
                g.SetClip(p);
                if (Item.Thumb != null) g.DrawImage(Item.Thumb, img);
                g.Clip = old;
                if (Selected || hover)
                    using (Pen pen = new Pen(Selected ? Palette.Accent : Palette.Subtle, Selected ? 3f : 1.5f)) g.DrawPath(pen, p);
            }
        }
        if (OnScreen)
        {
            RectangleF badge = new RectangleF(img.Right - 30, img.Y + 6, 24, 24);
            using (SolidBrush b = new SolidBrush(Palette.Ok)) g.FillEllipse(b, badge);
            using (Pen pen = new Pen(Color.White, 2.2f))
                g.DrawLines(pen, new PointF[] { new PointF(badge.X + 6, badge.Y + 12.5f), new PointF(badge.X + 10.5f, badge.Y + 17),
                                                new PointF(badge.X + 18, badge.Y + 8) });
        }
        string caption = IsAdd ? "Add image\u2026" : Item.Title;
        using (Font f = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
        using (SolidBrush b = new SolidBrush(IsAdd || Selected ? Palette.Text : Palette.Subtle))
        using (StringFormat c = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            g.DrawString(caption, f, b, new RectangleF(2, Width - 2, Width - 4, 20), c);
    }
}

class Preview : Control
{
    Image img;
    Image animating;
    bool owned;
    public string Badge = "";

    public Preview()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    // owned: the preview disposes the image when it is replaced (live captures).
    public void ShowImage(Image image, bool animate, bool owns, string badge)
    {
        if (animating != null) ImageAnimator.StopAnimate(animating, OnFrame);
        animating = null;
        if (owned && img != null && img != image) img.Dispose();
        img = image;
        owned = owns;
        Badge = badge ?? "";
        if (image != null && animate && ImageAnimator.CanAnimate(image))
        {
            animating = image;
            ImageAnimator.Animate(animating, OnFrame);
        }
        Invalidate();
    }

    void OnFrame(object sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(Invalidate));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(Palette.Bg);
        RectangleF r = new RectangleF(0, 0, Width - 1, Height - 1);
        using (GraphicsPath p = Palette.Rounded(r, 14))
        {
            using (SolidBrush black = new SolidBrush(Color.Black)) g.FillPath(black, p);
            if (img != null)
            {
                g.SetClip(p);
                if (animating != null) ImageAnimator.UpdateFrames(animating);
                g.DrawImage(img, r);
                g.ResetClip();
            }
            using (Pen pen = new Pen(Palette.CardBorder, 1f)) g.DrawPath(pen, p);
        }
        if (Badge.Length > 0)
        {
            using (Font f = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                SizeF s = g.MeasureString(Badge, f);
                RectangleF b = new RectangleF(10, 10, s.Width + 16, 22);
                using (GraphicsPath bp = Palette.Rounded(b, 11))
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                    g.FillPath(bg, bp);
                using (SolidBrush fg = new SolidBrush(Color.White))
                    g.DrawString(Badge, f, fg, b.X + 8, b.Y + (b.Height - s.Height) / 2);
            }
        }
    }
}

class FlatButton : Button
{
    public FlatButton(string text, bool primary)
    {
        Text = text;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = primary ? Palette.Accent : Palette.Control;
        ForeColor = primary ? Palette.AccentText : Palette.Text;
        FlatAppearance.MouseOverBackColor = primary ? ControlPaint.Light(Palette.Accent, 0.2f) : Palette.ControlHover;
        Font = new Font("Segoe UI", 10f, primary ? FontStyle.Bold : FontStyle.Regular);
        Size = new Size(150, 36);
        Cursor = Cursors.Hand;
    }
}

class MainForm : Form
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Matches TF2Lite's LayoutProject/LayoutItems (official J-Center default themes 1..8).
    static readonly string[] LayoutNames = {
        "",
        "Theme 1 \u00B7 CPU temperature",
        "Theme 2 \u00B7 CPU + GPU temp, CPU MHz",
        "Theme 3 \u00B7 CPU + GPU temperature",
        "Theme 4 \u00B7 CPU + GPU temp and load",
        "Theme 5 \u00B7 CPU temperature",
        "Theme 6 \u00B7 CPU model, temps, load",
        "Theme 7 \u00B7 CPU temperature + model",
        "Theme 8 \u00B7 CPU temperature",
    };

    readonly string appDir = AppDomain.CurrentDomain.BaseDirectory;
    readonly FlowLayoutPanel grid = new FlowLayoutPanel();
    readonly Preview preview = new Preview();
    readonly Label title = new Label();
    readonly Label detail = new Label();
    readonly Label status = new Label();
    readonly Label layoutLabel = new Label();
    readonly ComboBox layoutBox = new ComboBox();
    readonly FlatButton apply = new FlatButton("Apply to cooler", true);
    readonly FlatButton remove = new FlatButton("Remove", false);
    readonly FlatButton live = new FlatButton("Live view", false);
    readonly FlatButton showLayout = new FlatButton("Layout sample", false);
    readonly List<Background> items = new List<Background>();
    readonly Dictionary<int, Image> layoutSamples = new Dictionary<int, Image>();
    readonly Timer liveTimer = new Timer();
    Background selected;
    bool capturing;

    string ThemesDir { get { return Path.Combine(appDir, "themes"); } }
    string UserDir { get { return Path.Combine(appDir, "backgrounds"); } }
    string IniPath { get { return Path.Combine(appDir, "tf2lite.ini"); } }

    public MainForm()
    {
        Text = "TF2 Background";
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Palette.Bg;
        ForeColor = Palette.Text;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(900, 600);

        Label heading = new Label { Text = "Cooler screen background", Font = new Font("Segoe UI Semibold", 15f),
                                    AutoSize = true, Location = new Point(20, 16), ForeColor = Palette.Text };
        Label sub = new Label { Text = "Each official theme has its own number layout. Your own images can use any of them.",
                                AutoSize = true, Location = new Point(22, 50), ForeColor = Palette.Subtle };
        grid.Location = new Point(14, 82);
        grid.Size = new Size(520, 504);
        grid.AutoScroll = true;
        grid.BackColor = Palette.Card;
        grid.Padding = new Padding(6);

        int rx = 556;
        preview.Location = new Point(rx, 82);
        preview.Size = new Size(320, 320);
        title.Location = new Point(rx, 410);
        title.Size = new Size(320, 24);
        title.Font = new Font("Segoe UI Semibold", 11.5f);
        detail.Location = new Point(rx, 434);
        detail.Size = new Size(320, 20);
        detail.ForeColor = Palette.Subtle;
        layoutLabel.Text = "Numbers";
        layoutLabel.Location = new Point(rx, 464);
        layoutLabel.Size = new Size(64, 24);
        layoutLabel.TextAlign = ContentAlignment.MiddleLeft;
        layoutLabel.ForeColor = Palette.Subtle;
        layoutBox.DropDownStyle = ComboBoxStyle.DropDownList;
        layoutBox.FlatStyle = FlatStyle.Flat;
        layoutBox.BackColor = Palette.Control;
        layoutBox.ForeColor = Palette.Text;
        layoutBox.Location = new Point(rx + 66, 464);
        layoutBox.Size = new Size(254, 24);
        for (int i = 1; i <= 8; i++) layoutBox.Items.Add(LayoutNames[i]);
        layoutBox.SelectedIndexChanged += delegate { ShowLayoutSample(); };
        live.Location = new Point(rx, 500);
        live.Size = new Size(150, 32);
        showLayout.Location = new Point(rx + 170, 500);
        showLayout.Size = new Size(150, 32);
        apply.Location = new Point(rx, 542);
        remove.Location = new Point(rx + 170, 542);
        status.Location = new Point(rx, 580);
        status.Size = new Size(340, 20);
        status.ForeColor = Palette.Subtle;
        apply.Click += delegate { Apply(); };
        remove.Click += delegate { RemoveSelected(); };
        live.Click += delegate { CaptureLive(); };
        showLayout.Click += delegate { ShowLayoutSample(); };
        liveTimer.Interval = 7000;
        liveTimer.Tick += delegate { liveTimer.Stop(); CaptureLive(); };

        Controls.AddRange(new Control[] { heading, sub, grid, preview, title, detail, layoutLabel, layoutBox,
                                          live, showLayout, apply, remove, status });
        for (int i = 1; i <= 8; i++)
        {
            string f = Path.Combine(ThemesDir, "preview", "layout" + i + ".png");
            try { if (File.Exists(f)) layoutSamples[i] = Image.FromStream(new MemoryStream(File.ReadAllBytes(f))); } catch { }
        }
        Reload(null);
        if (Process.GetProcessesByName("TF2Lite").Length == 0)
            status.Text = "TF2Lite monitor is not running; the choice is used on next start.";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);  // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    // ---------- data ----------

    static Background LoadBackground(string path, string titleText, bool bundled)
    {
        try
        {
            MemoryStream ms = new MemoryStream(File.ReadAllBytes(path));
            Image img = Image.FromStream(ms);
            Background b = new Background { Path = path, Title = titleText, Bundled = bundled, Image = img };
            try { b.Animated = img.GetFrameCount(FrameDimension.Time) > 1; } catch { b.Animated = false; }
            Bitmap thumb = new Bitmap(224, 224);
            using (Graphics g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, 224, 224);
            }
            b.Thumb = thumb;
            return b;
        }
        catch { return null; }
    }

    // Same rule as TF2Lite.BundledLayout: logo = theme 1, themeN = theme N.
    static int BundledLayout(string file)
    {
        string n = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        if (n == "logo230313") return 1;
        int k;
        if (n.StartsWith("theme") && int.TryParse(n.Substring(5), out k) && k >= 1 && k <= 8) return k;
        return 0;
    }

    static string BundledTitle(string file)
    {
        int k = BundledLayout(file);
        if (k == 4) return "Theme 4 (official)";
        if (k == 1) return "Theme 1 \u00B7 Jonsbo";
        if (k > 0) return "Theme " + k;
        return Path.GetFileNameWithoutExtension(file);
    }

    string ReadIni(string key)
    {
        try
        {
            if (File.Exists(IniPath))
                foreach (string raw in File.ReadAllLines(IniPath))
                {
                    string line = raw.Trim();
                    if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return line.Substring(key.Length + 1).Trim();
                }
        }
        catch { }
        return null;
    }

    string Applied()
    {
        string p = ReadIni("background");
        if (!string.IsNullOrEmpty(p) && File.Exists(p)) return Path.GetFullPath(p);
        return Path.GetFullPath(Path.Combine(ThemesDir, "theme4.gif"));
    }

    int AppliedLayout()
    {
        int k;
        string v = ReadIni("layout");
        if (v != null && int.TryParse(v, out k) && k >= 1 && k <= 8) return k;
        int b = BundledLayout(Applied());
        return b > 0 ? b : 4;
    }

    bool IsApplied(Background b)
    {
        return b != null && string.Equals(Path.GetFullPath(b.Path), Applied(), StringComparison.OrdinalIgnoreCase);
    }

    void Reload(string selectPath)
    {
        preview.ShowImage(null, false, false, "");
        foreach (Background b in items)
        {
            if (b.Image != null) b.Image.Dispose();
            if (b.Thumb != null) b.Thumb.Dispose();
        }
        items.Clear();
        if (Directory.Exists(ThemesDir))
        {
            List<string> files = Directory.GetFiles(ThemesDir)
                .Where(f => IsImage(f) && BundledLayout(f) > 0)
                .OrderBy(f => { int k = BundledLayout(f); return k == 4 ? 0 : k; })
                .ToList();
            foreach (string f in files)
            {
                Background b = LoadBackground(f, BundledTitle(f), true);
                if (b != null) items.Add(b);
            }
        }
        if (Directory.Exists(UserDir))
            foreach (string f in Directory.GetFiles(UserDir).Where(IsImage).OrderBy(f => File.GetCreationTimeUtc(f)))
            {
                Background b = LoadBackground(f, Path.GetFileNameWithoutExtension(f), false);
                if (b != null) items.Add(b);
            }

        grid.SuspendLayout();
        foreach (Control c in grid.Controls.Cast<Control>().ToList()) c.Dispose();
        grid.Controls.Clear();
        foreach (Background b in items)
        {
            Tile t = new Tile { Item = b, OnScreen = IsApplied(b) };
            Background captured = b;
            t.Click += delegate { Select(captured); };
            t.DoubleClick += delegate { Select(captured); Apply(); };
            grid.Controls.Add(t);
        }
        Tile add = new Tile { IsAdd = true };
        add.Click += delegate { AddImage(); };
        grid.Controls.Add(add);
        grid.ResumeLayout();

        Background pick = items.FirstOrDefault(b => selectPath != null && string.Equals(b.Path, selectPath, StringComparison.OrdinalIgnoreCase))
                          ?? items.FirstOrDefault(IsApplied)
                          ?? items.FirstOrDefault();
        Select(pick);
    }

    static bool IsImage(string f)
    {
        string e = Path.GetExtension(f).ToLowerInvariant();
        return e == ".png" || e == ".jpg" || e == ".jpeg" || e == ".gif" || e == ".bmp";
    }

    int SelectedLayout()
    {
        if (selected != null && selected.Bundled) return BundledLayout(selected.Path);
        return layoutBox.SelectedIndex >= 0 ? layoutBox.SelectedIndex + 1 : 4;
    }

    void Select(Background b)
    {
        selected = b;
        foreach (Control c in grid.Controls)
        {
            Tile t = c as Tile;
            if (t != null && !t.IsAdd) { t.Selected = t.Item == b; t.Invalidate(); }
        }
        if (b == null)
        {
            preview.ShowImage(null, false, false, "");
            title.Text = ""; detail.Text = ""; remove.Enabled = false;
            return;
        }
        title.Text = b.Title;
        detail.Text = (b.Animated ? "Animated GIF" : "Still image") + " \u00B7 " + b.Image.Width + "\u00D7" + b.Image.Height +
                      (b.Bundled ? " \u00B7 built-in" : " \u00B7 yours");
        remove.Enabled = !b.Bundled;
        remove.ForeColor = b.Bundled ? Palette.Subtle : Palette.Text;
        // Built-in themes always use their own layout; your images remember the applied one (default 4).
        int k = b.Bundled ? BundledLayout(b.Path) : (IsApplied(b) ? AppliedLayout() : 4);
        layoutBox.Enabled = !b.Bundled;
        layoutBox.SelectedIndex = k - 1;
        if (b.Bundled && layoutSamples.ContainsKey(k)) preview.ShowImage(layoutSamples[k], false, false, "Sample");
        else preview.ShowImage(b.Image, b.Animated, false, "Background");
    }

    void ShowLayoutSample()
    {
        int k = SelectedLayout();
        Image sample;
        if (layoutSamples.TryGetValue(k, out sample)) preview.ShowImage(sample, false, false, "Layout sample \u00B7 Theme " + k);
    }

    // ---------- live view (adb screencap; separate from the monitor's TCP connection) ----------

    void CaptureLive()
    {
        if (capturing) return;
        string adb = Path.Combine(appDir, "adb.exe");
        if (!File.Exists(adb)) { status.Text = "adb.exe not found next to this program."; return; }
        capturing = true;
        live.Enabled = false;
        live.Text = "Capturing\u2026";
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            Image shot = null;
            string error = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(adb, "exec-out screencap -p");
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    MemoryStream ms = new MemoryStream();
                    p.StandardOutput.BaseStream.CopyTo(ms);
                    p.WaitForExit(10000);
                    ms.Position = 0;
                    if (ms.Length > 100) shot = Image.FromStream(ms);
                    else error = "screen not reachable";
                }
            }
            catch (Exception ex) { error = ex.Message; }
            BeginInvoke(new Action(delegate
            {
                capturing = false;
                live.Enabled = true;
                live.Text = "Live view";
                if (shot != null) preview.ShowImage(shot, false, true, "Live \u00B7 " + DateTime.Now.ToString("HH:mm:ss"));
                else status.Text = "Live view failed: " + error;
            }));
        });
    }

    // ---------- actions ----------

    void Apply()
    {
        if (selected == null) return;
        int k = SelectedLayout();
        try
        {
            string text = "[screen]\r\nbackground=" + Path.GetFullPath(selected.Path) + "\r\n";
            if (!selected.Bundled) text += "layout=" + k + "\r\n";
            string tmp = IniPath + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(IniPath)) File.Delete(IniPath);
            File.Move(tmp, IniPath);
        }
        catch (Exception ex)
        {
            status.ForeColor = Color.FromArgb(0xFF, 0x99, 0xA4);
            status.Text = "Could not save: " + ex.Message;
            return;
        }
        bool running = Process.GetProcessesByName("TF2Lite").Length > 0;
        string path = selected.Path;
        Reload(path);
        status.ForeColor = running ? Palette.Ok : Palette.Subtle;
        status.Text = running ? "\u2713 Applied \u2014 showing the live screen in a few seconds\u2026"
                              : "Saved. TF2Lite monitor is not running; used on next start.";
        if (running) { liveTimer.Stop(); liveTimer.Start(); }
    }

    void AddImage()
    {
        using (OpenFileDialog d = new OpenFileDialog())
        {
            d.Title = "Choose a background image";
            d.Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            Directory.CreateDirectory(UserDir);
            string baseName = SafeName(Path.GetFileNameWithoutExtension(d.FileName));
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            try
            {
                using (Image src = Image.FromFile(d.FileName))
                {
                    bool animated = false;
                    try { animated = src.GetFrameCount(FrameDimension.Time) > 1; } catch { }
                    if (animated && src.Width == 480 && src.Height == 480)
                    {
                        string dst = Path.Combine(UserDir, baseName + "-" + stamp + ".gif");
                        File.Copy(d.FileName, dst);
                        Reload(dst);
                        return;
                    }
                    if (animated &&
                        MessageBox.Show(this, "This GIF is " + src.Width + "\u00D7" + src.Height + ". Animated backgrounds must be exactly 480\u00D7480.\n\n" +
                                        "Use its first frame as a still image (center-cropped) instead?", "TF2 Background",
                                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                        return;
                    string png = Path.Combine(UserDir, baseName + "-" + stamp + ".png");
                    int side = Math.Min(src.Width, src.Height);
                    Rectangle crop = new Rectangle((src.Width - side) / 2, (src.Height - side) / 2, side, side);
                    using (Bitmap bmp = new Bitmap(480, 480))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(src, new Rectangle(0, 0, 480, 480), crop, GraphicsUnit.Pixel);
                        }
                        bmp.Save(png, ImageFormat.Png);
                    }
                    Reload(png);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not add this image: " + ex.Message, "TF2 Background", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    static string SafeName(string s)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
        string r = sb.ToString();
        if (r.Length > 40) r = r.Substring(0, 40);
        return r.Length == 0 ? "image" : r;
    }

    void RemoveSelected()
    {
        if (selected == null || selected.Bundled) return;
        if (MessageBox.Show(this, "Remove \"" + selected.Title + "\" from your backgrounds?", "TF2 Background",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        string path = selected.Path;
        bool wasApplied = IsApplied(selected);
        preview.ShowImage(null, false, false, "");
        selected.Image.Dispose();
        try { File.Delete(path); }
        catch (Exception ex) { status.Text = "Could not delete: " + ex.Message; }
        if (wasApplied)
        {
            Background def = items.FirstOrDefault(b => b.Bundled && BundledLayout(b.Path) == 4);
            if (def != null) { selected = def; Apply(); return; }
        }
        Reload(null);
    }
}

static class Program
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main()
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
