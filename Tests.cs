using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using AppleMusicDiscord;
using Map = System.Collections.Generic.Dictionary<string,object>;

class Tests
{
    static int count;
    static void Assert(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
        count++;
    }

    class Session
    {
        public string SourceAppUserModelId {get;set;}
        public string PlaybackStatus {get;set;}
        public string Title {get;set;}
        public string Artist {get;set;}
        public string AlbumArtist {get;set;}
        public string AlbumTitle {get;set;}
        public DateTimeOffset LastUpdatedTime {get;set;}
        public TimeSpan Position {get;set;}
        public TimeSpan StartTime {get;set;}
        public TimeSpan EndTime {get;set;}
        public Session GetTimelineProperties() { return (Session)MemberwiseClone(); }
        public Session GetPlaybackInfo() { return this; }
    }

    class FakePipe : MemoryStream
    {
        public volatile bool Pong;
        public bool Reject, Hang;
        public string BadHandshake;
        public Map Last;
        public int Count;
        JavaScriptSerializer js = new JavaScriptSerializer();
        Queue<byte> bytes = new Queue<byte>();
        readonly SemaphoreSlim available = new SemaphoreSlim(0);
        bool done;

        public void Frame(int code, string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var length = code == -1 ? 65537 : body.Length;
            lock (bytes)
            {
                foreach (var buffer in new[] {BitConverter.GetBytes(code == -1 ? 1 : code),BitConverter.GetBytes(length),body})
                    foreach (byte b in buffer) bytes.Enqueue(b);
                available.Release();
            }
        }
        public override Task WriteAsync(byte[] b, int offset, int length, CancellationToken ct)
        {
            int op = BitConverter.ToInt32(b,offset);
            if (op == 4) Pong = true;
            else if (op == 0)
            {
                if (!Hang) Frame(1,BadHandshake ?? "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\"}");
            }
            else
            {
                Count++;
                var obj = js.Deserialize<Map>(Encoding.UTF8.GetString(b,offset+8,length-8));
                Last = (Map)((Map)obj["args"])["activity"];
                Frame(3,"{}");
                Frame(1,"{\"nonce\":\"unrelated\"}");
                Frame(1,Reject ? "{ \"evt\" : \"ERROR\" }" : js.Serialize(new { cmd="SET_ACTIVITY",nonce=obj["nonce"] }));
            }
            return Task.FromResult(0);
        }
        public override async Task<int> ReadAsync(byte[] b,int offset,int length,CancellationToken ct)
        {
            while (true)
            {
                lock (bytes)
                {
                    if (done) return 0;
                    int n = Math.Min(2,Math.Min(length,bytes.Count));
                    for (int i=0;i<n;i++) b[offset+i]=bytes.Dequeue();
                    if (n > 0) return n;
                }
                await available.WaitAsync(ct);
            }
        }
        protected override void Dispose(bool disposing)
        {
            lock (bytes) { done = true; available.Release(); }
            base.Dispose(disposing);
        }
    }

    static void Reject(Action action, string name)
    {
        try { action(); }
        catch (InvalidDataException) { Assert(true,name); return; }
        throw new Exception(name);
    }

    static void SessionRaces(string id)
    {
        var a = new Session { SourceAppUserModelId = id, PlaybackStatus = "Playing",
            Title = "A", AlbumArtist = "Fallback", EndTime = TimeSpan.FromMinutes(3),
            LastUpdatedTime = DateTimeOffset.UtcNow, Position = TimeSpan.FromSeconds(42) };
        var b = new Session {SourceAppUserModelId = id, PlaybackStatus = "Playing", Title = "B"};
        Assert(Media.Select(new[]{a,b}, b) == b, "current Apple session breaks playing tie");
        var pending = new TaskCompletionSource<object>();
        Session active = a;
        var sample = Media.SnapshotAsync(() => active, x => pending.Task);
        active = b;
        pending.SetResult(a);
        Assert(sample.GetAwaiter().GetResult() == null,"late result after same-app session replacement");
        Func<Action,Song> race = change => Media.SnapshotAsync(() => a, x => {
            change(); return Task.FromResult<object>(a);
        }).GetAwaiter().GetResult();
        Assert(race(() => a.PlaybackStatus = "Stopped") == null,"stop while reading metadata");
        var paused = race(() => a.PlaybackStatus = "Paused");
        Assert(!paused.Playing && paused.Position == 42 && paused.Artist == "Fallback","pause during read and album artist fallback");
        a.PlaybackStatus = "Playing";
        Assert(race(() => a.Position = TimeSpan.Zero) == null,"timeline reset during metadata read");
        Assert(race(() => a.EndTime = TimeSpan.FromSeconds(90)) == null,"duration transition during metadata read");
        Assert(race(() => {}) != null, "next coherent sample accepted");
        var stale = Media.Create("A","Artist","Album",true,0,10,1,11);
        Assert(!stale.Eligible(stale.Sampled),"expired timeline cannot restart an old song");
    }

