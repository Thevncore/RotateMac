// Reads and drives Windows' own Wi-Fi MAC randomization through wlanapi.dll.
//
// wlansvc (10.0.19041.3636, IntfCreateRandomMac) derives the MAC at connect time:
//   SHA256(RandomMacSeed[16] || profile randomizationSeed (u32 LE) || SSID || permanent MAC
//          [|| UTC year, month, day (u16 LE each) if randomizeEveryday]) -> first 6 bytes,
//   then clears the multicast bit and sets the locally-administered bit.
// Rotating stores a new randomizationSeed with WlanSetProfile and reconnects; the original MAC comes
// back by turning enableRandomization off the same way. The registry is only read, to predict the MAC.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32;

namespace RotateMacApp
{
    public enum Support { Unknown = 0, Unsupported = 1, Blocked = 2, SwitchOff = 3, SwitchOn = 4 }
    public enum Change { Rotate, Original }

    public class Adapter
    {
        public Guid Id;
        public string Description;
        public int State;
        public override string ToString() => Description;
    }

    public class Profile
    {
        public string Name;
        public int Flags;
        public XmlDocument Xml;
        public byte[] Ssid;
        public bool Enabled, Daily, OneX;
        public uint Seed;
        public bool GroupPolicy => (Flags & 1) != 0;
    }

    public class Snapshot
    {
        public Adapter Adapter;
        public Support Support;
        public byte[] Permanent, Current, Next;   // Next: MAC a connection made now should get
        public string Ssid, Bssid, ProfileName;
        public int Signal;
        public Profile Profile;                   // null when not connected through a readable saved profile
        public bool Connected => Adapter.State == Wlan.Connected;
        public bool CanRandomize => Support != Support.Unsupported && Support != Support.Blocked;
        public bool OnOriginal => Permanent != null && Current != null && Permanent.SequenceEqual(Current);
    }

    public class ChangeResult
    {
        public bool Ok;
        public string Message;
        public byte[] Before, Expected, After;
        public uint OldSeed, NewSeed;
    }

    /// <summary>One WLAN service handle. Use from a single thread and dispose after use.</summary>
    public sealed class Wlan : IDisposable
    {
        public const int Connected = 1, Disconnected = 4;
        const string NsV1 = "http://www.microsoft.com/networking/WLAN/profile/v1";
        const string NsV3 = "http://www.microsoft.com/networking/WLAN/profile/v3";

        [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(int ver, IntPtr r, out int neg, out IntPtr h);
        [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr r);
        [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);
        [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr h, IntPtr r, out IntPtr list);
        [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr h, ref Guid g, int op, IntPtr r, out int size, out IntPtr data, IntPtr type);
        [DllImport("wlanapi.dll")] static extern int WlanGetProfileList(IntPtr h, ref Guid g, IntPtr r, out IntPtr list);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanGetProfile(IntPtr h, ref Guid g, string name, IntPtr r, out IntPtr xml, ref int flags, out int access);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanSetProfile(IntPtr h, ref Guid g, int flags, string xml, string sec, bool overwrite, IntPtr r, out int reason);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanReasonCodeToString(int code, int size, StringBuilder buf, IntPtr r);
        [DllImport("wlanapi.dll")] static extern int WlanDisconnect(IntPtr h, ref Guid g, IntPtr r);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanConnect(IntPtr h, ref Guid g, ref ConnParams p, IntPtr r);
        // Undocumented export. Opcode 5 returns the Support values (IntfComputeRandomizationStatus).
        [DllImport("wlanapi.dll")] static extern int WlanPrivateQueryInterface(IntPtr h, ref Guid g, int op, out int size, out IntPtr data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ConnParams { public int Mode; [MarshalAs(UnmanagedType.LPWStr)] public string Profile; public IntPtr Ssid, Bssids; public int BssType, Flags; }

        IntPtr h;

        public Wlan()
        {
            int rc = WlanOpenHandle(2, IntPtr.Zero, out _, out h);
            if (rc == 1062) throw new InvalidOperationException("The Windows WLAN service is not running, or this PC has no Wi-Fi.");
            Check(rc, "WlanOpenHandle");
        }

        public void Dispose() { if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero); h = IntPtr.Zero; }

        static void Check(int rc, string what)
        {
            if (rc == 5) throw new UnauthorizedAccessException(what + ": access denied. Try running RotateMac as administrator.");
            if (rc != 0) throw new Win32Exception(rc, what + " failed (" + rc + "): " + new Win32Exception(rc).Message);
        }

        public static string Hex(byte[] b) => b == null ? "unknown" : BitConverter.ToString(b).Replace('-', ':');

        // ---- adapters ----
        class NicInfo { public byte[] Permanent; public bool Virtual; }
        static readonly object nicLock = new object();
        static Dictionary<Guid, NicInfo> nics = new Dictionary<Guid, NicInfo>();

        static NicInfo Nic(Guid id)
        {
            lock (nicLock)
            {
                if (!nics.TryGetValue(id, out var info))
                {
                    var map = new Dictionary<Guid, NicInfo>();
                    using (var s = new ManagementObjectSearcher(@"root\StandardCimv2", "SELECT InterfaceGuid, PermanentAddress, Virtual FROM MSFT_NetAdapter"))
                        foreach (ManagementObject o in s.Get())
                            if (Guid.TryParse(o["InterfaceGuid"] as string, out var g))
                                map[g] = new NicInfo { Permanent = ParseHex(o["PermanentAddress"] as string, 6), Virtual = o["Virtual"] is bool v && v };
                    nics = map;
                    nics.TryGetValue(id, out info);
                }
                return info ?? new NicInfo();
            }
        }

        /// <summary>Physical Wi-Fi adapters; Hyper-V and other virtual ones are left out.</summary>
        public List<Adapter> Adapters() => AllAdapters()
            .Where(a => !Nic(a.Id).Virtual && a.Description.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) < 0).ToList();

