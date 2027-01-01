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
[assembly: AssemblyVersion("3.2.0.0")]
[assembly: AssemblyInformationalVersion("3.2.0-beta.4")]
[assembly: AssemblyFileVersion("3.2.0.0")]

namespace AppleMusicDiscord
{
    class Song
    {
        public string Title, Artist, Album, AppId;
        public bool UniqueSession;
        public long SessionNumber;
        public string RouteKey { get { return UniqueSession && Media.PackagedApple(AppId) ? SessionNumber + "\n" + AppId + "\n" + Id : null; } }
        public double Position, Duration, Offset;
        public DateTime Sampled = DateTime.UtcNow;
        public long StartMs { get { return (long)((Sampled - new DateTime(1970,1,1)).TotalMilliseconds - Position * 1000); } }
        public bool Playing;
        public bool Eligible(DateTime now)
        {
            double age = (now - Sampled).TotalSeconds;
            return Playing && age >= 0 && age < 3 && (Duration == 0 || Position + age < Duration);
        }
        public string Id { get { return Title + "\n" + Artist + "\n" + Album; } }
    }

    class TrackInfo
    {
        public string CoverUrl, Link;
        public bool Matched;
        // Apple search results describe the catalog. Only import a matching public track link.
        internal void ApplyTrackLink(Dictionary<string,object> result)
        {
            object field, id;
            Link = null;
            Matched = false;
            if (result == null || !result.TryGetValue("trackViewUrl",out field) ||
                !result.TryGetValue("trackId",out id) || !(id is int || id is long)) return;
            string number = Convert.ToString(id,CultureInfo.InvariantCulture);
            Uri url;
            if (!Uri.TryCreate(field as string,UriKind.Absolute,out url) || url.Scheme != "https" ||
                url.UserInfo != "" || !url.IsDefaultPort || (url.Host != "music.apple.com" && url.Host != "itunes.apple.com")) return;
            bool songUrl = url.AbsolutePath.Contains("/song/") && url.AbsolutePath.EndsWith("/"+number,StringComparison.Ordinal);
            bool albumUrl = url.AbsolutePath.Contains("/album/") && url.Query.TrimStart('?').Split('&').Contains("i="+number);
            if (!songUrl && !albumUrl) return;
            Link = url.GetLeftPart(UriPartial.Path) + (albumUrl ? "?i=" + number : "");
            Matched = true;
        }
        public Image Cover, Backdrop;
    }

    // Reads and controls Apple Music through Windows' media controls.
    static class Media
    {
        static object manager, current, previous;
        static long sessionNumber;

        // Windows' media controls are reached by reflection, so no extra DLLs are needed.
        static async Task<object> Await(object operation, Type resultType)
        {
            var extensions = Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")
                .GetType("System.WindowsRuntimeSystemExtensions", true);
            var asTask = extensions.GetMethods().First(m => m.Name == "AsTask" && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType.Name == "IAsyncOperation`1");
            var task = (Task)asTask.MakeGenericMethod(resultType).Invoke(null, new[] { operation });
            if (await Task.WhenAny(task, Task.Delay(3500)) != task)
            {
                ObserveLateResult(task);
                throw new TimeoutException("Windows media controls timed out.");
            }
            await task;
            return task.GetType().GetProperty("Result").GetValue(task, null);
        }

