using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AppleMusicDiscord
{
    internal enum OutputKind { Unknown, Speakers, Headphones, Headset }

    // No endpoint names, infrastructure IDs or process IDs leave the scanner.
    internal sealed class OutputSample
    {
        public string SongKey;
        public DateTime Captured;
        public OutputKind Kind;
        public bool Bluetooth;
        public int MixRate;

        public bool Fresh(Song song, DateTime now)
        {
            return song != null && song.Eligible(now) && !String.IsNullOrEmpty(song.RouteKey)
                && SongKey == song.RouteKey && now >= Captured && (now - Captured).TotalSeconds < 5;
        }
    }

    // Only the exact selected packaged app can supply context. A nonzero success
    // code from GetProcessId may mean that the session spans several processes.
    internal sealed class RenderSession
    {
        public bool Active;
        public int OwnerStatus;
        public string AppId;
        public int FormFactor, MixRate;
        public bool Bluetooth;

        internal static OutputSample Resolve(string appId, string key, DateTime captured,
            IEnumerable<RenderSession> sessions)
        {
            if (!Media.PackagedApple(appId) || String.IsNullOrEmpty(key)) return null;
            RenderSession found = null;
            foreach (var entry in sessions)
            {
                if (!entry.Active) continue;
                if (entry.OwnerStatus != 0 || entry.AppId == null) return null;
                if (!String.Equals(appId,entry.AppId,StringComparison.OrdinalIgnoreCase)) continue;
                if (found != null) return null;
                found = entry;
            }
            if (found == null) return null;
            OutputKind kind = found.FormFactor == 1 ? OutputKind.Speakers :
                found.FormFactor == 3 ? OutputKind.Headphones :
                found.FormFactor == 5 ? OutputKind.Headset : OutputKind.Unknown;
            return new OutputSample { SongKey=key, Captured=captured, Kind=kind, Bluetooth=found.Bluetooth,
                MixRate=found.MixRate >= 8000 && found.MixRate <= 768000 ? found.MixRate : 0 };
        }
    }

    // UI-thread owner, one worker at a time. A hung driver cannot stall polling
    // or keep old evidence alive. Discard late results across privacy changes.
    internal sealed class OutputMonitor
    {
        readonly Func<string,string,DateTime,bool,OutputSample> scan;
        string key;
        int revision;
        bool pending, withMix;
        DateTime last;
        public OutputSample Current { get; private set; }
        internal OutputMonitor(Func<string,string,DateTime,bool,OutputSample> scanner = null)
        {
            scan = scanner ?? CoreAudio.Scan;
        }

        public void Reset()
        {
            revision++;
            Current = null;
            key = null;
            last = DateTime.MinValue;
        }

        public async Task Refresh(Song song, bool enabled, bool mix, DateTime now)
        {
            if (!enabled || song == null || !song.Eligible(now) || String.IsNullOrEmpty(song.RouteKey))
            {
                Reset();
                return;
            }
            if (key != song.RouteKey)
            {
                Reset();
                key = song.RouteKey;
            }
            if (mix != withMix)
            {
                withMix = mix;
                revision++;
                last = DateTime.MinValue;
            }
            if (Current != null && !Current.Fresh(song,now)) Current = null;
            if (pending || (now >= last && (now-last).TotalSeconds < 2)) return;
            int owner = revision;
            string app = song.AppId, track = key;
            last = now;
            pending = true;
            try
            {
                var sample = await Task.Run(() => scan(app,track,now,mix));
                if (owner == revision) Current = sample;
            }
            catch (Exception) { if (owner == revision) Current = null; }
            finally { pending = false; }
        }
    }

    // Windows SDK mmdeviceapi.h, audiopolicy.h and audioclient.h. Read-only
    // interrogation on a thread-pool MTA. No stream initialization or audio data.
    internal static class CoreAudio
    {
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern int GetApplicationUserModelId(SafeProcessHandle handle, ref uint size, StringBuilder text);
        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref Variant value);

        internal static string Owner(uint pid)
        {
            if (pid == 0) return null;
            using (var process = OpenProcess(0x1000,false,pid))
            {
                if (process.IsInvalid) return null;
                var id = new StringBuilder(256);
                uint count = (uint)id.Capacity;
                int status = GetApplicationUserModelId(process, ref count, id);
                if (status == 15703 || status == 15700) return ""; // unpackaged, cannot match
                return status == 0 ? id.ToString() : null;
            }
        }

        static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        static void Require(int hr)
        {
            if (hr != 0) throw new IOException("Incomplete audio session information.");
        }

        internal static OutputSample Scan(string app, string key, DateTime captured, bool mix)
        {
            if (!Media.PackagedApple(app)) return null;
            Devices devices = null;
            DeviceList list = null;
            var rows = new List<RenderSession>();
            try
            {
                devices = (Devices)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true));
                Require(devices.EnumAudioEndpoints(0,1,out list)); // render, DEVICE_STATE_ACTIVE
                uint count;
                Require(list.GetCount(out count));
                for (uint i=0;i<count;i++)
                {
                    Device endpoint = null;
                    try
                    {
                        Require(list.Item(i,out endpoint));
                        ReadSessions(endpoint,app,mix,rows);
                    }
                    finally { Release(endpoint); }
                }
                return RenderSession.Resolve(app,key,captured,rows);
            }
            finally { Release(list); Release(devices); }
        }

        static object Activate(Device endpoint, Type type)
        {
            Guid iid = type.GUID;
            object value;
            Require(endpoint.Activate(ref iid,23,IntPtr.Zero,out value));
            return value;
        }

        static void ReadSessions(Device endpoint, string app, bool mix, List<RenderSession> rows)
        {
            Manager manager = null;
            Sessions sessions = null;
            try
            {
                manager = (Manager)Activate(endpoint,typeof(Manager));
                Require(manager.GetSessionEnumerator(out sessions));
                int count;
                Require(sessions.GetCount(out count));
                for (int i=0;i<count;i++)
                {
                    object item = null;
                    try
                    {
                        Require(sessions.GetSession(i,out item));
                        var control = (Control2)item;
                        int state;
                        Require(control.GetState(out state));
                        if (state != 1) continue;
                        int system = control.IsSystemSoundsSession();
                        if (system == 0) continue;
                        if (system != 1) throw new IOException();
                        uint pid;
                        int hr = control.GetProcessId(out pid);
                        var row = new RenderSession { Active=true, OwnerStatus=hr, AppId=hr == 0 ? Owner(pid) : null };
                        rows.Add(row);
                        if (!String.Equals(row.AppId,app,StringComparison.OrdinalIgnoreCase)) continue;
                        Properties(endpoint,row);
                        if (mix) row.MixRate = Rate(endpoint);
                        uint confirmed;
                        Require(control.GetState(out state));
                        Require(control.GetProcessId(out confirmed));
                        if (confirmed != pid || state != 1) throw new IOException();
                    }
                    finally { Release(item); }
                }
            }
            finally { Release(sessions); Release(manager); }
        }

        static void Properties(Device device, RenderSession row)
        {
            Store store = null;
            try
            {
                if (device.OpenPropertyStore(0,out store) != 0) return;
                var form = new Key { Id = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), Number=0 };
                var bus = new Key { Id = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Number=24 };
                Variant v = new Variant();
                try
                {
                    if (store.GetValue(ref form,out v) == 0 && v.Type == 19) row.FormFactor = v.Number;
                }
                finally { PropVariantClear(ref v); }
                v = new Variant();
                try
                {
                    if (store.GetValue(ref bus,out v) == 0 && v.Type == 31 && v.Pointer != IntPtr.Zero)
                    {
                        string value = Marshal.PtrToStringUni(v.Pointer);
                        row.Bluetooth = IsBluetooth(value);
                    }
                }
                finally { PropVariantClear(ref v); }
            }
            finally { Release(store); }
        }

        internal static bool IsBluetooth(string bus)
        {
            return String.Equals(bus,"BTHENUM",StringComparison.OrdinalIgnoreCase)
                || String.Equals(bus,"BTHLEDEVICE",StringComparison.OrdinalIgnoreCase)
                || String.Equals(bus,"BTHHFENUM",StringComparison.OrdinalIgnoreCase);
        }

        static int Rate(Device endpoint)
        {
            Client audio = null;
            IntPtr format = IntPtr.Zero;
            try
            {
                audio = (Client)Activate(endpoint,typeof(Client));
                if (audio.GetMixFormat(out format) != 0 || format == IntPtr.Zero) return 0;
                return Marshal.ReadInt32(format,4); // WAVEFORMATEX.nSamplesPerSec
            }
            catch (Exception) { return 0; }
            finally { if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format); Release(audio); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Key { public Guid Id; public uint Number; }
        [StructLayout(LayoutKind.Explicit, Size=24)]
        struct Variant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public int Number;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        // Unused slots preserve documented vtable order and are never invoked.
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Devices { [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out DeviceList list); }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface DeviceList
        {
            [PreserveSig] int GetCount(out uint n);
            [PreserveSig] int Item(uint index,out Device device);
        }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Device
        {
            [PreserveSig] int Activate(ref Guid iid,uint context,IntPtr parameters,[MarshalAs(UnmanagedType.IUnknown)] out object instance);
            [PreserveSig] int OpenPropertyStore(uint mode,out Store store);
        }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Store
        {
            void GetCount(); void GetAt();
            [PreserveSig] int GetValue(ref Key key,out Variant value);
        }
        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Manager
        {
            void GetAudioSessionControl(); void GetSimpleAudioVolume();
            [PreserveSig] int GetSessionEnumerator(out Sessions sessions);
        }
        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Sessions
        {
            [PreserveSig] int GetCount(out int n);
            [PreserveSig] int GetSession(int index,[MarshalAs(UnmanagedType.IUnknown)] out object session);
        }
        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Control2
        {
            [PreserveSig] int GetState(out int state);
            void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
            void GetGroupingParam(); void SetGroupingParam(); void RegisterAudioSessionNotification();
            void UnregisterAudioSessionNotification(); void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
        }
        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Client
        {
            void Initialize(); void GetBufferSize(); void GetStreamLatency(); void GetCurrentPadding(); void IsFormatSupported();
            [PreserveSig] int GetMixFormat(out IntPtr format);
        }
    }
}