        List<Adapter> AllAdapters()
        {
            Check(WlanEnumInterfaces(h, IntPtr.Zero, out var l), "WlanEnumInterfaces");
            try   // WLAN_INTERFACE_INFO: GUID + WCHAR[256] + state
            {
                return Enumerable.Range(0, Marshal.ReadInt32(l)).Select(i =>
                {
                    IntPtr b = l + 8 + i * 532;
                    return new Adapter { Id = Marshal.PtrToStructure<Guid>(b), Description = Marshal.PtrToStringUni(b + 16), State = Marshal.ReadInt32(b + 528) };
                }).ToList();
            }
            finally { WlanFreeMemory(l); }
        }

        int State(Guid id) => AllAdapters().FirstOrDefault(x => x.Id == id)?.State ?? 0;

        public Snapshot Read(Adapter a)
        {
            var s = new Snapshot { Adapter = a, Support = GetSupport(a.Id), Permanent = Nic(a.Id).Permanent, Current = CurrentMac(a.Id) };
            if (!s.Connected) return s;
            if (WlanQueryInterface(h, ref a.Id, 7, IntPtr.Zero, out _, out var d, IntPtr.Zero) != 0) return s;
            try   // WLAN_CONNECTION_ATTRIBUTES
            {
                s.ProfileName = Marshal.PtrToStringUni(d + 8);
                var ssid = new byte[Math.Min(32, Marshal.ReadInt32(d + 520))];
                Marshal.Copy(d + 524, ssid, 0, ssid.Length);
                s.Ssid = Encoding.UTF8.GetString(ssid);
                var bssid = new byte[6];
                Marshal.Copy(d + 560, bssid, 0, 6);
                s.Bssid = Hex(bssid);
                s.Signal = Marshal.ReadInt32(d + 576);
            }
            finally { WlanFreeMemory(d); }
            try { s.Profile = Load(a.Id, s.ProfileName); } catch (Win32Exception) { }   // temporary profile
            if (s.Profile != null) s.Next = s.CanRandomize && s.Profile.Enabled ? Predict(a.Id, s.Profile, s.Permanent) : s.Permanent;
            return s;
        }

        Support GetSupport(Guid id)
        {
            try
            {
                if (WlanPrivateQueryInterface(h, ref id, 5, out int n, out var d) != 0 || d == IntPtr.Zero) return Support.Unknown;
                try { int v = n == 4 ? Marshal.ReadInt32(d) : 0; return v >= 1 && v <= 4 ? (Support)v : Support.Unknown; }
                finally { WlanFreeMemory(d); }
            }
            catch (EntryPointNotFoundException) { return Support.Unknown; }
        }

        static byte[] CurrentMac(Guid id)
        {
            var b = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => Guid.TryParse(x.Id, out var g) && g == id)?.GetPhysicalAddress().GetAddressBytes();
            return b != null && b.Length == 6 ? b : null;
        }

        // ---- profiles ----
        public List<string> ProfileNames(Guid id)
        {
            Check(WlanGetProfileList(h, ref id, IntPtr.Zero, out var l), "WlanGetProfileList");
            try { return Enumerable.Range(0, Marshal.ReadInt32(l)).Select(i => Marshal.PtrToStringUni(l + 8 + i * 516)).ToList(); }
            finally { WlanFreeMemory(l); }
        }