        static async void ObserveLateResult(Task task)
        {
            try { await task; } catch (Exception) { } // Superseded Windows request.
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

        internal static bool PackagedApple(string id)
        {
            const string prefix = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!";
            return id != null && id.Length > prefix.Length && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Apple(string id)
        {
            return PackagedApple(id) || String.Equals(id,"AppleMusic.exe",StringComparison.OrdinalIgnoreCase);
        }

        internal static string Clean(string value)
        {
            string text = (value ?? "").Replace('\n',' ').Replace('\r',' ').Trim();
            if (text.Length <= 1024) return text;
            return text.Substring(0, char.IsHighSurrogate(text[1023]) ? 1023 : 1024);
        }

        internal static Song Create(string title, string artist, string album, bool playing,
            double offset, double end, double position, double age)
        {
            title = Clean(title);
            if (title.Length == 0) return null;
            var parts = Clean(artist).Split(new[] { " \u2014 " }, 2, StringSplitOptions.None);
            album = Clean(album);
            if (album.Length == 0 && parts.Length == 2) album = Clean(parts[1]);
            foreach (var suffix in new[] { " - Single", " - EP" })
                if (album.EndsWith(suffix, StringComparison.Ordinal)) album = album.Substring(0, album.Length - suffix.Length);
            double duration = Math.Max(0, end - offset);
            if (duration > TimeSpan.MaxValue.TotalSeconds - 1) return null;
            double elapsed = Math.Max(0, position - offset);
            // A sample older than the entire track is expired, not back at its last position.
            if (playing && age > 0 && duration > 0) elapsed += age;
            return new Song { Title = title, Artist = Clean(parts[0]), Album = album, Playing = playing,
                Offset = offset, Duration = duration, Position = Math.Min(elapsed, duration) };
        }

        static string Status(object session)
        {
            return Get(Call(session, "GetPlaybackInfo"), "PlaybackStatus").ToString();
        }

        static bool uniqueSession;
        internal static object Select(IEnumerable sessions, object preferred = null)
        {
            object paused = null, playing = null;
            int playingCount = 0;
            bool complete = true;
            foreach (object session in sessions)
            {
                try
                {
                    if (!Apple((string)Get(session, "SourceAppUserModelId"))) continue;
                    string state = Status(session);
                    if (state == "Playing") playingCount++;
                    if (state == "Playing" && (playing == null || ReferenceEquals(session, preferred))) playing = session;
                    if (state == "Paused" && (paused == null || ReferenceEquals(session, preferred))) paused = session;
                }
                catch (TargetInvocationException) { complete=false; } // A session disappeared during enumeration.
            }
            uniqueSession = complete && playingCount == 1;
            return playing ?? paused;
        }

        public static async Task<Song> ReadAsync()
        {
            current = null;
            try
            {
                if (manager == null)
                {
                    Type type = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType=WindowsRuntime", true);
                    manager = await CallAsync(type, null, "RequestAsync");
                }
                return await SnapshotAsync(Selected, session =>
                    CallAsync(session.GetType(), session, "TryGetMediaPropertiesAsync"));
            }
            catch { manager = null; throw; }
        }

        static object Selected()
        {
            return Select((IEnumerable)Call(manager, "GetSessions"), Call(manager, "GetCurrentSession"));
        }

        internal static async Task<Song> SnapshotAsync(Func<object> select, Func<object,Task<object>> read)
        {
            current = null;
            object session = select();
            if (session == null) return null;
            var before = Call(session,"GetTimelineProperties");
            var started = Stopwatch.StartNew();
            var info = await read(session);
            // Metadata belongs only to the same session. A replacement can have the same app ID.
            if (info == null || !ReferenceEquals(session, select())) return null;
            var state = Status(session);
            if (state != "Paused" && state != "Playing") return null;
            var line = Call(session,"GetTimelineProperties");
            double delta = ((TimeSpan)Get(line,"Position") - (TimeSpan)Get(before,"Position")).TotalSeconds;
            if (!Equals(Get(before,"EndTime"), Get(line,"EndTime")) ||
                !Equals(Get(before,"StartTime"), Get(line,"StartTime")) ||
                delta < -1 || delta > started.Elapsed.TotalSeconds + 2) return null;
            string artist = Clean((string)Get(info, "Artist"));
            if (artist.Length == 0) artist = (string)Get(info, "AlbumArtist");
            var result = Create((string)Get(info, "Title"), artist, (string)Get(info, "AlbumTitle"),
                state == "Playing", ((TimeSpan)Get(line,"StartTime")).TotalSeconds,
                ((TimeSpan)Get(line,"EndTime")).TotalSeconds, ((TimeSpan)Get(line,"Position")).TotalSeconds,
                (DateTimeOffset.UtcNow - (DateTimeOffset)Get(line,"LastUpdatedTime")).TotalSeconds);
            if (result != null)
            {
                if (!ReferenceEquals(previous,session)) sessionNumber++;
                previous = session;
                result.SessionNumber = sessionNumber;
                result.AppId = (string)Get(session,"SourceAppUserModelId");
                result.UniqueSession = uniqueSession;
                current = session;
            }
            return result;
        }

        // action: TryTogglePlayPauseAsync, TrySkipNextAsync, TrySkipPreviousAsync, TryChangePlaybackPositionAsync
        public static async Task ControlAsync(string action, params object[] args)
        {
            if (current == null || !ReferenceEquals(current, Selected())) return;
            MethodInfo method = current.GetType().GetMethod(action);
            if (!(bool)await Await(method.Invoke(current, args), method.ReturnType.GetGenericArguments()[0]))
                throw new IOException("Apple Music declined this control.");
        }
    }

    // Talks to the Discord desktop app over its local named pipe.
    class Discord : IDisposable
    {
        static readonly int Pid = GetPid();
        static int GetPid() { using (var process = Process.GetCurrentProcess()) return process.Id; }
        readonly Stream pipe;
        readonly SemaphoreSlim writer = new SemaphoreSlim(1,1);
        TaskCompletionSource<bool> pending;
        string nonce;
        Task listener;
        volatile bool closed;
        internal Discord(Stream stream) { pipe = stream; }

        static async Task<Stream> OpenPipe(int index)
        {
            var stream = new NamedPipeClientStream(".", "discord-ipc-" + index, PipeDirection.InOut,
                PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
            try { await Task.Run(() => stream.Connect(200)); return stream; }
            catch { stream.Dispose(); throw; }
        }

        internal static async Task<Discord> OpenAsync(string clientId, CancellationToken token,
            Func<int,Task<Stream>> open = null)
        {
            if (open == null) open = OpenPipe;
            for (int index = 0; index < 10; index++)
            {
                token.ThrowIfCancellationRequested();
                Discord candidate = null;
                try
                {
                    candidate = new Discord(await open(index));
                    token.ThrowIfCancellationRequested();
                    using (token.Register(candidate.Dispose))
                        await candidate.ConnectAsync(clientId, token);
                    token.ThrowIfCancellationRequested();
                    return candidate;
                }
                catch (Exception)
                {
                    if (candidate != null) candidate.Dispose();
                    token.ThrowIfCancellationRequested();
                }
            }
            throw new IOException("Discord did not accept the connection.");
        }

        public async Task ConnectAsync(string clientId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await SendAsync(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", clientId } });
        }

        public Task SetActivityAsync(Activity activity)
        {
            return SendAsync(1, new Dictionary<string, object> {
                { "cmd", "SET_ACTIVITY" }, { "nonce", Guid.NewGuid().ToString() },
                { "args", new Dictionary<string, object> { { "pid", Pid }, { "activity", activity.Data } } } });
        }

        async Task WriteAsync(int op, byte[] body)
        {
            byte[] frame = new byte[8 + body.Length];
            BitConverter.GetBytes(op).CopyTo(frame, 0);
            BitConverter.GetBytes(body.Length).CopyTo(frame, 4);
            body.CopyTo(frame, 8);
            await writer.WaitAsync();
            try { await pipe.WriteAsync(frame, 0, frame.Length); }
            finally { writer.Release(); }
        }

        internal bool Closed { get { return closed || (listener != null && listener.IsCompleted); } }

        async Task SendAsync(int op, Dictionary<string, object> payload)
        {
            if (Closed || pending != null) throw new IOException("Discord pipe is not available.");
            var response = pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            nonce = op == 0 ? null : (string)payload["nonce"];
            try
            {
                if (listener == null) listener = ListenAsync();
                var work = ExchangeAsync(op, payload, response.Task);
                if (await Task.WhenAny(work, Task.Delay(5000)) != work)
                {
                    Dispose();
                    Observe(work);
                    throw new IOException("Discord did not answer.");
                }
                await work;
                if (Closed) throw new IOException("Discord disconnected.");
            }
            catch { Dispose(); throw; }
            finally { pending = null; }
        }

        static async void Observe(Task task)
        {
            try { await task; } catch (Exception) { } // Timed-out operation, pipe already closed.
        }

        async Task ExchangeAsync(int op, Dictionary<string,object> payload, Task<bool> response)
        {
            await WriteAsync(op, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(payload)));
            if (!await response) throw new IOException("Discord rejected or closed the request.");
        }

        // One reader serves the entire connection, including idle pings and disconnects.
        async Task ListenAsync()
        {
            var json = new JavaScriptSerializer { RecursionLimit = 32 };
            var utf8 = new UTF8Encoding(false,true);
            int consecutive = 0;
            try
            {
                while (!closed)
                {
                    byte[] header = await ReadExactAsync(8);
                    int code = BitConverter.ToInt32(header, 0);
                    int length = BitConverter.ToInt32(header, 4);
                    if (length < 0 || length > 65536) break;
                    byte[] bytes = await ReadExactAsync(length);
                    if (++consecutive == 32) { consecutive = 0; await Task.Yield(); }
                    if (code == 3) { await WriteAsync(4, bytes); continue; }
                    if (code == 4) continue;
                    if (code != 1) break;
                    var reply = json.Deserialize<Dictionary<string,object>>(utf8.GetString(bytes));
                    object evt, received, cmd;
                    reply.TryGetValue("evt", out evt);
                    reply.TryGetValue("nonce", out received);
                    reply.TryGetValue("cmd", out cmd);
                    var waiting = pending;
                    if (waiting == null || waiting.Task.IsCompleted) continue;
                    if (Equals(evt,"ERROR"))
                    {
                        if (received == null || Equals(received,nonce)) break;
                        continue;
                    }
                    if (nonce == null ? Equals(evt,"READY") && Equals(cmd,"DISPATCH") :
                        evt == null && Equals(received,nonce) && Equals(cmd,"SET_ACTIVITY"))
                        waiting.TrySetResult(true);
                }
            }
            catch (Exception) { } // Malformed or broken pipe. Reconnect on a new stream.
            finally { Dispose(); }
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

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            var waiting = pending;
            if (waiting != null) waiting.TrySetResult(false);
            pipe.Dispose();
        }
    }

    // Per connection. Only a matching acknowledgment advances the published state.
    class Presence
    {
        string key;
        long start;
        DateTime sent = DateTime.MinValue, lastSong = DateTime.MinValue;
        public string PublishedId { get; private set; }

        public Activity Acknowledged { get; private set; }

        internal async Task<bool> Update(Discord discord, Song song, TrackInfo info, bool buttons, DateTime now,
            ActivityOptions options = null, OutputSample route = null, QualitySample quality = null)
        {
            if (discord.Closed) throw new IOException("Discord disconnected.");
            options = options ?? new ActivityOptions();
            var next = Activity.Build(song,info,buttons,options,route,now,quality);
            double sinceSong = (now - lastSong).TotalSeconds;
            bool throttle = sinceSong >= 0 && sinceSong < 4;
            // Clear stale track or output evidence immediately while a replacement is throttled.
            if (next.Data != null && throttle && (PublishedId != next.SongId ||
                (Acknowledged != null && Acknowledged.OutputText.Length > 0 && Acknowledged.OutputText != next.OutputText) ||
                (Acknowledged != null && Acknowledged.QualityText.Length > 0 && Acknowledged.QualityText != next.QualityText)))
                next = Activity.Build(null,null,false,options,null,now);
            double wait = (now - sent).TotalSeconds;
            bool changed = key != next.Fingerprint || Math.Abs(next.Start - start) > 1500;
            if (wait >= 0 && wait < 20 && (!changed || (next.Data != null && throttle))) return false;
            await discord.SetActivityAsync(next);
            sent = now;
            if (next.Data != null) lastSong = now;
            PublishedId = next.SongId;
            key = next.Fingerprint;
            start = next.Start;
            Acknowledged = next;
            return true;
        }
    }

    partial class MainForm : Form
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
        readonly CheckBox betaBox = new CheckBox { Text = "Include beta releases (optional)" };
        readonly CheckBox artworkBox = new CheckBox { Text = "Send title + artist to Apple for covers" };
        readonly CheckBox shareBox = new CheckBox { Text = "Share now and on next start" };
        Discord active;
        bool artwork, buttons;
        int updateRequest;
        bool freshForSharing;
        string savedId, liveId;
        string mediaError = "";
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
            BuildQuality();
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, (s, e) => Restore());
            var toggle = menu.Items.Add("&Share to Discord", null, (s, e) => ToggleSharing());
            menu.Opening += (s, e) => toggle.Text = sharing == null ? "&Share to Discord" : "&Stop sharing";
            menu.Items.Add("Song &quality...", null, (s,e) => { Restore(); EditQuality(); });
            menu.Items.Add("Se&ttings", null, (s, e) => { Restore(); ShowSettings(); });
            menu.Items.Add("Exit", null, (s, e) => Close());
            tray.Icon = Icon;
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => Restore();
            ShowInTaskbar = true;
            Resize += (s, e) => tray.Visible = WindowState == FormWindowState.Minimized;
            FormClosed += (s, e) => { Stop(); tray.Dispose(); menu.Dispose(); };

            Shown += (s, e) =>
            {
                WatchAsync();
                if (!ValidId()) ShowSettings();
                else if (shareBox.Checked) ToggleSharing();
                if (inTray && ValidId())
                {
                    WindowState = FormWindowState.Minimized;
                    Hide();
                    tray.Visible = true;
                }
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

        void ShowSettings()
        {
            ++updateRequest;
            draftOptions = options;
            idBox.Text = savedId;
            shareBox.Checked = sharing != null || (savedId.Length == 0 && EnabledPreference("sharing.txt"));
            artworkBox.Checked = artwork;
            buttonsBox.Checked = buttons;
            betaBox.Checked = ReadFile("channel.txt") == "beta";
            panel.Visible = true;
            idBox.Focus();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == (Keys.Control | Keys.Q)) { EditQuality(); return true; }
            if (key == (Keys.Control | Keys.Oemcomma)) { ShowSettings(); return true; }
            if (key == Keys.Escape && panel.Visible) { panel.Visible = false; return true; }
            if (key == (Keys.Control | Keys.S) && !panel.Visible) { ToggleSharing(); return true; }
            return base.ProcessCmdKey(ref msg, key);
        }

        void BuildSettings()
        {
            panel.SetBounds(S(30), S(55), S(360), S(530));
            panel.BackColor = Color.FromArgb(30, 30, 38);
            panel.Visible = false;
            Add(new Label { Text = "Settings", Font = new Font("Segoe UI Semibold", 15) }, 24, 18, 300, 34);
            Add(new Label { Text = "Discord Application ID" }, 24, 66, 310, 22);
            idBox.BackColor = Color.FromArgb(46, 46, 56);
            idBox.ForeColor = Color.White;
            idBox.BorderStyle = BorderStyle.FixedSingle;
            idBox.AccessibleName = "Discord Application ID";
            Add(idBox, 24, 92, 312, 26);
            var link = new LinkLabel { Text = "Get your ID from the Discord Developer Portal", LinkColor = Accent };
            link.LinkClicked += (s, e) => Open("https://discord.com/developers/applications");
            Add(link, 24, 126, 320, 22);
            Add(buttonsBox, 24, 166, 320, 26);
            Add(startupBox, 24, 198, 320, 26);
            Add(shareBox, 24, 230, 320, 26);
            Add(artworkBox, 24, 262, 320, 26);
            Add(betaBox, 24, 294, 320, 26);
            betaBox.Checked = ReadFile("channel.txt") == "beta";
            panel.VisibleChanged += (s,e) => { if (!panel.Visible) ++updateRequest; };
            betaBox.CheckedChanged += (s,e) => ++updateRequest;
            var check = new Button { Text = "Check for updates  /  " + Updates.Current, FlatStyle = FlatStyle.Flat };
            check.Click += async (sender, args) =>
            {
                int request = ++updateRequest;
                check.Enabled = false;
                check.Text = "Checking GitHub...";
                try { await Updates.Check(this, betaBox.Checked,
                    () => !IsDisposed && panel.Visible && request == updateRequest); }
                finally
                {
                    if (!IsDisposed)
                    {
                        check.Enabled = true;
                        check.Text = "Check for updates  /  " + Updates.Current;
                    }
                }
            };
            var activity = new Button { Text = "&Activity and preview...", FlatStyle = FlatStyle.Flat };
            activity.Click += (sender,args) => EditActivity();
            Add(activity,24,332,312,36);
            Add(check, 24, 378, 312, 36);
            var save = new Button { Text = "Save", FlatStyle = FlatStyle.Flat, BackColor = Accent };
            save.FlatAppearance.BorderSize = 0;
            save.Click += (s, e) => Save();
            Add(save, 24, 436, 312, 40);
            Add(new Label { Text = "Ctrl+,  Settings      Ctrl+S  Share / stop" }, 24, 490, 312, 24);
            Controls.Add(panel);

            options = draftOptions = ActivityOptions.Decode(ReadFile("activity.txt"));
            savedId = idBox.Text = ReadFile("id.txt");
            artwork = EnabledPreference("artwork.txt");
            shareBox.Checked = EnabledPreference("sharing.txt");
            buttons = buttonsBox.Checked = ReadFile("buttons.txt") != "off";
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

        // Preserve existing installations, but a damaged preference must not enable sharing.
        bool EnabledPreference(string name)
        {
            try { return File.ReadAllText(Path.Combine(folder, name)).Trim() == "on"; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        string ReadFile(string name)
        {
            try { return File.ReadAllText(Path.Combine(folder, name)).Trim(); }
            catch (Exception) { return ""; }
        }

        bool ValidId(string candidate = null)
        {
            string id = candidate ?? savedId;
            ulong value;
            return id.Length >= 17 && id.Length <= 20 && id[0] != '0'
                && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        void Save()
        {
            if (shareBox.Checked && !ValidId(idBox.Text.Trim())) { MessageBox.Show(this, "The Application ID is a long number. Please paste it again.", Text); return; }
            // Privacy takes effect even if a later registry or file write fails.
            if (sharing != null) Stop();
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "sharing.txt"), "off");
                if (idBox.Text.Trim().Length != 0 && !ValidId(idBox.Text.Trim()))
                {
                    MessageBox.Show(this, "Sharing is off. Enter a valid ID or clear the field to save other settings.", Text);
                    return;
                }
                File.WriteAllText(Path.Combine(folder, "activity.txt"), draftOptions.Encode());
                File.WriteAllText(Path.Combine(folder, "artwork.txt"), artworkBox.Checked ? "on" : "off");
                File.WriteAllText(Path.Combine(folder, "channel.txt"), betaBox.Checked ? "beta" : "stable");
                File.WriteAllText(Path.Combine(folder, "id.txt"), idBox.Text.Trim());
                File.WriteAllText(Path.Combine(folder, "buttons.txt"), buttonsBox.Checked ? "on" : "off");
                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (startupBox.Checked) key.SetValue("AppleMusicDiscord", "\"" + Application.ExecutablePath + "\" --tray");
                    else key.DeleteValue("AppleMusicDiscord", false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Sharing stopped for now. Settings may not persist. Check before restarting.\n" + ex.Message, Text);
                return;
            }
            panel.Visible = false;
            savedId = idBox.Text.Trim();
            options = draftOptions;
            artwork = artworkBox.Checked;
            buttons = buttonsBox.Checked;
            if (shareBox.Checked) ToggleSharing();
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
                    var requestOwner = sharing;
                    song = await Media.ReadAsync();
                    freshForSharing = sharing != null && requestOwner == sharing;
                    if (IsDisposed) return;
                    mediaError = "";
                    info = song == null || !freshForSharing || !artwork || song.Artist.Length == 0 ? null : Lookup(song);
                }
                catch (Exception) { song = null; info = null; mediaError = "Apple Music unavailable. Retrying..."; }
                if (IsDisposed) return;
                RefreshOutput();
                RefreshQuality();
                tray.Text = "Apple Music for Discord - " + State();
                if (Visible) Invalidate();
                await Task.Delay(1000);
            }
#endif
        }

        TrackInfo Lookup(Song s)
        {
            TrackInfo found;
            if (tracks.TryGetValue(s.Id, out found)) return found;
            if (tracks.Count >= 16) ClearTracks();
            found = tracks[s.Id] = new TrackInfo();
            FetchAsync(s, found);
            return found;
        }

        void ClearTracks()
        {
            info = null;
            foreach (var track in tracks.Values)
            {
                if (track.Cover != null) track.Cover.Dispose();
                if (track.Backdrop != null) track.Backdrop.Dispose();
            }
            tracks.Clear();
        }

        bool Cached(Song s, TrackInfo target)
        {
            TrackInfo cached;
            return tracks.TryGetValue(s.Id, out cached) && cached == target;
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
                {
                    string query = "https://itunes.apple.com/search?media=music&entity=song&limit=10&country="
                        + country + "&term=" + Uri.EscapeDataString(s.Title + " " + s.Artist);
                    string json = Encoding.UTF8.GetString(await Task.Run(() => Updates.Fetch(query, 524288, false)));
                    if (!Cached(s,target)) return;
                    var data = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    var results = ((object[])data["results"]).Cast<Dictionary<string, object>>().ToList();
                    var sameArtist = results.Where(r => Same(Text_(r, "artistName"), s.Artist)).ToList();
                    var best = sameArtist.FirstOrDefault(r => Same(Text_(r, "trackName"), s.Title) && Has(Text_(r, "collectionName"), s.Album))
                        ?? sameArtist.FirstOrDefault(r => Same(Text_(r, "trackName"), s.Title));
                    target.ApplyTrackLink(best);
                    if (target.Link == null)
                        target.Link = "https://music.apple.com/" + country + "/search?term=" + Uri.EscapeDataString(s.Title + " " + s.Artist);
                    var picture = best;
                    if (picture == null) return;
                    string url = Text_(picture, "artworkUrl100").Replace("100x100", "600x600");
                    Uri cover;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out cover) || cover.Scheme != "https" || cover.UserInfo != "" || !cover.IsDefaultPort ||
                        !cover.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase)) return;
                    byte[] bytes = await Task.Run(() => Updates.Fetch(url, 4194304, false));
                    if (!Cached(s,target)) return;
                    using (var stream = new MemoryStream(bytes))
                    using (var image = Image.FromStream(stream))
                    {
                        if (image.Width > 2048 || image.Height > 2048) return;
                        target.Cover = new Bitmap(image);
                    }
                    target.Backdrop = Shrink(target.Cover);
                    target.CoverUrl = url;
                }
            }
            catch (Exception) { retry = true; }
            if (retry && Cached(s,target))
            {
                if (target.Cover != null) { target.Cover.Dispose(); target.Cover = null; }
                await Task.Delay(15000);
                TrackInfo cached;
                if (tracks.TryGetValue(s.Id, out cached) && cached == target) tracks.Remove(s.Id);
            }
            if (!IsDisposed) Invalidate();
        }

        static bool Same(string a, string b) { return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase); }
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

        void Stop()
        {
            if (sharing != null) sharing.Cancel();
            sharing = null;
            freshForSharing = false;
            outputMonitor.Reset();
            quality.Clear();
            PaintQuality();
            acknowledged = null;
            if (active != null) active.Dispose();
            active = null;
            connected = published = false;
            liveId = message = "";
            ClearTracks();
            if (!IsDisposed) Invalidate();
        }

        void ToggleSharing()
        {
            if (sharing == null && !ValidId()) { Restore(); ShowSettings(); return; }
            bool start = sharing == null;
            if (!start) Stop();
            shareBox.Checked = start;
            message = "";
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder,"sharing.txt"), start ? "on" : "off");
            }
            catch (IOException) { message = "Sharing preference could not be saved."; }
            catch (UnauthorizedAccessException) { message = "Sharing preference could not be saved."; }
            if (start && message.Length != 0)
            {
                shareBox.Checked = false;
                MessageBox.Show(this, message + " Sharing remains off.", Text);
                return;
            }
            if (start) StartSharing();
            else if (message.Length != 0) MessageBox.Show(this, "Sharing stopped for now. Settings could not be saved and sharing may restart next time.", Text);
        }

        async void StartSharing()
        {
            var source = sharing = new CancellationTokenSource();
            var token = source.Token;
            string id = savedId;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Closing the pipe (on Stop or exit) also clears the activity
                    using (var discord = await Discord.OpenAsync(id, token))
                    {
                        token.ThrowIfCancellationRequested();
                        active = discord;
                        var presence = new Presence();
                        while (!token.IsCancellationRequested)
                        {
                            if (await presence.Update(discord, freshForSharing ? song : null, info, buttons, DateTime.UtcNow, options, outputMonitor.Current, shareBadge ? quality.Current : null))
                            {
                                token.ThrowIfCancellationRequested();
                                connected = true;
                                acknowledged = presence.Acknowledged;
                                liveId = presence.PublishedId;
                                published = liveId != null;
                                message = "";
                                Invalidate();
                            }
                            await Task.Delay(500, token);
                        }
                    }
                }
                catch (OperationCanceledException) { if (!token.IsCancellationRequested) connected = false; }
                catch (Exception)
                {
                    if (token.IsCancellationRequested || IsDisposed) break;
                    connected = false;
                    message = "Discord unavailable. Retrying in 5 seconds.";
                    Invalidate();
                }
                if (!token.IsCancellationRequested)
                {
                    active = null;
                    acknowledged = null;
                    liveId = null;
                    published = false;
                }
                if (!token.IsCancellationRequested)
                    try { await Task.Delay(5000, token); } catch (OperationCanceledException) { }
            }
            source.Dispose();
        }

        // ---------- mouse ----------

        static void Open(string url)
        {
            try { Process.Start(url); }
            catch (Exception) { }
        }

        bool Clickable(PointF p)
        {
            if (panel.Visible) return GearBox.Contains(p);
            if (GearBox.Contains(p) || ShareBox.Contains(p)) return true;
            if (song == null) return false;
            return PrevBox.Contains(p) || PlayBox.Contains(p) || NextBox.Contains(p) || (song.Duration > 0 && SeekBox.Contains(p))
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
                if (GearBox.Contains(p)) { if (panel.Visible) panel.Visible = false; else ShowSettings(); }
                else if (panel.Visible) return;
                else if (ShareBox.Contains(p)) ToggleSharing();
                else if (PrevBox.Contains(p)) await Media.ControlAsync("TrySkipPreviousAsync");
                else if (PlayBox.Contains(p)) await Media.ControlAsync("TryTogglePlayPauseAsync");
                else if (NextBox.Contains(p)) await Media.ControlAsync("TrySkipNextAsync");
                else if ((song.Duration > 0 && SeekBox.Contains(p)))
                {
                    double part = Math.Max(0, Math.Min(1, (p.X - Bar.X) / Bar.Width));
                    await Media.ControlAsync("TryChangePlaybackPositionAsync", (long)((song.Offset + part * song.Duration) * TimeSpan.TicksPerSecond));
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

        string State()
        {
            return sharing == null ? "Not sharing" : !connected ? "Connecting..." :
                song == null ? "Waiting for music" : !song.Playing ? "Paused" :
                published && liveId == song.Id && song.Eligible(DateTime.UtcNow) ? "Live on Discord" : "Updating...";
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
            string state = State();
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
            Write(g, mediaError.Length > 0 ? mediaError : message, 11, Color.FromArgb(255, 180, 120), new RectangleF(16, 640, 388, 20));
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
                if (!first) { MessageBox.Show("The app is already running. Check the taskbar or system tray.", "Apple Music for Discord"); return; }
                try { SetProcessDPIAware(); }
                catch (Exception) { }
                if ((int)ServicePointManager.SecurityProtocol != 0)
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args.Contains("--tray")));
            }
        }
    }
}
