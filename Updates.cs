using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Map = System.Collections.Generic.Dictionary<string,object>;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AppleMusicDiscord
{
    // Explicit checks only. A stable build sorts after every beta of the same version.
    class Updates
    {
        const string Repo = "arunxdev-007/AppleMusicDiscord";
        const string FileName = "AppleMusicDiscord-Setup.exe";
        public const string Current = "v3.2.0-beta.4";
        public class Release
        {
            public string tag_name { get; set; }
            public bool? draft { get; set; }
            public bool? prerelease { get; set; }
            public Asset[] assets { get; set; }
        }
        public class Asset
        {
            public string name { get; set; }
            public string digest { get; set; }
            public string browser_download_url { get; set; }
            public int size { get; set; }
            public string state { get; set; }
        }

        internal static Version Parse(string tag)
        {
            var m = Regex.Match(tag ?? "", @"\Av(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(?:-beta\.([1-9][0-9]{0,4}))?\z");
            if (!m.Success) return null;
            var v = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                int.Parse(m.Groups[3].Value), m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : int.MaxValue);
            return v.Major > 65534 || v.Minor > 65534 || v.Build > 65534 ? null : v;
        }

        static object Field(Map map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        // Reject string or numeric substitutes for the release flags and byte count.
        internal static Release[] Decode(byte[] data)
        {
            var parser = new JavaScriptSerializer { RecursionLimit = 32, MaxJsonLength = 2000000 };
            var values = parser.DeserializeObject(new UTF8Encoding(false, true).GetString(data)) as object[];
            if (values == null || values.Length > 100) throw new InvalidDataException();
            var releases = new List<Release>();
            foreach (var item in values)
            {
                var fields = item as Map;
                var assets = Field(fields, "assets") as object[];
                if (assets == null) continue;
                var files = new List<Asset>();
                foreach (var entry in assets)
                {
                    var file = entry as Map;
                    object size = Field(file,"size");
                    files.Add(new Asset {
                        name = Field(file,"name") as string,
                        state = Field(file,"state") as string,
                        digest = Field(file,"digest") as string,
                        size = size is int ? (int)size : 0,
                        browser_download_url = Field(file,"browser_download_url") as string
                    });
                }
                releases.Add(new Release {
                    tag_name = Field(fields,"tag_name") as string,
                    draft = Field(fields,"draft") as bool?,
                    prerelease = Field(fields,"prerelease") as bool?,
                    assets = files.ToArray()
                });
            }
            return releases.ToArray();
        }

        internal static Asset Pick(Release[] list, bool beta, out string tag)
        {
            tag = Current;
            Asset result = null;
            if (list == null) throw new InvalidDataException();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var release in list)
            {
                if (release == null) continue;
                if (release.tag_name != null && !seen.Add(release.tag_name)) throw new InvalidDataException();
                var version = Parse(release.tag_name);
                if (version == null || version <= Parse(tag) || release.draft != false ||
                    release.prerelease != (version.Revision != int.MaxValue) ||
                    (!beta && release.prerelease == true) || release.assets == null) continue;
                bool found = false;
                foreach (var a in release.assets)
                {
                    if (a == null || a.name != FileName) continue;
                    if (found) throw new InvalidDataException();
                    found = true;
                    if (a.state != "uploaded" || a.size < 1024 || a.size > 33554432 ||
                        a.browser_download_url != "https://github.com/" + Repo + "/releases/download/" + release.tag_name + "/" + FileName ||
                        !Regex.IsMatch(a.digest ?? "", @"\Asha256:[0-9a-fA-F]{64}\z")) continue;
                    tag = release.tag_name;
                    result = a;
                }
            }
            return result;
        }

        internal static Uri Redirect(int status, string value)
        {
            Uri uri;
            if ((status != 301 && status != 302 && status != 303 && status != 307 && status != 308)
                || string.IsNullOrWhiteSpace(value) || value.Trim() != value || value.Contains("\\")
                || !Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != "https"
                || !uri.IsDefaultPort || uri.UserInfo != "" || uri.Fragment != ""
                || (uri.Host != "release-assets.githubusercontent.com" && uri.Host != "objects.githubusercontent.com"))
                throw new InvalidDataException();
            return uri;
        }

        // All callers use a fixed origin or an exact release URL validated above.
        internal static byte[] Fetch(string url, int limit, bool installer)
        {
            var uri = new Uri(url);
            var clock = Stopwatch.StartNew();
            for (int count = 0; count < 4; count++)
            {
                if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException();
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.UserAgent = "AppleMusicDiscord/" + Current;
                request.AllowAutoRedirect = false;
                request.Timeout = request.ReadWriteTimeout = 10000;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (installer && (int)response.StatusCode / 100 == 3)
                    {
                        uri = Redirect((int)response.StatusCode, response.Headers["Location"]);
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > limit)
                        throw new InvalidDataException();
                    using (var input = response.GetResponseStream())
                    using (var output = new MemoryStream())
                    {
                        byte[] buffer = new byte[16384];
                        int n;
                        while ((n = input.Read(buffer,0,buffer.Length)) > 0)
                        {
                            if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException();
                            if (output.Length + n > limit) throw new InvalidDataException();
                            output.Write(buffer,0,n);
                        }
                        return output.ToArray();
                    }
                }
            }
            throw new InvalidDataException();
        }

        internal static void Verify(Stream input, Asset asset)
        {
            if (input.Position != 0 || asset == null || asset.size < 1024 || asset.size > 33554432)
                throw new InvalidDataException();
            using (var hash = SHA256.Create())
                if (input.Length != asset.size || !string.Equals(asset.digest,
                    "sha256:" + BitConverter.ToString(hash.ComputeHash(input)).Replace("-",""), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
        }

        internal static void VerifyIdentity(string path, string tag)
        {
            // Support the project's managed PE32 GUI setup format. Never load downloaded code.
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.ReadUInt16() != 0x5a4d) throw new InvalidDataException();
                reader.BaseStream.Position = 0x3c;
                int offset = reader.ReadInt32();
                if (offset < 64 || offset > reader.BaseStream.Length - 248) throw new InvalidDataException();
                reader.BaseStream.Position = offset;
                if (reader.ReadUInt32() != 0x4550 || reader.ReadUInt16() != 0x14c) throw new InvalidDataException();
                reader.BaseStream.Position = offset + 22;
                if ((reader.ReadUInt16() & 0x2002) != 2 || reader.ReadUInt16() != 0x10b) throw new InvalidDataException();
                reader.BaseStream.Position = offset + 24 + 68;
                if (reader.ReadUInt16() != 2) throw new InvalidDataException();
                reader.BaseStream.Position = offset + 24 + 96 + 14 * 8;
                if (reader.ReadUInt32() == 0 || reader.ReadUInt32() < 72) throw new InvalidDataException();
            }
            var file = FileVersionInfo.GetVersionInfo(path);
            var version = Parse(tag);
            if (version == null || file.FilePrivatePart != 0 || file.FileMajorPart != version.Major || file.FileMinorPart != version.Minor ||
                file.FileBuildPart != version.Build ||
                (version.Revision != int.MaxValue && file.ProductVersion != tag.Substring(1)) ||
                (version.Revision == int.MaxValue && file.ProductVersion != tag.Substring(1) && file.ProductVersion != tag.Substring(1) + ".0") ||
                file.FileDescription != "Apple Music for Discord Setup")
                throw new InvalidDataException();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        // Legacy .NET Framework path parsing can reject an alternate stream name.
        // Require a writable, readable Internet Zone marker before offering execution.
        static void MarkDownload(string path)
        {
            byte[] zone = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            using (var handle = CreateFileW(path + ":Zone.Identifier", 0xc0000000, 1, IntPtr.Zero, 2, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new IOException("Cannot mark this download.");
                using (var stream = new FileStream(handle, FileAccess.ReadWrite))
                {
                    stream.Write(zone, 0, zone.Length);
                    stream.Flush(true);
                    stream.Position = 0;
                    foreach (byte b in zone)
                        if (stream.ReadByte() != b) throw new IOException("Invalid download marker.");
                }
            }
        }

        static bool Confirm(Form owner, string text)
        {
            return MessageBox.Show(owner, text, "Apple Music for Discord", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        public static async Task Check(Form owner, bool beta, Func<bool> current)
        {
            string path = null;
            bool launched = false;
            try
            {
                var data = await Task.Run(() => Fetch("https://api.github.com/repos/" + Repo + "/releases?per_page=100", 2000000, false));
                string tag;
                var asset = Pick(Decode(data), beta, out tag);
                if (!current()) return;
                if (asset == null)
                {
                    MessageBox.Show(owner, "No newer compatible installer with a GitHub checksum was found.", Current);
                    return;
                }
                if (!Confirm(owner, "Download " + tag + " from GitHub?\nInstalled: " + Current +
                    "\nPublisher signature is not verified. Keep Windows security enabled.")) return;
                var bytes = await Task.Run(() => Fetch(asset.browser_download_url, asset.size, true));
                if (!current()) return;
                using (var memory = new MemoryStream(bytes)) Verify(memory, asset);
                string dir = Paths.Staging();
                string destination = Path.Combine(dir, FileName);
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    path = destination;
                    output.Write(bytes,0,bytes.Length);
                }
                Paths.Check(path);
                MarkDownload(path);
                using (var input = File.OpenRead(path))
                {
                    Verify(input,asset);
                    VerifyIdentity(path, tag);
                    if (!Confirm(owner, tag + " matches GitHub's SHA-256.\n" + asset.digest +
                        "\nThis does not verify the publisher. Exit the player and open setup?")) return;
                    if (!current()) return;
                    Paths.Check(path);
                    input.Position = 0;
                    Verify(input, asset);
                    using (var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = dir }))
                        if (process == null) throw new IOException("Setup did not start.");
                    launched = true;
                }
                owner.Close();
            }
            catch (Exception)
            {
                if (current()) MessageBox.Show(owner, "Update check, verification or launch failed. Try again later. Keep Windows protections enabled.", Current);
            }
            finally
            {
                if (!launched && path != null)
                    try { Paths.Check(path); File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
