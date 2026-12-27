using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Apple Music for Discord")]
[assembly: AssemblyProduct("Apple Music for Discord")]
[assembly: AssemblyDescription("Shows the song playing in Apple Music on your Discord status")]
[assembly: AssemblyVersion("3.1.0.0")]
[assembly: AssemblyFileVersion("3.1.0.0")]

namespace AppleMusicDiscord
{
    class Song
    {
        public string Title, Artist, Album;
        public double Position, Duration;
        public bool Playing;
        public string Id { get { return Title + "\n" + Artist + "\n" + Album; } }
    }

    class TrackInfo
    {
        public string CoverUrl, Link;
        public Image Cover, Backdrop;
    }

    // Reads and controls Apple Music through Windows' media controls.
    static class Media
    {
        static object manager, current;

        // Windows' media controls are reached by reflection, so no extra DLLs are needed.
        static async Task<object> Await(object operation, Type resultType)
        {
            var extensions = Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")
                .GetType("System.WindowsRuntimeSystemExtensions", true);
            var asTask = extensions.GetMethods().First(m => m.Name == "AsTask" && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType.Name == "IAsyncOperation`1");
            var task = (Task)asTask.MakeGenericMethod(resultType).Invoke(null, new[] { operation });
            await task;
            return task.GetType().GetProperty("Result").GetValue(task, null);
        }

        static Task<object> CallAsync(Type type, object target, string name)
        {
            MethodInfo method = type.GetMethod(name, Type.EmptyTypes);
            return Await(method.Invoke(target, null), method.ReturnType.GetGenericArguments()[0]);
        }

        static object Get(object target, string name)
        {
            return target.GetType().GetProperty(name).GetValue(target, null);
        }

        static object Call(object target, string name)
        {
            return target.GetType().GetMethod(name, Type.EmptyTypes).Invoke(target, null);
        }

        public static async Task<Song> ReadAsync()
        {
            if (manager == null)
            {
                Type type = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType=WindowsRuntime", true);
                manager = await CallAsync(type, null, "RequestAsync");
            }
            foreach (object session in (IEnumerable)Call(manager, "GetSessions"))
            {
                if (((string)Get(session, "SourceAppUserModelId")).IndexOf("AppleMusic", StringComparison.OrdinalIgnoreCase) < 0) continue;
                current = session;
                MethodInfo read = session.GetType().GetMethod("TryGetMediaPropertiesAsync");
                object info = await Await(read.Invoke(session, null), read.ReturnType.GetGenericArguments()[0]);
                bool playing = Get(Call(session, "GetPlaybackInfo"), "PlaybackStatus").ToString() == "Playing";
                object line = Call(session, "GetTimelineProperties");
                double duration = ((TimeSpan)Get(line, "EndTime")).TotalSeconds;
                double position = ((TimeSpan)Get(line, "Position")).TotalSeconds;
                if (playing) position += (DateTimeOffset.UtcNow - (DateTimeOffset)Get(line, "LastUpdatedTime")).TotalSeconds;
                string[] parts = ((string)Get(info, "Artist")).Split(new[] { " \u2014 " }, StringSplitOptions.None);
                string album = parts.Length > 1 ? parts[1] : (string)Get(info, "AlbumTitle");
                string title = (string)Get(info, "Title");
                if (string.IsNullOrEmpty(title)) return null;
                return new Song {
                    Title = title, Artist = parts[0], Playing = playing, Duration = duration,
                    Album = (album ?? "").Replace(" - Single", "").Replace(" - EP", ""),
                    Position = Math.Max(0, Math.Min(position, duration)) };
            }
            current = null;
            return null;
        }

        // action: TryTogglePlayPauseAsync, TrySkipNextAsync, TrySkipPreviousAsync, TryChangePlaybackPositionAsync
        public static async Task ControlAsync(string action, params object[] args)
        {
            if (current == null) return;
            MethodInfo method = current.GetType().GetMethod(action);
            await Await(method.Invoke(current, args), method.ReturnType.GetGenericArguments()[0]);
        }
    }

