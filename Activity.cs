using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string,object>;

namespace AppleMusicDiscord
{
    internal enum LayoutChoice { Classic, Album, Compact }

    internal sealed class ActivityOptions
    {
        public LayoutChoice Layout;
        public bool Source, Output, Mix;
        public bool Album = true, Progress = true;

        public string Encode()
        {
            return Layout + "|" + (Source?"1":"0") + (Output?"1":"0") + (Mix?"1":"0")
                + (Album?"1":"0") + (Progress?"1":"0");
        }

        public static ActivityOptions Decode(string value)
        {
            if (String.IsNullOrEmpty(value)) return new ActivityOptions();
            var fields = value.Split('|');
            LayoutChoice layout;
            if (fields.Length != 2 || fields[1].Length != 5 || !Enum.TryParse(fields[0],out layout)
                || layout.ToString() != fields[0] || !Enum.IsDefined(typeof(LayoutChoice),layout)
                || fields[1].Trim('0','1').Length != 0)
                return new ActivityOptions { Album=false, Progress=false };
            string bits = fields[1];
            return new ActivityOptions { Layout=layout, Source=bits[0]=='1', Output=bits[1]=='1',
                Mix=bits[2]=='1', Album=bits[3]=='1', Progress=bits[4]=='1' };
        }
    }

    // A single activity object feeds the wire, the draft and the acknowledgment view.
    // There is deliberately no input for catalog quality, device labels or local paths.
    internal sealed class Activity
    {
        public Map Data;
        public string SongId, Fingerprint, OutputText, QualityText;
        public long Start;
        public string Json { get { return new JavaScriptSerializer().Serialize(Data); } }

        internal static string Fit(string value, int limit = 128)
        {
            if (String.IsNullOrWhiteSpace(value)) value = "Unknown";
            var text = new StringBuilder();
            foreach (char c in value)
                text.Append(Char.IsControl(c) ? ' ' : c);
            value = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text.ToString())).Trim();
            if (value.Length == 0) value = "Unknown";
            if (Encoding.UTF8.GetByteCount(value) <= limit) return value.PadRight(2);
            var iterator = StringInfo.GetTextElementEnumerator(value);
            text.Clear();
            int used = 3;
            while (iterator.MoveNext())
            {
                var item = iterator.GetTextElement();
                used += Encoding.UTF8.GetByteCount(item);
                if (used > limit) break;
                text.Append(item);
            }
            return (text.ToString().TrimEnd() + "\u2026").PadRight(2);
        }

        static bool AppleUrl(string value, bool image)
        {
            Uri uri;
            if (String.IsNullOrEmpty(value) || value.Length > 512 || value.Contains("\\") ||
                !Uri.TryCreate(value,UriKind.Absolute,out uri) || uri.Scheme != "https" ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return false;
            return image ? uri.Host.EndsWith(".mzstatic.com",StringComparison.OrdinalIgnoreCase)
                : (uri.Host == "music.apple.com" || uri.Host == "itunes.apple.com") &&
                (uri.AbsolutePath.Contains("/song/") || uri.AbsolutePath.Contains("/album/"));
        }

        static string Context(Song song, ActivityOptions options, OutputSample route, DateTime now)
        {
            if (route == null || !route.Fresh(song,now)) return "";
            var fields = new List<string>();
            if (options.Output)
            {
                string kind = route.Kind == OutputKind.Headphones ? "Headphones" :
                    route.Kind == OutputKind.Speakers ? "Speakers" :
                    route.Kind == OutputKind.Headset ? "Headset" : "";
                if (route.Bluetooth) kind = ("Bluetooth " + kind).Trim();
                if (kind != "") fields.Add(kind);
            }
            if (options.Mix && route.MixRate >= 8000 && route.MixRate <= 768000)
                fields.Add("Windows mix " + (route.MixRate / 1000.0).ToString("0.###",CultureInfo.InvariantCulture) + " kHz");
            return String.Join(" \u00b7 ",fields);
        }

        internal static Activity Build(Song song, TrackInfo info, bool buttons, ActivityOptions options,
            OutputSample route, DateTime now, QualitySample quality = null)
        {
            if (song == null || !song.Eligible(now)) return new Activity { Fingerprint="", OutputText="", QualityText="" };
            var output = Context(song,options,route,now);
            string source = options.Source && Media.Apple(song.AppId) ? "Apple Music on Windows" : "";
            string context = source + (source.Length > 0 && output.Length > 0 ? " \u00b7 " : "") + output;
            string badge = quality == null ? "" : quality.Label(song,now);
            if (badge.Length != 0)
            {
                string combined = badge + (context.Length == 0 ? "" : " \u00b7 " + context);
                // Reserve usable space for music metadata. Never split a quality label.
                if (Encoding.UTF8.GetByteCount(combined) > 94)
                    combined = badge + (output.Length == 0 ? "" : " \u00b7 " + output);
                context = combined;
            }
            string detail = Fit(song.Title);
            string state = Fit(song.Artist);
            if (options.Layout == LayoutChoice.Compact && context.Length > 0)
            {
                detail = Fit(song.Title,76).TrimEnd() + " \u2014 " + Fit(song.Artist,47).TrimEnd();
                state = context;
            }
            else
            {
                string suffix = context.Length == 0 ? "" : " \u00b7 " + context;
                int space = 128 - Encoding.UTF8.GetByteCount(suffix);
                if (options.Layout == LayoutChoice.Album && options.Album && !String.IsNullOrWhiteSpace(song.Album))
                {
                    int artist = (space - 5) / 2;
                    state = Fit(song.Artist,artist).TrimEnd() + " \u2014 " + Fit(song.Album,space-artist-5).TrimEnd();
                }
                else state = Fit(song.Artist,space);
                state = state.TrimEnd() + suffix;
            }
            var data = new Map { {"type",2}, {"details",Fit(detail)}, {"state",Fit(state)} };
            if (info != null && AppleUrl(info.CoverUrl,true))
            {
                var assets = new Map { {"large_image",info.CoverUrl} };
                if (options.Album && !String.IsNullOrWhiteSpace(song.Album)) assets["large_text"] = Fit(song.Album);
                data["assets"] = assets;
            }
            if (buttons)
            {
                var links = new List<Map>();
                if (info != null && info.Matched && AppleUrl(info.Link,false))
                    links.Add(new Map { {"label","Listen on Apple Music"}, {"url",info.Link} });
                string search = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(song.Title+" "+song.Artist);
                if (search.Length <= 512) links.Add(new Map { {"label","Search on YouTube"}, {"url",search} });
                if (links.Count > 0) data["buttons"]=links;
            }
            bool timed = options.Progress && song.Duration > 0;
            var result = new Activity { SongId=song.Id, Data=data, OutputText=output, QualityText=badge, Start=timed ? song.StartMs : 0 };
            // Never deduplicate against an unacknowledged send. Treat subsecond sampling jitter separately.
            result.Fingerprint = song.Id + "\n" + result.Json + (timed ? song.Duration.ToString("R",CultureInfo.InvariantCulture) : "");
            if (timed) data["timestamps"]=new Map { {"start",result.Start}, {"end", result.Start + (long)(song.Duration*1000)} };
            return result;
        }
    }
}