    static async Task TransportTests()
    {
        var token = CancellationToken.None;
        string id = "12345678901234567";
        var broken = new FakePipe { BadHandshake = "{" };
        var good = new FakePipe();
        using (var client = await Discord.OpenAsync(id,token,index => Task.FromResult<Stream>(index == 0 ? broken : good)))
        {
            Assert(!broken.CanRead && !client.Closed, "malformed handshake falls through to healthy pipe");
            good.Frame(3,"{}");
            Assert(SpinWait.SpinUntil(() => good.Pong,2000),"idle ping answered without a status update");
            var presence = new Presence();
            var a = Media.Create("A","Artist","Album",true,0,100,20,0);
            var b = Media.Create("B","Artist","Album",true,0,120,2,0);
            var now = a.Sampled;
            Assert(await presence.Update(client,a,null,false,now) && presence.PublishedId == a.Id,"initial song acknowledged");
            b.Sampled = now.AddSeconds(1);
            Assert(await presence.Update(client,b,null,false,b.Sampled) && good.Last == null,"fast track switch immediately clears old title");
            Assert(!await presence.Update(client,b,null,false,now.AddSeconds(2)) && good.Count == 2,"no redundant clear during throttle");
            b.Sampled = now.AddSeconds(4);
            Assert(await presence.Update(client,b,null,false,b.Sampled) && (string)good.Last["details"] == "B ","replacement published after throttle");
            b.Playing = false;
            Assert(await presence.Update(client,b,null,false,now.AddSeconds(4.1)) && good.Last == null,"pause clears without waiting");
            b.Playing = true;
            b.Sampled = now.AddSeconds(8);
            Assert(await presence.Update(client,b,null,false,b.Sampled),"resume republishes");
            Assert(await presence.Update(client,null,null,false,now.AddSeconds(8.1)) && good.Last == null,"session loss clears");
            b.Sampled = now.AddSeconds(12);
            await presence.Update(client,b,null,false,b.Sampled);
            Assert(await presence.Update(client,b,null,false,now.AddSeconds(15)) && good.Last == null,"stale sample clears while polling stalls");
            good.Frame(2,"{}");
            Assert(SpinWait.SpinUntil(() => client.Closed,2000),"idle Discord close detected");
            try { await presence.Update(client,null,null,false,now.AddSeconds(16)); throw new Exception(); }
            catch(IOException) { Assert(true,"dead pipe triggers reconnect even on unchanged state"); }
        }
        var healthy = new FakePipe();
        using(var client = await Discord.OpenAsync(id, token, i => Task.FromResult<Stream>(healthy)))
        {
            var current = Media.Create("Latest","Artist","Album",true,0,100,20,0);
            Assert(await new Presence().Update(client,current,null,false,current.Sampled)
                && (string)healthy.Last["details"] == "Latest", "reconnect publishes only current sample");
            healthy.Frame(-1,"");
            Assert(SpinWait.SpinUntil(() => client.Closed,2000),"oversized IPC frame closes connection");
        }
        using (var cts = new CancellationTokenSource())
        {
            var hanging = new FakePipe { Hang = true };
            int calls = 0;
            var attempt = Discord.OpenAsync(id,cts.Token,i => { calls++; return Task.FromResult<Stream>(hanging); });
            cts.Cancel();
            try { await attempt; throw new Exception(); }
            catch (OperationCanceledException) { Assert(!hanging.CanRead && calls == 1,"stop during handshake cancels all retries"); }
        }
    }

    static Updates.Release Release(string tag,bool beta)
    {
        var a = new Updates.Asset { name="AppleMusicDiscord-Setup.exe",size=4096,state="uploaded",
            digest="sha256:"+new string('a',64),
            browser_download_url="https://github.com/arunxdev-007/AppleMusicDiscord/releases/download/"+tag+"/AppleMusicDiscord-Setup.exe" };
        return new Updates.Release {tag_name=tag,prerelease=beta,draft=false,assets=new[]{a}};
    }