    // Talks to the Discord desktop app over its local named pipe.
    class Discord : IDisposable
    {
        NamedPipeClientStream pipe;

        public async Task ConnectAsync(string clientId, CancellationToken token)
        {
            for (int i = 0; i < 10 && pipe == null; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
                try { await Task.Run(() => p.Connect(200)); pipe = p; }
                catch (Exception) { p.Dispose(); }
            }
            token.ThrowIfCancellationRequested();
            if (pipe == null) throw new IOException("Open the Discord desktop app first.");
            string reply = await SendAsync(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", clientId } });
            if (!reply.Contains("READY")) throw new IOException("Discord rejected the Application ID: " + reply);
        }

        public async Task SetActivityAsync(Song song, TrackInfo info, long start, bool buttons)
        {
            object activity = null;
            if (song != null)
            {
                var a = new Dictionary<string, object> {
                    { "type", 2 }, { "details", Fit(song.Title) }, { "state", Fit(song.Artist) } };
                if (song.Duration > 0)
                    a["timestamps"] = new Dictionary<string, object> {
                        { "start", start * 1000 }, { "end", (start + (long)song.Duration) * 1000 } };
                if (info != null && info.CoverUrl != null)
                {
                    var assets = new Dictionary<string, object> { { "large_image", info.CoverUrl } };
                    if (song.Album.Length > 0) assets["large_text"] = Fit(song.Album);
                    a["assets"] = assets;
                }
                if (buttons)
                {
                    var list = new List<object>();
                    if (info != null && info.Link != null && info.Link.Length <= 512) list.Add(Button("Listen on Apple Music", info.Link));
                    string search = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(song.Title + " " + song.Artist);
                    if (search.Length <= 512) list.Add(Button("Search on YouTube", search));
                    if (list.Count > 0) a["buttons"] = list;
                }
                activity = a;
            }
            string reply = await SendAsync(1, new Dictionary<string, object> {
                { "cmd", "SET_ACTIVITY" }, { "nonce", Guid.NewGuid().ToString() },
                { "args", new Dictionary<string, object> { { "pid", Process.GetCurrentProcess().Id }, { "activity", activity } } } });
            if (reply.Contains("\"evt\":\"ERROR\"")) throw new IOException("Discord error: " + reply);
        }

        static object Button(string label, string url)
        {
            return new Dictionary<string, object> { { "label", label }, { "url", url } };
        }

        static string Fit(string s)
        {
            s = string.IsNullOrEmpty(s) ? "Unknown" : s;
            if (s.Length < 2) s = s.PadRight(2);
            return s.Length > 128 ? s.Substring(0, 128) : s;
        }

        async Task<string> SendAsync(int op, object payload)
        {
            byte[] body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(payload));
            byte[] frame = new byte[8 + body.Length];
            BitConverter.GetBytes(op).CopyTo(frame, 0);
            BitConverter.GetBytes(body.Length).CopyTo(frame, 4);
            body.CopyTo(frame, 8);
            await pipe.WriteAsync(frame, 0, frame.Length);

            var work = ReadReplyAsync();
            if (await Task.WhenAny(work, Task.Delay(5000)) != work) throw new IOException("Discord did not answer.");
            return await work;
        }

        async Task<string> ReadReplyAsync()
        {
            byte[] header = await ReadExactAsync(8);
            int length = BitConverter.ToInt32(header, 4);
            if (length < 0 || length > 65536) throw new IOException("Unexpected reply from Discord.");
            return Encoding.UTF8.GetString(await ReadExactAsync(length));
        }

        async Task<byte[]> ReadExactAsync(int count)
        {
            var buffer = new byte[count];
            for (int got = 0; got < count;)
            {
                int n = await pipe.ReadAsync(buffer, got, count - got);
                if (n == 0) throw new IOException("Discord closed the connection.");
                got += n;
            }
            return buffer;
        }

        public void Dispose() { if (pipe != null) pipe.Dispose(); }
    }