        public Profile Load(Guid id, string name)
        {
            int flags = 0;   // the Wi-Fi password stays encrypted: plaintext is not requested
            Check(WlanGetProfile(h, ref id, name, IntPtr.Zero, out var x, ref flags, out _), "WlanGetProfile('" + name + "')");
            var p = new Profile { Name = name, Flags = flags, Xml = new XmlDocument { PreserveWhitespace = true } };
            try { p.Xml.LoadXml(Marshal.PtrToStringUni(x)); } finally { WlanFreeMemory(x); }
            XmlNode Get(string path) => p.Xml.SelectSingleNode(path, Ns(p.Xml));
            p.Ssid = ParseHex(Get("/a:WLANProfile/a:SSIDConfig/a:SSID/a:hex")?.InnerText, 0)
                     ?? Encoding.UTF8.GetBytes(Get("/a:WLANProfile/a:SSIDConfig/a:SSID/a:name")?.InnerText ?? name);
            p.Enabled = IsTrue(Get("/a:WLANProfile/c:MacRandomization/c:enableRandomization"));
            p.Daily = IsTrue(Get("/a:WLANProfile/c:MacRandomization/c:randomizeEveryday"));
            p.OneX = IsTrue(Get("//a:useOneX"));
            uint.TryParse(Get("/a:WLANProfile/c:MacRandomization/c:randomizationSeed")?.InnerText, out p.Seed);
            return p;
        }

        static XmlNamespaceManager Ns(XmlDocument d) { var n = new XmlNamespaceManager(d.NameTable); n.AddNamespace("a", NsV1); n.AddNamespace("c", NsV3); return n; }
        static bool IsTrue(XmlNode n) { string t = n?.InnerText.Trim(); return t == "1" || string.Equals(t, "true", StringComparison.OrdinalIgnoreCase); }

        static byte[] ParseHex(string s, int length)   // length 0 = any
        {
            if (string.IsNullOrEmpty(s) || s.Length % 2 != 0 || (length != 0 && s.Length != length * 2)) return null;
            return Enumerable.Range(0, s.Length / 2).Select(i => Convert.ToByte(s.Substring(i * 2, 2), 16)).ToArray();
        }

        // Replaces the MacRandomization element in place, in the element order wlansvc itself writes.
        static void WriteRandomization(Profile p)
        {
            XmlNode root = p.Xml.DocumentElement, old = p.Xml.SelectSingleNode("/a:WLANProfile/c:MacRandomization", Ns(p.Xml));
            XmlElement e = p.Xml.CreateElement("MacRandomization", NsV3);
            void Add(string k, string v) { var c = p.Xml.CreateElement(k, NsV3); c.InnerText = v; e.AppendChild(c); }
            Add("enableRandomization", p.Enabled ? "true" : "false");
            if (p.Daily) Add("randomizeEveryday", "true");
            if (p.Seed != 0) Add("randomizationSeed", p.Seed.ToString());
            if (old != null) root.ReplaceChild(e, old); else root.AppendChild(e);
        }