    static async Task ActivityTests()
    {
        const string app = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
        var song=Media.Create("Night Drive","Arun","City",true,0,225,45,0);
        song.AppId=app;
        song.UniqueSession=true;
        var now=song.Sampled;
        var other=new RenderSession {Active=true, AppId="Other.Player",FormFactor=1, MixRate=48000};
        var headphones=new RenderSession {Active=true,AppId=app,FormFactor=3,MixRate=192000};
        var speakers=new RenderSession {Active=true,AppId=app,FormFactor=1,MixRate=44100};
        Func<RenderSession[],OutputSample> resolve = rows => RenderSession.Resolve(app,song.RouteKey,now,rows);
        var selected=resolve(new[]{other,headphones});
        Assert(selected.Kind==OutputKind.Headphones,"default speakers ignored when Apple Music uses headphones");
        Assert(resolve(new[]{other})==null,"no default output substitute");
        Assert(resolve(new[]{speakers,headphones})==null,"multiple matching routes omitted");
        Assert(resolve(new[]{headphones,headphones})==null,"multiple candidate streams omitted");
        Assert(resolve(new[]{headphones,new RenderSession {Active=true,AppId=null}})==null,"unknown active ownership omitted");
        Assert(resolve(new[]{new RenderSession {Active=true,AppId=app,OwnerStatus=0x0889000d}})==null,"multi-process success code rejected");
        Assert(resolve(new[]{new RenderSession {Active=true,AppId=app,OwnerStatus=-1}})==null,"session ownership failure rejected");
        Assert(resolve(new[]{new RenderSession {Active=false,AppId=app,FormFactor=1}})==null,"inactive session ignored");
        Assert(resolve(new[]{new RenderSession {Active=true,AppId=app+"Other",FormFactor=1}})==null,"exact packaged application ID required");
        Assert(RenderSession.Resolve("AppleMusic.exe","legacy",now,new[]{headphones})==null,"executable name alone insufficient for output");
        Assert(CoreAudio.IsBluetooth("BTHENUM") && !CoreAudio.IsBluetooth("Arun's Bluetooth headphones")
            && !CoreAudio.IsBluetooth("SWD"),"Bluetooth requires recognized metadata");
        var opt=new ActivityOptions { Output=true,Mix=true,Source=true,Layout=LayoutChoice.Album };
        Assert(ActivityOptions.Decode(opt.Encode()).Encode()==opt.Encode(),"opt-in settings round trip");
        Assert(ActivityOptions.Decode("Compact|1XXX1").Encode()=="Classic|00000","corrupt settings fail closed");
        Assert(ActivityOptions.Decode("").Encode()=="Classic|00011","existing installations preserve classic with no device sharing");
        var info=new TrackInfo { CoverUrl="https://is1-ssl.mzstatic.com/image/thumb/test.jpg" };
        info.ApplyTrackLink(new Map {{"trackId",1234},{"trackViewUrl","https://music.apple.com/us/album/song/42?i=1234&tracking=discard"},
            {"audioVariants",new[]{"lossless","hi-res-lossless","dolby-atmos"}},{"bitRate",320},{"sourceQuality","Lossless"}});
        var outgoing=Activity.Build(song,info,true,opt,selected,now);
        Assert(((string)outgoing.Data["state"]).Contains("Headphones") && outgoing.Json.Contains("Windows mix 192 kHz"),
            "192 kHz Windows mix label is explicit");
        string lower=outgoing.Json.ToLowerInvariant();
        Assert(!lower.Contains("lossless") && !lower.Contains("hi-res") && !lower.Contains("atmos") && !lower.Contains("320 kbps")
            && !lower.Contains("alac"),"catalog Lossless and mix rate never promoted to playing source quality");
        Assert(outgoing.Json.Contains("Apple Music on Windows") && outgoing.Json.Contains("City"),"optional playback origin and album shown");
        Assert(!outgoing.Json.Contains(app) && !outgoing.Json.Contains("Other.Player") && !outgoing.Json.Contains("tracking="),
            "no app IDs, device labels or tracking query fields in activity");
        Assert(((List<Map>)outgoing.Data["buttons"]).Count==2 && info.Link.EndsWith("?i=1234"),"matched public track link and search button");
        Assert(((Map)outgoing.Data["assets"])["large_text"].Equals("City"),"real artwork hover field populated");
        var defaults=Activity.Build(song,null,false,new ActivityOptions(),selected,now);
        Assert(!defaults.Json.Contains("Windows") && !defaults.Json.Contains("Headphones") && !defaults.Json.Contains("kHz"),
            "default activity never shares route or mix");
        var privateView=Activity.Build(song,info,false,new ActivityOptions {Album=false,Progress=false},selected,now);
        Assert(!privateView.Json.Contains("City") && !privateView.Json.Contains("timestamps") && !privateView.Json.Contains("buttons"),
            "album text, progress and buttons can be hidden");
        var onlyMix=Activity.Build(song,null,false,new ActivityOptions {Mix=true},resolve(new[]{speakers}),now);
        Assert(!onlyMix.Json.Contains("Speakers") && onlyMix.Json.Contains("Windows mix 44.1 kHz"),"independent mix opt-in and invariant decimal");
        var compact=Activity.Build(song,null,false,new ActivityOptions{Output=true,Layout=LayoutChoice.Compact},selected,now);
        Assert(((string)compact.Data["details"]).Contains("Arun") && compact.Data["state"].Equals("Headphones"),"compact layout sends two supported text fields");
        Assert(Activity.Build(song,null,false,opt,null,now).OutputText=="","unobservable output omitted");
        selected.Captured=now.AddSeconds(-5);
        Assert(Activity.Build(song,null,false,opt,selected,now).OutputText=="","stale output expires even with live track");
        selected.Captured=now;
        song.SessionNumber++;
        Assert(Activity.Build(song,null,false,opt,selected,now).OutputText=="","same title on replaced session cannot inherit route");
        song.SessionNumber--;
        song.UniqueSession=false;
        Assert(Activity.Build(song,null,false,opt,selected,now).OutputText=="","ambiguous Windows music sessions suppress evidence");
        song.UniqueSession=true;
        var invalid=new TrackInfo();
        invalid.ApplyTrackLink(new Map{{"trackId",1234},{"trackViewUrl","https://music.apple.com/us/album/song/42?i=5678"}});
        Assert(!invalid.Matched,"different track in same album rejected");
        invalid.Link="https://music.apple.com/us/search?term=Test";
        Assert(((List<Map>)Activity.Build(song,invalid,true,opt,selected,now).Data["buttons"]).Count==1,
            "fallback search never labeled as a direct track");
        var longSong=Media.Create(new string('x',125)+"\ud83c\udfb5"+new string('y',100),
            new string('\u754c',150),new string('z',200),true,0,40,3,0);
        longSong.AppId=app;
        longSong.UniqueSession=true;
        var longRoute=RenderSession.Resolve(app,longSong.RouteKey,longSong.Sampled,new[]{headphones});
        foreach(LayoutChoice layout in Enum.GetValues(typeof(LayoutChoice)))
        {
            var view = Activity.Build(longSong,null,false,new ActivityOptions{Layout=layout,Output=true,Mix=true,Source=true},longRoute,longSong.Sampled);
            var utf8 = new UTF8Encoding(false,true);
            Assert(utf8.GetByteCount((string)view.Data["details"])<=128 && utf8.GetByteCount((string)view.Data["state"])<=128
                && view.Json.Contains("Windows mix 192 kHz") && !view.Json.Contains("\ufffd"),"Unicode-safe truncation and full labels in "+layout);
        }
        var monitorCalls=0;
        var monitor=new OutputMonitor((source,key,time,mix) => { monitorCalls++; return selected; });
        await monitor.Refresh(song,false,false,now);
        Assert(monitorCalls==0,"disabled scanner does no work");
        await monitor.Refresh(song,true,true,now);
        await monitor.Refresh(song,true,true,now.AddSeconds(1));
        Assert(monitor.Current==selected && monitorCalls==1,"single scan within refresh interval");
        await monitor.Refresh(null,true,true,now.AddSeconds(1));
        Assert(monitor.Current==null,"stop clears cached route");
        using(var signal=new ManualResetEventSlim(false))
        {
            var slow=new OutputMonitor((source,key,time,mix)=>{signal.Wait(3000);return selected;});
            var pending=slow.Refresh(song,true,true,now);
            slow.Reset();
            signal.Set();
            await pending;
            Assert(slow.Current==null,"late scan cannot revive private context");
        }
        var fake=new FakePipe();
        using (var discord=await Discord.OpenAsync("12345678901234567",CancellationToken.None,i=>Task.FromResult<Stream>(fake)))
        {
            var presence=new Presence();
            await presence.Update(discord,song,info,true,now,opt,selected);
            var json=new JavaScriptSerializer();
            Assert(json.Serialize(fake.Last)==outgoing.Json && presence.Acknowledged.Json==outgoing.Json,
                "preview equals deserialized SET_ACTIVITY activity and acknowledgment");
            Assert((int)fake.Last["type"]==2 && ((System.Collections.IList)fake.Last["buttons"]).Count==2 && fake.Last.ContainsKey("timestamps"),
                "listening wire type, two URLs and progress");
            Assert(!await presence.Update(discord,song,info,true,now.AddMilliseconds(500),opt,selected),"identical context deduplicated");
            var next=resolve(new[]{speakers});
            await presence.Update(discord,song,info,true,now.AddSeconds(1),opt,next);
            Assert(fake.Last==null,"headphones cleared while route switch throttled");
            song.Sampled=now.AddSeconds(4);
            await presence.Update(discord,song,info,true,song.Sampled,opt,next);
            Assert(((string)fake.Last["state"]).Contains("Speakers") && !json.Serialize(fake.Last).Contains("Headphones"),
                "replacement speakers delivered through IPC");
            song.Playing=false;
            await presence.Update(discord,song,info,true,song.Sampled,opt,next);
            Assert(fake.Last==null && presence.Acknowledged.Data==null,"pause clears enhanced payload");
        }
    }