    class MainForm : Form
    {
        const int W = 420, H = 670;
        static readonly Color Accent = Color.FromArgb(250, 60, 90);
        static readonly RectangleF CoverBox = new RectangleF(60, 58, 300, 300);
        static readonly RectangleF Bar = new RectangleF(40, 476, 340, 5);
        static readonly RectangleF SeekBox = new RectangleF(40, 466, 340, 24);
        static readonly RectangleF PrevBox = new RectangleF(108, 522, 44, 44);
        static readonly RectangleF PlayBox = new RectangleF(180, 514, 60, 60);
        static readonly RectangleF NextBox = new RectangleF(268, 522, 44, 44);
        static readonly RectangleF ShareBox = new RectangleF(105, 592, 210, 40);
        static readonly RectangleF GearBox = new RectangleF(320, 14, 84, 28);

        readonly float scale;
        readonly Panel panel = new Panel();
        readonly TextBox idBox = new TextBox();
        readonly CheckBox buttonsBox = new CheckBox { Text = "Show buttons on my Discord status" };
        readonly CheckBox startupBox = new CheckBox { Text = "Start with Windows" };
        readonly NotifyIcon tray = new NotifyIcon { Text = "Apple Music for Discord" };
        readonly Dictionary<string, TrackInfo> tracks = new Dictionary<string, TrackInfo>();
        readonly string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppleMusicDiscord");

        Song song;
        TrackInfo info;
        CancellationTokenSource sharing;
        bool connected, published;
        string message = "";
        PointF mouse = new PointF(-1, -1);

        public MainForm(bool inTray)
        {
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            scale = Math.Min(scale, (Screen.PrimaryScreen.WorkingArea.Height - 50f) / H);
            Text = "Apple Music for Discord";
            ClientSize = new Size((int)(W * scale), (int)(H * scale));
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(18, 18, 22);
            DoubleBuffered = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { Icon = SystemIcons.Application; }

            BuildSettings();
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, (s, e) => Restore());
            menu.Items.Add("Start / stop sharing", null, (s, e) => ToggleSharing());
            menu.Items.Add("Exit", null, (s, e) => Close());
            tray.Icon = Icon;
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => Restore();
            Resize += (s, e) => { if (WindowState == FormWindowState.Minimized) { Hide(); tray.Visible = true; } };
            FormClosed += (s, e) => { if (sharing != null) sharing.Cancel(); tray.Dispose(); };

