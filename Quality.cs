using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace AppleMusicDiscord
{
    internal enum FormatBadge { Unknown, HighEfficiency, HighQuality, Lossless, HiRes, Atmos }

    internal static class Formats
    {
        internal static readonly string[] Names = { "Unknown", "High Efficiency", "High Quality",
            "Lossless", "Hi-Res Lossless", "Dolby Atmos" };

        internal static string Name(FormatBadge value)
        {
            return (int)value > 0 && (int)value < Names.Length ? Names[(int)value] : "";
        }

        internal static FormatBadge Parse(string text)
        {
            string value = (text ?? "").Trim().Replace('\u2011','-').Replace('\u2010','-').Replace('\u00a0',' ');
            for (int i=1;i<Names.Length;i++)
                if (String.Equals(value, Names[i], StringComparison.OrdinalIgnoreCase)) return (FormatBadge)i;
            return FormatBadge.Unknown;
        }

        static FormatBadge Detailed(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length>120) return FormatBadge.Unknown;
            // A numeric format alone is never evidence for a quality tier.
            var label=System.Text.RegularExpressions.Regex.Replace(text.Trim(),
                @"(?:,?\s+|\s*\()(?:16|24)[- ]bit\s*/\s*(?:44[.,]1|48|88[.,]2|96|176[.,]4|192)\s*kHz\)?$","",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            return Parse(label);
        }

        internal static FormatBadge AccessibleBadge(string name,string help,string status=null)
        {
            string value=(name??"").Trim();
            bool generic=String.Equals(value,"Audio Quality",StringComparison.OrdinalIgnoreCase);
            if (generic) value=(String.IsNullOrWhiteSpace(help) ? status??"" : help).Trim();
            foreach(string prefix in new[]{"Audio Quality: ","Now playing in ","Playing in "})
                if (value.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                { value=value.Substring(prefix.Length); break; }
            var badge=Detailed(value);
            if (!generic && !String.IsNullOrWhiteSpace(help) && Detailed(help)!=badge)
                return FormatBadge.Unknown;
            if (!String.IsNullOrWhiteSpace(status) && Detailed(status)!=badge) return FormatBadge.Unknown;
            return badge;
        }

        internal static bool Same(string a,string b)
        {
            return !String.IsNullOrWhiteSpace(a) && String.Equals(a.Trim().Replace(' ',' '),b,StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ArtistLine(string name, Song song)
        {
            if (Same(name,song.Artist)) return true;
            if (String.IsNullOrWhiteSpace(song.Album)) return false;
            foreach (string sep in new[]{" — "," – "," · "})
                foreach(string suffix in new[]{""," - Single"," - EP"})
                    if (Same(name,song.Artist+sep+song.Album+suffix)) return true;
            return false;
        }

        internal static bool InBar(double top,double height,double y,double h,double center,double unit)
        {
            return unit>0 && unit<=height/6 && center>=top && center<=top+height*0.25 &&
                h>0 && h<=unit*2 && Math.Abs(y+h/2-center)<=unit*0.95 && y>=top && y+h<=top+height*0.32;
        }

        internal static FormatBadge Unique(IList<FormatBadge> matches)
        {
            return matches.Count==1 ? matches[0] : FormatBadge.Unknown;
        }

        internal static string Track(Song song, DateTime now)
        {
            if (song == null || !song.Eligible(now) || !song.UniqueSession || !Media.Apple(song.AppId)) return null;
            return song.SessionNumber + "\n" + song.AppId + "\n" + song.Id + "\n" +
                song.Duration.ToString("R", CultureInfo.InvariantCulture);
        }

        // A catalog tile, a preference, and a song titled "Lossless" are not playback badges.
        internal static FormatBadge Resolve(string appId, Song song, bool visiblePlaybackGroup,
            bool titleMatches, bool artistMatches, bool hasPause, IList<string> badges)
        {
            if (song == null || !song.Playing || !song.UniqueSession || !Media.PackagedApple(appId)
                || !String.Equals(appId,song.AppId,StringComparison.OrdinalIgnoreCase)
                || !visiblePlaybackGroup || !titleMatches || !artistMatches || !hasPause
                || String.IsNullOrWhiteSpace(song.Artist) || badges == null || badges.Count != 1)
                return FormatBadge.Unknown;
            var value = Parse(badges[0]);
            if (Parse(song.Title) == value || Parse(song.Artist) == value || Parse(song.Album) == value)
                return FormatBadge.Unknown;
            return value;
        }
    }

    internal sealed class QualitySample
    {
        internal readonly string Track;
        internal readonly DateTime Seen;
        internal readonly FormatBadge Badge;
        internal readonly bool Manual;
        internal QualitySample(string track, DateTime seen, FormatBadge badge, bool manual)
        {
            Track=track; Seen=seen; Badge=badge; Manual=manual;
        }
        internal string Label(Song song,DateTime now)
        {
            if (Track == null || Track != Formats.Track(song,now) || now < Seen ||
                (!Manual && (now-Seen).TotalSeconds >= 6)) return "";
            string name=Formats.Name(Badge);
            return name == "" ? "" : name + (Manual ? " (manual)" : "");
        }
    }

    internal sealed class QualityMonitor
    {
        readonly Func<Song,FormatBadge> reader;
        internal QualityMonitor(Func<Song,FormatBadge> read = null) { reader=read; }
        internal string Reason { get; private set; }
        string track;
        int generation;
        DateTime lastRead, lastSample;
        double previousPosition;
        FormatBadge candidate;
        bool pending;
        internal QualitySample Current { get; private set; }
        internal int Generation { get { return generation; } }

        internal void Clear()
        {
            generation++;
            Current=null;
            Reason=null;
            track=null;
            candidate=FormatBadge.Unknown;
            lastSample=lastRead=DateTime.MinValue;
            previousPosition=0;
        }

        internal void Observe(Song song,DateTime now)
        {
            string key=Formats.Track(song,now);
            if (key==null) { if (track!=null) Clear(); return; }
            if (track!=key || song.Sampled < lastSample || (song.Sampled-lastSample).TotalSeconds>=3
                || song.Position+1 < previousPosition)
            {
                Clear();
                track=key;
            }
            lastSample=song.Sampled;
            previousPosition=song.Position;
            if (Current!=null && Current.Label(song,now)=="") { Current=null; candidate=FormatBadge.Unknown; }
        }

        internal bool Mark(Song song, DateTime now, int expectedGeneration, FormatBadge choice)
        {
            Observe(song,now);
            if (track==null || generation!=expectedGeneration || Formats.Name(choice)=="") return false;
            generation++;
            candidate=FormatBadge.Unknown;
            Current=new QualitySample(track,now,choice,true);
            return true;
        }

        internal async Task Refresh(Song song, DateTime now, bool enabled)
        {
            Observe(song,now);
            if (Current!=null && Current.Manual) return;
            if (!enabled)
            {
                if (Current!=null || pending || candidate!=FormatBadge.Unknown) Clear();
                return;
            }
            if (track==null || pending || !Media.PackagedApple(song.AppId)
                || (now>=lastRead && (now-lastRead).TotalSeconds<2)) return;
            int owner=generation;
            pending=true;
            if ((now-lastRead).TotalSeconds>=6 || now<lastRead) candidate=FormatBadge.Unknown;
            lastRead=now;
            FormatBadge next=FormatBadge.Unknown;
            var elapsed=Stopwatch.StartNew();
            string reason="Accessibility unavailable";
            try { next=await Task.Run(()=>reader==null ? AppleBadge.Read(song,out reason) : reader(song)); }
            catch (Exception) { } // inaccessible or changing windows give no evidence
            finally { pending=false; }
            if (owner!=generation) return;
            if (elapsed.Elapsed.TotalSeconds>=2 || Formats.Name(next)=="") next=FormatBadge.Unknown;
            // Require consecutive agreement. Drop the old label at the first disagreement.
            Current = next!=FormatBadge.Unknown && next==candidate ? new QualitySample(track,now,next,false) : null;
            Reason=elapsed.Elapsed.TotalSeconds>=2 ? "Apple Music responded too slowly" :
                next==FormatBadge.Unknown ? reason : Current==null ? "Confirming playback badge" : "Playback badge confirmed";
            candidate=next;
        }
    }

    // Optional Windows accessibility read. No invocation, simulated input, screenshot,
    // clipboard, settings inspection, audio capture or other application window walks.
    internal static class AppleBadge
    {
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);

        internal static FormatBadge Read(Song song,out string reason)
        {
            reason="Show one Apple Music window";
            if (!Media.PackagedApple(song.AppId) || String.IsNullOrWhiteSpace(song.Artist)) return FormatBadge.Unknown;
            var processes=Process.GetProcessesByName("AppleMusic");
            try
            {
                IntPtr window=IntPtr.Zero;
                uint pid=0;
                foreach (var process in processes)
                {
                    string owner=CoreAudio.Owner((uint)process.Id);
                    if (!String.Equals(owner,song.AppId,StringComparison.OrdinalIgnoreCase)) continue;
                    var handle=process.MainWindowHandle;
                    if (handle==IntPtr.Zero || !IsWindowVisible(handle) || IsIconic(handle)) continue;
                    uint actual;
                    if (window!=IntPtr.Zero || GetWindowThreadProcessId(handle,out actual)==0 || actual!=process.Id)
                        return FormatBadge.Unknown;
                    window=handle;
                    pid=actual;
                }
                if (window==IntPtr.Zero) return FormatBadge.Unknown;
                return ReadWindow(window,(int)pid,song,out reason);
            }
            finally { foreach(var process in processes) process.Dispose(); }
        }

        static bool Visible(AutomationElement element,int pid)
        {
            return element.Current.ProcessId==pid && !element.Current.IsOffscreen &&
                !element.Current.BoundingRectangle.IsEmpty && element.Current.BoundingRectangle.Height>0;
        }

        static Condition Named(string text)
        {
            return new PropertyCondition(AutomationElement.NameProperty,text,PropertyConditionFlags.IgnoreCase);
        }

        static FormatBadge ReadWindow(IntPtr handle,int pid,Song song,out string reason)
        {
            reason="Playback controls unavailable";
            var root=AutomationElement.FromHandle(handle);
            if (root==null || !Visible(root,pid)) return FormatBadge.Unknown;
            var buttons=root.FindAll(TreeScope.Descendants,new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button),
                new OrCondition(Named("Pause"),Named("Pause playback"),Named("Pause (Space)"),Named("Pause song"))));
            var matches=new List<FormatBadge>();
            foreach(AutomationElement button in buttons)
            {
                if (!Visible(button,pid)) continue;
                reason="No matching playback bar";
                Inspect(button,root,pid,song,matches,ref reason);
                if (matches.Count>1) break;
            }
            if (matches.Count==0) return FormatBadge.Unknown;
            reason="Conflicting playback evidence";
            if (!Visible(root,pid) || IsIconic(handle) || !IsWindowVisible(handle) ||
                !Formats.Same(CoreAudio.Owner((uint)pid),song.AppId)) return FormatBadge.Unknown;
            return Formats.Unique(matches);
        }

        static void Inspect(AutomationElement anchor,AutomationElement root,int pid,Song song,List<FormatBadge> results,ref string reason)
        {
            var bar=anchor.Current.BoundingRectangle;
            var window=root.Current.BoundingRectangle;
            var types=new List<Condition>();
            foreach(var t in new[]{ControlType.Button,ControlType.Image,ControlType.Text,ControlType.Hyperlink,ControlType.Custom})
                types.Add(new PropertyCondition(AutomationElement.ControlTypeProperty,t));
            var filter=new OrCondition(types.ToArray());
            var group=anchor;
            for(int depth=0;depth<9;depth++)
            {
                group=TreeWalker.ControlViewWalker.GetParent(group);
                if (group==null || group.Current.ProcessId!=pid) return;
                bool flat=group.Equals(root);
                if (!flat && (!Visible(group,pid) || group.Current.BoundingRectangle.Height>Math.Min(window.Height*0.42,Math.Max(160,bar.Height*5)))) continue;
                if (flat)
                {
                    // Split WinUI control groups. Request only named candidates, never all library rows.
                    var names=new List<Condition>();
                    foreach(string n in new[]{song.Title,song.Artist,"Next","Previous","Next song","Previous song",
                        "Next track","Previous track","Audio Quality","Hi‑Res Lossless"})
                        names.Add(Named(n));
                    foreach(string sep in new[]{" — "," – "," · "})
                        foreach(string suffix in new[]{""," - Single"," - EP"})
                            names.Add(Named(song.Artist+sep+song.Album+suffix));
                    for(int i=1;i<Formats.Names.Length;i++)
                        foreach(string prefix in new[]{"","Audio Quality: ","Playing in ","Now playing in "})
                            names.Add(Named(prefix+Formats.Names[i]));
                    filter=new OrCondition(names.ToArray());
                }
                bool title=false,artist=false,next=false,prev=false;
                var badges=new List<string>();
                foreach(AutomationElement element in group.FindAll(TreeScope.Descendants,filter))
                {
                    if (!Visible(element,pid)) continue;
                    var r=element.Current.BoundingRectangle;
                    if (flat && !Formats.InBar(window.Top,window.Height,r.Top,r.Height,bar.Top+bar.Height/2,bar.Height)) continue;
                    string name=element.Current.Name;
                    var type=element.Current.ControlType;
                    if (type==ControlType.Button)
                    {
                        next |= Formats.Same(name,"Next") || Formats.Same(name,"Next song") || Formats.Same(name,"Next track");
                        prev |= Formats.Same(name,"Previous") || Formats.Same(name,"Previous song") || Formats.Same(name,"Previous track");
                    }
                    if (type==ControlType.Button || type==ControlType.Text || type==ControlType.Hyperlink || type==ControlType.Custom)
                    {
                        title |= Formats.Same(name,song.Title);
                        artist |= Formats.ArtistLine(name,song);
                    }
                    if (type!=ControlType.Button && type!=ControlType.Image && type!=ControlType.Text && type!=ControlType.Custom) continue;
                    if (Formats.Same(name,song.Title) || Formats.Same(name,song.Artist) || Formats.Same(name,song.Album)) continue;
                    if (Formats.AccessibleBadge(name,null)==FormatBadge.Unknown && !Formats.Same(name,"Audio Quality")) continue;
                    var badge=Formats.AccessibleBadge(name,element.Current.HelpText,element.Current.ItemStatus);
                    badges.Add(Formats.Name(badge));
                }
                if (title && artist && (flat ? next && prev : next || prev))
                {
                    reason="No readable playback badge";
                    if (badges.Count>0)
                    {
                        results.Add(Formats.Resolve(CoreAudio.Owner((uint)pid),song,true,title,artist,true,badges));
                        return;
                    }
                }
                if (flat) return;
            }
        }
    }
}