    static async Task QualityTests()
    {
        const string app="AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
        var song=Media.Create("Night Drive","Arun","City",true,0,240,20,0);
        song.AppId=app;
        song.UniqueSession=true;
        var now=song.Sampled;
        Assert(Formats.AccessibleBadge("Audio Quality","Hi-Res Lossless")==FormatBadge.HiRes,"generic badge with explicit help");
        Assert(Formats.AccessibleBadge("Playing in Dolby Atmos","")==FormatBadge.Atmos,"explicit spatial playback");
        Assert(Formats.AccessibleBadge("Audio Quality: Lossless",null)==FormatBadge.Lossless,"prefixed badge");
        Assert(Formats.AccessibleBadge("Lossless","Available")==FormatBadge.Unknown,"availability conflict");
        Assert(Formats.AccessibleBadge("Lossless","Dolby Atmos")==FormatBadge.Unknown,"help conflict");
        Assert(Formats.AccessibleBadge("Settings","Lossless")==FormatBadge.Unknown,"arbitrary help excluded");
        Assert(Formats.AccessibleBadge("Audio Quality","24-bit 192 kHz")==FormatBadge.Unknown,"no tier inference");
        Assert(Formats.Unique(new[]{FormatBadge.Atmos})==FormatBadge.Atmos,"one matching bar");
        Assert(Formats.Unique(new[]{FormatBadge.Atmos,FormatBadge.Lossless})==FormatBadge.Unknown,"multiple matching bars");
        Assert(Formats.ArtistLine("Arun — City - Single",song),"single suffix restored for UI matching");
        Assert(Formats.ArtistLine("Arun · City - EP",song),"EP playback line");
        Assert(!Formats.ArtistLine("Arun — Other",song),"wrong album rejected");
        Assert(!Formats.ArtistLine("Arun feat. Other",song),"partial artist rejected");
        Assert(Formats.InBar(100,800,145,20,150,36),"split controls in playback row");
        Assert(!Formats.InBar(100,800,310,20,150,36),"catalog row outside transport excluded");
        Assert(!Formats.InBar(100,800,460,20,470,36),"library pause button excluded");
        Assert(Formats.InBar(-200,1600,-110,40,-100,72),"high DPI offset desktop");
        Assert(Formats.AccessibleBadge("Audio Quality","","Lossless")==FormatBadge.Lossless,"item status of playback badge");
        Assert(Formats.AccessibleBadge("Audio Quality","","24-bit/192 kHz")==FormatBadge.Unknown,"status numeric only");
        Assert(Formats.AccessibleBadge("Hi-Res Lossless (24-bit/192 kHz)",null)==FormatBadge.HiRes,"explicit detailed label");
        Assert(Formats.AccessibleBadge("Lossless","Lossless 24-bit / 48 kHz")==FormatBadge.Lossless,"help details agree");
        Assert(Formats.AccessibleBadge("Lossless","","Hi-Res Lossless")==FormatBadge.Unknown,"status disagreement");
        Assert(Formats.AccessibleBadge("Lossless available 24-bit/48 kHz",null)==FormatBadge.Unknown,"catalog detail rejected");
        Assert(Formats.AccessibleBadge("Lossless 24-bit/192 kHz",null)==FormatBadge.Lossless,"no automatic tier promotion");
        var one=new[]{"Lossless"};
        Assert(Formats.Parse("Hi\u2011Res Lossless")==FormatBadge.HiRes,"nonbreaking hyphen in Apple badge");
        foreach(FormatBadge format in new[]{FormatBadge.HighEfficiency,FormatBadge.HighQuality,FormatBadge.Lossless,FormatBadge.HiRes,FormatBadge.Atmos})
            Assert(Formats.Resolve(app,song,true,true,true,true,new[]{Formats.Name(format)})==format,"explicit playback label "+format);
        foreach(var unknown in new[]{"Lossless available","24-bit / 192 kHz","Audio Quality Settings","Dolby Atmos available","ALAC","Lossless audio on","AAC 256 kbps"})
            Assert(Formats.Parse(unknown)==FormatBadge.Unknown,"unverified text omitted "+unknown);
        Assert(Formats.Resolve(app,song,false,true,true,true,one)==FormatBadge.Unknown,"album quality tile excluded");
        Assert(Formats.Resolve(app,song,true,false,true,true,one)==FormatBadge.Unknown,"wrong song excluded");
        Assert(Formats.Resolve(app,song,true,true,false,true,one)==FormatBadge.Unknown,"wrong artist excluded");
        Assert(Formats.Resolve(app,song,true,true,true,false,one)==FormatBadge.Unknown,"no playback controls excluded");
        Assert(Formats.Resolve(app,song,true,true,true,true,new[]{"Lossless","Dolby Atmos"})==FormatBadge.Unknown,"ambiguous badges excluded");
        Assert(Formats.Resolve(app+"Other",song,true,true,true,true,one)==FormatBadge.Unknown,"different window app identity excluded");
        song.Title="Lossless";
        Assert(Formats.Resolve(app,song,true,true,true,true,one)==FormatBadge.Unknown,"song title cannot become a badge");
        song.Title="Night Drive";
        var choice=FormatBadge.HiRes;
        int calls=0;
        var monitor=new QualityMonitor(s=>{calls++;return choice;});
        await monitor.Refresh(song,now,false);
        Assert(calls==0 && monitor.Current==null,"accessibility reader opt-in");
        await monitor.Refresh(song,now,true);
        Assert(monitor.Current==null,"one scan cannot create a public label");
        song.Sampled=now.AddSeconds(2);
        await monitor.Refresh(song,song.Sampled,true);
        var auto=monitor.Current;
        Assert(auto!=null && auto.Label(song,song.Sampled)=="Hi-Res Lossless","two matching readings establish the badge");
        song.Sampled=now.AddSeconds(4);
        choice=FormatBadge.Lossless;
        await monitor.Refresh(song,song.Sampled,true);
        Assert(monitor.Current==null,"format switch immediately removes stale badge");
        song.Sampled=now.AddSeconds(6);
        await monitor.Refresh(song,song.Sampled,true);
        Assert(monitor.Current.Badge==FormatBadge.Lossless,"second reading accepts replacement");
        await monitor.Refresh(song,song.Sampled,false);
        Assert(monitor.Current==null,"disable badge reading clears automatic result");
        song.Sampled=now.AddSeconds(8);
        Assert(auto.Label(song,song.Sampled)=="","automatic badge expires without refresh");
        monitor.Observe(song,song.Sampled);
        Assert(monitor.Mark(song,song.Sampled,monitor.Generation,FormatBadge.HiRes),"current manual selection accepted");
        var manual=monitor.Current;
        Assert(manual.Label(song,song.Sampled)=="Hi-Res Lossless (manual)","manual label attribution");
        var options=new ActivityOptions {Source=true,Mix=true,Output=true};
        var route=new OutputSample {SongKey=song.RouteKey,Captured=song.Sampled,Kind=OutputKind.Headphones,Bluetooth=true,MixRate=192000};
        foreach(LayoutChoice layout in Enum.GetValues(typeof(LayoutChoice)))
        {
            options.Layout=layout;
            var activity=Activity.Build(song,null,false,options,route,song.Sampled,manual);
            string state=(string)activity.Data["state"];
            Assert(state.Contains("Hi-Res Lossless (manual)") && state.Contains("Windows mix 192 kHz") && Encoding.UTF8.GetByteCount(state)<=128,
                "manual label and mix distinct and bounded in "+layout);
        }
        Assert(!Activity.Build(song,null,false,options,route,song.Sampled).Json.Contains("Lossless"),"quality opt-out leaves mix alone");
        int token=monitor.Generation;
        song.Title="New track";
        Assert(manual.Label(song,song.Sampled)=="" && !monitor.Mark(song,song.Sampled,token,FormatBadge.Atmos),
            "dialog cannot mark replacement track");
        monitor.Mark(song,song.Sampled,monitor.Generation,FormatBadge.Atmos);
        song.Playing=false;
        monitor.Observe(song,song.Sampled);
        Assert(monitor.Current==null,"pause forgets manual label");
        song.Playing=true;
        monitor.Observe(song,song.Sampled);
        monitor.Mark(song,song.Sampled,monitor.Generation,FormatBadge.Atmos);
        song.Position=0;
        monitor.Observe(song,song.Sampled);
        Assert(monitor.Current==null,"replay or rewind forgets manual label");
        monitor.Mark(song,song.Sampled,monitor.Generation,FormatBadge.Lossless);
        song.SessionNumber++;
        monitor.Observe(song,song.Sampled);
        Assert(monitor.Current==null,"same track different session forgets manual label");
        using(var signal=new ManualResetEventSlim(false))
        {
            var slow=new QualityMonitor(s=>{signal.Wait(2000);return FormatBadge.HiRes;});
            var reading=slow.Refresh(song,song.Sampled,true);
            slow.Clear();
            signal.Set();
            await reading;
            Assert(slow.Current==null,"late accessibility response discarded after stop");
        }
        var fake=new FakePipe();
        using(var client=await Discord.OpenAsync("12345678901234567",CancellationToken.None,i=>Task.FromResult<Stream>(fake)))
        {
            var presence=new Presence();
            var live=new QualitySample(Formats.Track(song,song.Sampled),song.Sampled,FormatBadge.Lossless,false);
            await presence.Update(client,song,null,false,song.Sampled,options,null,live);
            Assert(((string)fake.Last["state"]).Contains("Lossless") && !((string)fake.Last["state"]).Contains("manual")
                && presence.Acknowledged.Json==new JavaScriptSerializer().Serialize(fake.Last),"live badge reaches Discord wire and exact preview");
            await presence.Update(client,song,null,false,song.Sampled.AddMilliseconds(100),options,null,null);
            Assert(fake.Last==null,"quality removal clears stale public activity while throttled");
            song.Sampled=now.AddSeconds(12);
            var marked=new QualitySample(Formats.Track(song,song.Sampled),song.Sampled,FormatBadge.Atmos,true);
            await presence.Update(client,song,null,false,song.Sampled,options,null,marked);
            Assert(((string)fake.Last["state"]).Contains("Dolby Atmos (manual)"),"manual format stays attributed in SET_ACTIVITY");
        }
    }