            Shown += (s, e) =>
            {
                WatchAsync();
                if (ValidId()) ToggleSharing(); else panel.Visible = true;
                if (inTray && ValidId()) WindowState = FormWindowState.Minimized;
            };
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); } // dark title bar
            catch (Exception) { }
        }

        void Restore()
        {
            Show();
            WindowState = FormWindowState.Normal;
            tray.Visible = false;
            Activate();
        }

        // ---------- settings ----------

        void BuildSettings()
        {
            panel.SetBounds(S(30), S(150), S(360), S(330));
            panel.BackColor = Color.FromArgb(30, 30, 38);
            panel.Visible = false;
            Add(new Label { Text = "Settings", Font = new Font("Segoe UI Semibold", 15) }, 24, 18, 300, 34);
            Add(new Label { Text = "Discord Application ID" }, 24, 66, 310, 22);
            idBox.BackColor = Color.FromArgb(46, 46, 56);
            idBox.ForeColor = Color.White;
            idBox.BorderStyle = BorderStyle.FixedSingle;
            Add(idBox, 24, 92, 312, 26);
            var link = new LinkLabel { Text = "Get your ID from the Discord Developer Portal", LinkColor = Accent };
            link.LinkClicked += (s, e) => Open("https://discord.com/developers/applications");
            Add(link, 24, 126, 320, 22);
            Add(buttonsBox, 24, 166, 320, 26);
            Add(startupBox, 24, 198, 320, 26);
            var save = new Button { Text = "Save", FlatStyle = FlatStyle.Flat, BackColor = Accent };
            save.FlatAppearance.BorderSize = 0;
            save.Click += (s, e) => Save();
            Add(save, 24, 258, 312, 40);
            Controls.Add(panel);

            idBox.Text = ReadFile("id.txt");
            buttonsBox.Checked = ReadFile("buttons.txt") != "off";
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    startupBox.Checked = key != null && key.GetValue("AppleMusicDiscord") != null;
            }
            catch (Exception) { }
        }

        void Add(Control control, int x, int y, int width, int height)
        {
            control.SetBounds(S(x), S(y), S(width), S(height));
            if (!(control is TextBox)) control.ForeColor = Color.White;
            panel.Controls.Add(control);
        }

        int S(int value) { return (int)(value * scale); }

        string ReadFile(string name)
        {
            try { return File.ReadAllText(Path.Combine(folder, name)).Trim(); }
            catch (Exception) { return ""; }
        }

        bool ValidId()
        {
            string id = idBox.Text.Trim();
            ulong value;
            return id.Length >= 17 && id.Length <= 20 && id[0] != '0'
                && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        void Save()
        {
            if (!ValidId()) { MessageBox.Show(this, "The Application ID is a long number. Please paste it again.", Text); return; }
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "id.txt"), idBox.Text.Trim());
                File.WriteAllText(Path.Combine(folder, "buttons.txt"), buttonsBox.Checked ? "on" : "off");
                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (startupBox.Checked) key.SetValue("AppleMusicDiscord", "\"" + Application.ExecutablePath + "\" --tray");
                    else key.DeleteValue("AppleMusicDiscord", false);
                }
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not save: " + ex.Message, Text); return; }
            panel.Visible = false;
            if (sharing != null) ToggleSharing(); // reconnect with the new ID
            ToggleSharing();
        }

        // ---------- reading music ----------

        async void WatchAsync()
        {
#if DEMO
            song = new Song { Title = "A Rather Long Demo Song Title Goes Here", Artist = "Demo Artist", Album = "Demo Album", Position = 52, Duration = 170, Playing = true };
            var art = new Bitmap(512, 512);
            using (var g = Graphics.FromImage(art))
            using (var fill = new LinearGradientBrush(new Rectangle(0, 0, 512, 512), Color.Orange, Color.MediumVioletRed, 45f))
                g.FillRectangle(fill, 0, 0, 512, 512);
            info = new TrackInfo { Cover = art, Backdrop = Shrink(art) };
            connected = true;
            Invalidate();
            await Task.Delay(1);
            panel.Visible = false;
#else
            while (!IsDisposed)
            {
                try
                {
                    song = await Media.ReadAsync();
                    info = song == null ? null : Lookup(song);
                }
                catch (Exception ex) { song = null; info = null; message = "Cannot read Apple Music: " + ex.Message; }
                if (IsDisposed) return;
                Invalidate();
                await Task.Delay(1000);
            }
#endif
        }

        TrackInfo Lookup(Song s)
        {
            TrackInfo found;
            if (tracks.TryGetValue(s.Id, out found)) return found;
            if (tracks.Count > 30) tracks.Clear();
            found = tracks[s.Id] = new TrackInfo();
            FetchAsync(s, found);
            return found;
        }

        // Cover and song link come from Apple's public iTunes search.
        async void FetchAsync(Song s, TrackInfo target)
        {
            bool retry = false;
            try
            {
                string country = "us";
                try { country = RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant(); }
                catch (Exception) { }
                using (var web = new WebClient { Encoding = Encoding.UTF8 })
                {
                    string json = await web.DownloadStringTaskAsync("https://itunes.apple.com/search?media=music&entity=song&limit=10&country="
                        + country + "&term=" + Uri.EscapeDataString(s.Title + " " + s.Artist));
                    var data = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    var results = ((object[])data["results"]).Cast<Dictionary<string, object>>().ToList();
                    var sameArtist = results.Where(r => Has(Text_(r, "artistName"), s.Artist) || Has(s.Artist, Text_(r, "artistName"))).ToList();
                    var best = sameArtist.FirstOrDefault(r => Has(Text_(r, "trackName"), s.Title) && Has(Text_(r, "collectionName"), s.Album))
                        ?? sameArtist.FirstOrDefault(r => Has(Text_(r, "trackName"), s.Title));
                    target.Link = best != null ? Text_(best, "trackViewUrl")
                        : "https://music.apple.com/" + country + "/search?term=" + Uri.EscapeDataString(s.Title + " " + s.Artist);
                    var picture = best;
                    if (picture == null) return;
                    string url = Text_(picture, "artworkUrl100").Replace("100x100", "600x600");
                    using (var stream = new MemoryStream(await web.DownloadDataTaskAsync(url)))
                    using (var image = Image.FromStream(stream))
                        target.Cover = new Bitmap(image);
                    target.Backdrop = Shrink(target.Cover);
                    target.CoverUrl = url;
                }
            }
            catch (Exception) { retry = true; }
            if (retry)
            {
                await Task.Delay(15000);
                TrackInfo cached;
                if (tracks.TryGetValue(s.Id, out cached) && cached == target) tracks.Remove(s.Id);
            }
            if (!IsDisposed) Invalidate();
        }

        static bool Has(string text, string part) { return text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }

        static string Text_(Dictionary<string, object> d, string key)
        {
            object value;
            return d.TryGetValue(key, out value) ? Convert.ToString(value) : "";
        }

        // A tiny copy of the cover, stretched later, gives a soft blurred background.
        static Image Shrink(Image image)
        {
            var small = new Bitmap(10, 10);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, 0, 0, 10, 10);
            }
            return small;
        }

        // ---------- Discord ----------

        async void ToggleSharing()
        {
            if (sharing != null) { sharing.Cancel(); sharing = null; connected = false; message = ""; Invalidate(); return; }
            if (!ValidId()) { Restore(); panel.Visible = true; return; }
            var source = sharing = new CancellationTokenSource();
            var token = source.Token;
            string id = idBox.Text.Trim();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Closing the pipe (on Stop or exit) also clears the activity
                    using (var discord = new Discord())
                    {
                        await discord.ConnectAsync(id, token);
                        string lastKey = null;
                        long lastStart = 0;
                        var sent = DateTime.MinValue;
                        while (!token.IsCancellationRequested)
                        {
                            Song s = song != null && song.Playing ? song : null;
                            TrackInfo i = s == null ? null : info;
                            long start = s == null ? 0 : (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds - (long)s.Position;
                            string key = s == null ? "" : s.Id + (i == null ? "" : i.CoverUrl + i.Link) + buttonsBox.Checked;
                            bool changed = key != lastKey || Math.Abs(start - lastStart) > 3;
                            double wait = (DateTime.UtcNow - sent).TotalSeconds;
                            // Discord limits how often the status can change
                            if ((changed && wait >= 4) || wait >= 15)
                            {
                                if (changed) { lastKey = key; lastStart = start; }
                                sent = DateTime.UtcNow;
                                await discord.SetActivityAsync(s, i, lastStart, buttonsBox.Checked);
                                if (token.IsCancellationRequested) break;
                                connected = true;
                                published = s != null;
                                message = "";
                                Invalidate();
                            }
                            await Task.Delay(500, token);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested || IsDisposed) break;
                    connected = false;
                    message = ex.Message;
                    Invalidate();
                }
                if (!token.IsCancellationRequested)
                    try { await Task.Delay(5000, token); } catch (OperationCanceledException) { }
            }
        }

        // ---------- mouse ----------

        static void Open(string url)
        {
            try { Process.Start(url); }
            catch (Exception) { }
        }

        bool Clickable(PointF p)
        {
            if (GearBox.Contains(p) || ShareBox.Contains(p)) return true;
            if (song == null) return false;
            return PrevBox.Contains(p) || PlayBox.Contains(p) || NextBox.Contains(p) || SeekBox.Contains(p)
                || (CoverBox.Contains(p) && info != null && info.Link != null);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            mouse = new PointF(e.X / scale, e.Y / scale);
            Cursor = Clickable(mouse) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            mouse = new PointF(-1, -1);
            Invalidate();
        }

        protected override async void OnMouseClick(MouseEventArgs e)
        {
            var p = new PointF(e.X / scale, e.Y / scale);
            if (e.Button != MouseButtons.Left || !Clickable(p)) return;
            try
            {
                if (GearBox.Contains(p)) panel.Visible = !panel.Visible;
                else if (ShareBox.Contains(p)) ToggleSharing();
                else if (PrevBox.Contains(p)) await Media.ControlAsync("TrySkipPreviousAsync");
                else if (PlayBox.Contains(p)) await Media.ControlAsync("TryTogglePlayPauseAsync");
                else if (NextBox.Contains(p)) await Media.ControlAsync("TrySkipNextAsync");
                else if (SeekBox.Contains(p))
                {
                    double part = Math.Max(0, Math.Min(1, (p.X - Bar.X) / Bar.Width));
                    await Media.ControlAsync("TryChangePlaybackPositionAsync", (long)(part * song.Duration * TimeSpan.TicksPerSecond));
                }
                else Open(info.Link);
            }
            catch (Exception ex) { message = ex.Message; }
            Invalidate();
        }

        // ---------- drawing ----------

        static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        static void Fill(Graphics g, Color color, RectangleF r, float radius)
        {
            using (var brush = new SolidBrush(color))
            using (var path = Round(r, radius)) g.FillPath(brush, path);
        }

        static void Write(Graphics g, string text, float size, Color color, RectangleF r,
            StringAlignment align = StringAlignment.Center, bool bold = false)
        {
            using (var font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var format = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                // shorten long text ourselves, so the start of a title is never cut off
                if (g.MeasureString(text, font).Width > r.Width)
                {
                    while (text.Length > 1 && g.MeasureString(text + "\u2026", font).Width > r.Width)
                        text = text.Substring(0, text.Length - 1);
                    text += "\u2026";
                }
                g.DrawString(text, font, brush, r, format);
            }
        }

        static string Time(double seconds)
        {
            var t = TimeSpan.FromSeconds(seconds);
            return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00");
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var all = new Rectangle(0, 0, W, H);
            Color white = Color.White, soft = Color.FromArgb(190, 255, 255, 255), faint = Color.FromArgb(125, 255, 255, 255);

            // background
            if (info != null && info.Backdrop != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(info.Backdrop, new Rectangle(-80, -40, W + 160, H + 80), 1, 1, 8, 8, GraphicsUnit.Pixel);
            }
            else using (var fill = new LinearGradientBrush(all, Color.FromArgb(70, 30, 55), Color.FromArgb(18, 18, 22), 90f))
                g.FillRectangle(fill, all);
            using (var shade = new LinearGradientBrush(all, Color.FromArgb(105, 0, 0, 0), Color.FromArgb(225, 0, 0, 0), 90f))
            {
                shade.WrapMode = WrapMode.TileFlipXY;
                g.FillRectangle(shade, 0, 0, W + 4, H + 4);
            }

            // top bar
            string state = sharing == null ? "Not sharing" : !connected ? "Connecting..." :
                published && song != null && song.Playing ? "Live on Discord" :
                song == null ? "Waiting for music" : !song.Playing ? "Paused" : "Updating...";
            Fill(g, Color.FromArgb(90, 0, 0, 0), new RectangleF(16, 14, 150, 28), 14);
            using (var dot = new SolidBrush(sharing == null ? Color.Gray : connected ? Color.FromArgb(60, 220, 130) : Color.Orange))
                g.FillEllipse(dot, 28, 24, 8, 8);
            Write(g, state, 12, white, new RectangleF(42, 14, 122, 28), StringAlignment.Near);
            Fill(g, Color.FromArgb(GearBox.Contains(mouse) ? 150 : 90, 0, 0, 0), GearBox, 14);
            Write(g, "Settings", 12, white, GearBox);

            // cover
            for (int i = 14; i > 0; i -= 2)
                Fill(g, Color.FromArgb(14, 0, 0, 0), new RectangleF(CoverBox.X - i, CoverBox.Y - i + 8, CoverBox.Width + i * 2, CoverBox.Height + i * 2), 18 + i);
            using (var path = Round(CoverBox, 18))
            {
                if (info != null && info.Cover != null)
                {
                    var saved = g.Save();
                    g.SetClip(path);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(info.Cover, CoverBox);
                    g.Restore(saved);
                }
                else
                {
                    Fill(g, Color.FromArgb(45, 255, 255, 255), CoverBox, 18);
                    Write(g, "\u266B", 90, faint, CoverBox);
                }
            }
            if (info != null && info.Link != null && CoverBox.Contains(mouse))
            {
                Fill(g, Color.FromArgb(120, 0, 0, 0), CoverBox, 18);
                Write(g, "Open in Apple Music", 16, white, CoverBox, StringAlignment.Center, true);
            }

            // text
            Write(g, song == null ? "Nothing playing" : song.Title, 22, white, new RectangleF(30, 374, 360, 34), StringAlignment.Center, true);
            Write(g, song == null ? "Play something in Apple Music" : song.Artist, 16, soft, new RectangleF(30, 409, 360, 24));
            if (song != null) Write(g, song.Album, 13, faint, new RectangleF(30, 434, 360, 20));

            // progress
            double done = song == null || song.Duration <= 0 ? 0 : song.Position / song.Duration;
            Fill(g, Color.FromArgb(60, 255, 255, 255), Bar, 2.5f);
            float filled = (float)(Bar.Width * done);
            if (filled >= 5) Fill(g, SeekBox.Contains(mouse) ? Accent : white, new RectangleF(Bar.X, Bar.Y, filled, Bar.Height), 2.5f);
            if (song != null && SeekBox.Contains(mouse)) g.FillEllipse(Brushes.White, Bar.X + filled - 6, Bar.Y - 3.5f, 12, 12);
            if (song != null)
            {
                Write(g, Time(song.Position), 12, faint, new RectangleF(36, 486, 60, 18), StringAlignment.Near);
                Write(g, Time(song.Duration), 12, faint, new RectangleF(324, 486, 60, 18), StringAlignment.Far);
            }

            // controls
            Color icon = song == null ? faint : white;
            foreach (var box in new[] { PrevBox, NextBox })
                if (song != null && box.Contains(mouse)) Fill(g, Color.FromArgb(45, 255, 255, 255), box, 22);
            using (var brush = new SolidBrush(icon))
            {
                g.FillPolygon(brush, new[] { new PointF(140, 534), new PointF(140, 554), new PointF(124, 544) });
                g.FillRectangle(brush, 120, 534, 4, 20);
                g.FillPolygon(brush, new[] { new PointF(280, 534), new PointF(280, 554), new PointF(296, 544) });
                g.FillRectangle(brush, 296, 534, 4, 20);
                var play = PlayBox;
                if (song != null && play.Contains(mouse)) play.Inflate(3, 3);
                g.FillEllipse(brush, play);
            }
            using (var dark = new SolidBrush(Color.FromArgb(20, 20, 24)))
            {
                if (song != null && song.Playing)
                {
                    g.FillRectangle(dark, 200, 533, 7, 22);
                    g.FillRectangle(dark, 213, 533, 7, 22);
                }
                else g.FillPolygon(dark, new[] { new PointF(203, 532), new PointF(203, 556), new PointF(223, 544) });
            }

            // share button
            bool hover = ShareBox.Contains(mouse);
            Color fillColor = sharing == null ? (hover ? Color.FromArgb(255, 90, 115) : Accent) : Color.FromArgb(hover ? 80 : 45, 255, 255, 255);
            Fill(g, fillColor, ShareBox, 20);
            Write(g, sharing == null ? "Share to Discord" : "Stop sharing", 14, white, ShareBox, StringAlignment.Center, true);
            Write(g, message, 11, Color.FromArgb(255, 180, 120), new RectangleF(16, 640, 388, 20));
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (new Mutex(true, "AppleMusicDiscordApp", out first))
            {
                if (!first) { MessageBox.Show("The app is already running. Check the system tray.", "Apple Music for Discord"); return; }
                try { SetProcessDPIAware(); }
                catch (Exception) { }
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args.Contains("--tray")));
            }
        }
    }
}