        public static byte[] Predict(Guid id, Profile p, byte[] perm)
        {
            byte[] secret;
            using (var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = lm.OpenSubKey(@"SOFTWARE\Microsoft\WlanSvc\Interfaces\" + id.ToString("B")))
                secret = k?.GetValue("RandomMacSeed") as byte[];
            if (secret == null || secret.Length != 16 || perm == null) return null;
            var m = secret.Concat(BitConverter.GetBytes(p.Seed)).Concat(p.Ssid).Concat(perm);
            if (p.Daily)
            {
                DateTime d = DateTime.UtcNow;
                m = m.Concat(BitConverter.GetBytes((ushort)d.Year)).Concat(BitConverter.GetBytes((ushort)d.Month)).Concat(BitConverter.GetBytes((ushort)d.Day));
            }
            byte[] mac;
            using (var sha = SHA256.Create()) mac = sha.ComputeHash(m.ToArray()).Take(6).ToArray();
            mac[0] = (byte)((mac[0] & 0xFE) | 2);
            return mac;   // assumes the adapter reports no fixed-bits mask
        }

        static uint NewSeed(uint old)
        {
            var b = new byte[4];
            using (var r = RandomNumberGenerator.Create())
                while (true)   // 0 means "no seed" in the XML
                {
                    r.GetBytes(b);
                    uint v = BitConverter.ToUInt32(b, 0);
                    if (v != 0 && v != old) return v;
                }
        }

        // ---- changing the MAC ----
        /// <param name="force">Go ahead on unsupported adapters and 802.1X networks.</param>
        public ChangeResult Apply(Adapter a, string name, Change change, bool? daily = null, bool force = false, bool dryRun = false)
        {
            Snapshot s = Read(a);
            name = name ?? s.ProfileName;
            if (name == null) throw new InvalidOperationException("Not connected. Connect to a saved network first.");
            if (change == Change.Rotate && !s.CanRandomize && !force)
                throw new InvalidOperationException("Windows reports MAC randomization as " + Describe(s.Support) + ", so the MAC would not change.");

            Profile p = Load(a.Id, name);
            var r = new ChangeResult { Before = s.Current, OldSeed = p.Seed };
            if (change == Change.Original && !p.Enabled && s.OnOriginal)
            {
                r.Ok = true; r.After = r.Expected = s.Current; r.NewSeed = p.Seed; r.Message = "Already using the original MAC.";
                return r;
            }
            if (p.GroupPolicy) throw new InvalidOperationException("'" + p.Name + "' comes from Group Policy and is read-only.");
            if (p.OneX && !force) throw new InvalidOperationException("'" + p.Name + "' uses 802.1X. Overwriting it may drop saved sign-in details.");

            p.Enabled = change == Change.Rotate;
            if (change == Change.Rotate) p.Seed = NewSeed(p.Seed);
            if (daily.HasValue) p.Daily = daily.Value;
            WriteRandomization(p);
            r.NewSeed = p.Seed;
            r.Expected = p.Enabled ? Predict(a.Id, p, s.Permanent) : s.Permanent;
            if (dryRun) { r.Ok = true; r.Message = "Dry run: nothing changed."; return r; }

            // The driver only takes a MAC before association, so disconnect first. A user disconnect also
            // stops auto-connect from racing us with the old settings.
            if (State(a.Id) != Disconnected)
            {
                Check(WlanDisconnect(h, ref a.Id, IntPtr.Zero), "WlanDisconnect");
                if (!WaitFor(() => State(a.Id) == Disconnected, 10)) throw new TimeoutException("Timed out waiting to disconnect. Nothing was changed.");
            }
            int rc = WlanSetProfile(h, ref a.Id, p.Flags, p.Xml.OuterXml, null, true, IntPtr.Zero, out int reason);
            // Reconnect even if saving failed, so an error does not leave the user offline.
            var cp = new ConnParams { Profile = p.Name, BssType = 1 };
            int crc = WlanConnect(h, ref a.Id, ref cp, IntPtr.Zero);
            if (rc == 5) Check(rc, "Saving the network settings");
            if (rc != 0)
            {
                var sb = new StringBuilder(512);
                WlanReasonCodeToString(reason, sb.Capacity, sb, IntPtr.Zero);
                throw new Win32Exception(rc, "Windows did not accept the new settings (" + rc + "): " + sb);
            }
            Check(crc, "WlanConnect");
            if (!WaitFor(() => State(a.Id) == Connected, 30))
                throw new TimeoutException("The change is saved, but the network did not reconnect within 30 s. Is it in range?");

            bool Matches() => r.Expected != null && r.After != null && r.Expected.SequenceEqual(r.After);
            WaitFor(() => { r.After = CurrentMac(a.Id); return Matches(); }, 2);
            bool changed = r.Before != null && r.After != null && !r.Before.SequenceEqual(r.After);
            if (change == Change.Original)
            {
                r.Ok = Matches();
                r.Message = r.Ok ? "Back on the original MAC." : "Reconnected, but not on the original MAC.";
            }
            else
            {
                r.Ok = changed;
                r.Message = !changed ? "Reconnected, but the MAC did NOT change."
                    : Matches() ? "Rotated; matches the prediction."
                    : "Rotated, but not to the predicted MAC (this Windows build may derive it differently).";
            }
            return r;
        }

        static bool WaitFor(Func<bool> ok, int seconds)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end) { if (ok()) return true; Thread.Sleep(200); }
            return ok();
        }

        public static string Describe(Support s)
        {
            switch (s)
            {
                case Support.Unsupported: return "not supported by this adapter or driver";
                case Support.Blocked: return "blocked by policy or a device exception";
                case Support.SwitchOff: return "supported (default for new networks: off)";
                case Support.SwitchOn: return "supported (default for new networks: on)";
                default: return "unknown";
            }
        }
    }
}