    static void UpdateTests()
    {
        string tag;
        var valid = Release("v3.2.0-beta.5",true);
        var stable = Release("v3.2.0",false);
        var js = new JavaScriptSerializer();
        var json = js.Serialize(new[]{valid});
        Func<string,Updates.Asset> parse = data => Updates.Pick(Updates.Decode(Encoding.UTF8.GetBytes(data)),true,out tag);
        Assert(parse(json) != null,"release list round trip");
        Assert(parse(json.Replace("\"draft\":false","\"draft\":\"false\""))==null,"string draft flag rejected");
        Assert(parse(json.Replace("\"prerelease\":true","\"prerelease\":1"))==null,"numeric prerelease flag rejected");
        Assert(parse(json.Replace("\"size\":4096","\"size\":\"4096\""))==null,"string byte count rejected");
        Assert(parse(json.Replace("\"size\":4096","\"size\":33554433"))==null,"oversize asset rejected");
        Assert(parse(json.Replace("uploaded","starter"))==null,"unfinished asset rejected");
        Assert(parse(json.Replace("sha256:","sha1:"))==null,"wrong digest algorithm rejected");
        Assert(parse(json.Replace("github.com/","github.com.example.org/"))==null,"lookalike download rejected");
        Assert(parse(json.Replace("/download/","/download/../"))==null,"path traversal rejected");
        Assert(parse(json.Replace("/download/v3.2.0-beta.5/","/download/v3.2.0-beta.2/"))==null,"tag and download mismatch rejected");
        Assert(parse(json.Replace("AppleMusicDiscord-Setup.exe","AppleMusicDiscord-Setup.apk"))==null,"foreign platform rejected");
        Assert(Updates.Pick(new[]{Release(Updates.Current,true)},true,out tag)==null,"same build skipped");
        Assert(Updates.Pick(new[]{valid},false,out tag)==null,"beta opt-out suppresses newer beta");
        Assert(Updates.Pick(new[]{Release("v3.1.1-beta.2",true)},true,out tag)==null,"older beta cannot roll back");
        Assert(Updates.Pick(new[]{valid,stable},true,out tag)==stable.assets[0],"same-version stable outranks newer beta");
        Assert(Updates.Pick(new[]{Release("v3.3.0-beta.9",false)},false,out tag)==null,"beta tag labeled stable rejected");
        Assert(Updates.Pick(new[]{Release("v3.3.0",true)},true,out tag)==null,"stable tag labeled beta rejected");
        foreach(var bad in new[]{"3.3.0","v03.3.0","v3.3.0-beta.0","v3.3.0-beta.02","v3.3.0\n","v3.3.0../foo","v99999.0.0"})
            Assert(Updates.Parse(bad)==null,"invalid version rejected: "+bad.Trim());
        Reject(()=>parse("{}"),"wrong release root rejected");
        Reject(()=>Updates.Pick(new[]{valid,valid},true,out tag),"ambiguous duplicate release rejected");
        valid.assets = new[]{valid.assets[0],valid.assets[0]};
        Reject(()=>Updates.Pick(new[]{valid},true,out tag),"ambiguous duplicate setup rejected");

        string cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/1";
        Assert(Updates.Redirect(302,cdn+"?name=setup").Host=="release-assets.githubusercontent.com","GitHub CDN with query allowed");
        foreach (var bad in new[]{null,"","/relative","http://objects.githubusercontent.com/file",
            "https://user@objects.githubusercontent.com/file","https://objects.githubusercontent.com:1234/file",
            "https://objects.githubusercontent.com.bad.example/file",cdn+"#frag",cdn+"\\path"})
            Reject(()=>Updates.Redirect(302,bad),"invalid redirect rejected: "+bad);
        Reject(()=>Updates.Redirect(304,cdn),"non-redirect status rejected");
        Reject(()=>Updates.Verify(new MemoryStream(new byte[4095]),stable.assets[0]),"truncated download rejected");
        Reject(()=>Updates.Verify(new MemoryStream(new byte[4097]),stable.assets[0]),"appended bytes rejected");
        Reject(()=>Updates.VerifyIdentity("dist/AppleMusicDiscord.exe",Updates.Current),"player rejected as installer");
        Reject(()=>Updates.VerifyIdentity("dist/AppleMusicDiscord-Setup.exe","v3.2.0-beta.5"),"other beta product version rejected");
    }

    static void FileTests()
    {
        string dir = Path.GetFullPath(Path.Combine("dist",Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir,"test.bin");
        try
        {
            try { Paths.Check("relative-file"); throw new Exception(); }
            catch (IOException) { Assert(true,"relative path rejected"); }
            try { Paths.Check(Path.Combine(dir,"..","file")); throw new Exception(); }
            catch (IOException) { Assert(true,"uncanonical path rejected"); }
            Paths.ReplaceFile(file, stream => stream.WriteByte(9));
            try
            {
                Paths.ReplaceFile(file, stream => { stream.WriteByte(3); throw new IOException("interrupted"); });
                throw new Exception();
            }
            catch (IOException)
            {
                Assert(File.ReadAllBytes(file)[0]==9 && Directory.GetFiles(dir).Length==1,
                    "interrupted write preserves original and removes partial stage");
            }
            Paths.ReplaceFile(file, stream => stream.WriteByte(5));
            Assert(File.ReadAllBytes(file)[0]==5 && Directory.GetFiles(dir).Length==1,"atomic replacement completed");
            try
            {
                Paths.ReplacePair(file,s=>s.WriteByte(42),Path.Combine(dir,"second.bin"),s=>{throw new IOException("interrupted");});
                throw new Exception();
            }
            catch (IOException)
            {
                Assert(File.ReadAllBytes(file)[0]==5 && Directory.GetFiles(dir).Length==1,
                    "uninstaller write failure restores previous player");
            }
            var bytes=File.ReadAllBytes("dist/AppleMusicDiscord-Setup.exe");
            int offset=BitConverter.ToInt32(bytes,0x3c);
            bytes[offset+4]=0x64;
            bytes[offset+5]=0x86;
            File.WriteAllBytes(file,bytes);
            Reject(()=>Updates.VerifyIdentity(file,Updates.Current),"wrong machine rejected before launch");
        }
        finally { File.Delete(file); Directory.Delete(dir); }
    }

    static void Main(string[] args)
    {
        string id="AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
        var other=new Session {SourceAppUserModelId="Browser.AppleMusic.fake",PlaybackStatus="Playing"};
        var paused=new Session {SourceAppUserModelId=id,PlaybackStatus="Paused"};
        var playing=new Session {SourceAppUserModelId=id,PlaybackStatus="Playing"};
        Assert(Media.Select(new[]{other,paused,playing})==playing,"playing Apple session wins");
        playing.PlaybackStatus="Stopped";
        Assert(Media.Select(new[]{other,playing,paused})==paused,"paused controls retained");
        Assert(Media.Select(new[]{other,playing})==null,"stop and unrelated player ignored");
        var s=Media.Create(" Track ","Artist \u2014 Other","Album - EP",true,10,110.25,20,2.5);
        Assert(s.Title=="Track" && s.Artist=="Artist" && s.Album=="Album","metadata precedence");
        Assert(s.Position==12.5 && s.Duration==100.25,"timeline offset and fractional age");
        Assert(s.Eligible(s.Sampled) && !s.Eligible(s.Sampled.AddSeconds(3)),"stale sample expires");
        Assert(!Media.Create("A",null,null,false,0,10,3,1).Eligible(DateTime.UtcNow),"pause clears");
        Assert(Media.Create(" ",null,null,true,0,0,0,0)==null,"blank title");
        Assert(Media.Create("Next",null,null,true,0,0,0,0).Id!=s.Id,"track change");
        Assert(Media.Create("Next",null,null,true,0,10,20,-3).Position==10,"clamped timeline");

        SessionRaces(id);
        TransportTests().GetAwaiter().GetResult();
        var pipe=new FakePipe();
        using(var discord=new Discord(pipe))
        {
            discord.ConnectAsync("12345678901234567",CancellationToken.None).GetAwaiter().GetResult();
            discord.SetActivityAsync(Activity.Build(s,null,false,new ActivityOptions(),null,s.Sampled)).GetAwaiter().GetResult();
            Assert(pipe.Pong && !pipe.Last.ContainsKey("buttons"),"fragmented reads, ping, unmatched nonce and hidden buttons");
            var time=(Map)pipe.Last["timestamps"];
            Assert(Convert.ToInt64(time["end"])-Convert.ToInt64(time["start"])==100250,"millisecond timestamps");
            discord.SetActivityAsync(Activity.Build(null,null,false,new ActivityOptions(),null,s.Sampled)).GetAwaiter().GetResult();
            Assert(pipe.Last==null,"SET_ACTIVITY null");
            pipe.Reject=true;
            try { discord.SetActivityAsync(Activity.Build(s,null,true,new ActivityOptions(),null,s.Sampled)).GetAwaiter().GetResult(); throw new Exception(); }
            catch(IOException) { Assert(true,"structured Discord error"); }
        }

        ActivityTests().GetAwaiter().GetResult();
        QualityTests().GetAwaiter().GetResult();
        UpdateTests();
        FileTests();
        var stable=Release("v3.2.0",false);
        var beta=Release("v3.3.0-beta.10",true);
        var list=new[]{beta,stable,Release("v3.3.0-beta.2",true)};
        string tag;
        Assert(Updates.Pick(list,false,out tag)==stable.assets[0],"stable default and beta graduation");
        Assert(Updates.Pick(list,true,out tag)==beta.assets[0],"numeric beta ordering");
        Assert(Updates.Pick(new[]{Release("v3.1.0",false)},true,out tag)==null,"no downgrade");
        beta.draft=true;
        Assert(Updates.Pick(new[]{beta},true,out tag)==null,"draft rejected");
        beta.draft=false;
        beta.assets[0].digest=null;
        Assert(Updates.Pick(new[]{beta},true,out tag)==null,"missing digest rejected");
        stable.assets[0].browser_download_url="https://example.org/file.exe";
        Assert(Updates.Pick(new[]{stable},false,out tag)==null,"foreign asset rejected");

        foreach (var name in new[]{"AppleMusicDiscord.exe","AppleMusicDiscord-Setup.exe"})
        {
            string path=Path.Combine("dist",name);
            var v=FileVersionInfo.GetVersionInfo(path);
            Console.WriteLine(v.FileDescription+" "+v.FileVersion);
            Assert(v.ProductVersion==Updates.Current.Substring(1) && v.FileVersion=="3.2.0.0" && v.FileDescription==(name.Contains("Setup")?"Apple Music for Discord Setup":"Apple Music for Discord"),name+" identity");
        }
        Updates.VerifyIdentity("dist/AppleMusicDiscord-Setup.exe", Updates.Current);
        Assert(true, "review setup exact beta product identity");
        try { Updates.VerifyIdentity("dist/AppleMusicDiscord-Setup.exe", "v3.2.0"); throw new Exception(); }
        catch (InvalidDataException) { Assert(true,"beta cannot masquerade as stable"); }
        if(args.Length==3)
        {
            var releases=Updates.Decode(File.ReadAllBytes(args[2]));
            Assert(Updates.Pick(releases,false,out tag)==null && Updates.Pick(releases,true,out tag)==null,
                "captured stable and beta feeds have no newer release");
        }
        if(args.Length>=2)
        {
            var decoded=Updates.Decode(Encoding.UTF8.GetBytes("[" + File.ReadAllText(args[0]) + "]"));
            Assert(decoded.Length==1 && decoded[0].tag_name=="v3.1.0" && Updates.Pick(decoded,false,out tag)==null,
                "real v3.1.0 metadata excluded from upgrades");
            var a=Array.Find(decoded[0].assets,asset=>asset.name=="AppleMusicDiscord-Setup.exe");
            Updates.VerifyIdentity(args[1],"v3.1.0");
            Assert(true,"official stable setup identity");
            byte[] bytes=File.ReadAllBytes(args[1]);
            Updates.Verify(new MemoryStream(bytes),a);
            Assert(a.digest=="sha256:4467a277df490985f062b98ab561c9c39e773e5bcbaf3b7e0ea8f3b80d5384a4","official v3.1.0 digest pinned for regression");
            Assert(true,"published setup matches GitHub metadata");
            bytes[0]^=1;
            try { Updates.Verify(new MemoryStream(bytes),a); throw new Exception(); }
            catch(InvalidDataException) { Assert(true,"one-byte change rejected"); }
        }
        Console.WriteLine(count+" passed");
    }
}
