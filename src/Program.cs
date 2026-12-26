using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RotateMacApp
{
    static class Program
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern bool SetStdHandle(int which, IntPtr handle);
        [DllImport("kernel32.dll")] static extern int GetFileType(IntPtr handle);

        // A windowed app has to join the caller's console itself. AttachConsole also replaces output that
        // cmd redirected to a file or pipe, so put those handles back.
        static void UseCallerConsole()
        {
            const int Out = -11, Err = -12, Disk = 1, Pipe = 3;
            IntPtr o = GetStdHandle(Out), e = GetStdHandle(Err);
            int ot = GetFileType(o), et = GetFileType(e);
            AttachConsole(-1);
            if (ot == Disk || ot == Pipe) SetStdHandle(Out, o);
            if (et == Disk || et == Pipe) SetStdHandle(Err, e);
        }

        const string Help =
@"RotateMac - show and change the MAC address Windows uses for Wi-Fi

  RotateMac                     open the window
  RotateMac status              show adapters and saved networks
  RotateMac rotate              switch to a new random MAC and reconnect
  RotateMac original            go back to the hardware MAC and reconnect
  RotateMac /help               show this help

Options
  --interface <guid>            adapter to use, if there are several (see status)
  --profile <name>              saved network to use (default: the connected one)
  --daily on|off                rotate only: also change the MAC every day (UTC)
  --dry-run                     rotate, original: show the result, change nothing
  --force                       rotate, original: go ahead on unsupported adapters
                                and 802.1X networks

Commands and options also accept a / prefix, for example /status or /dry-run.
Exit codes: 0 done, 1 failed, 2 bad command line, 3 the MAC is not the one wanted";
        class Usage : Exception { public Usage(string m) : base(m) { } }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0) return Cli(args);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        // "--Name", "-name", "/name" and "name" are the same.
        static string Word(string s) => s.TrimStart('-', '/').ToLowerInvariant();

        static int Cli(string[] a)
        {
            UseCallerConsole();
            try
            {
                string cmd = Word(a[0]), profile = null;
                if (a.Any(x => x == "/?" || x == "-?" || x == "-h" || x == "/h" || x == "--help" || x == "-help" || x.ToLowerInvariant() == "/help") || cmd == "help")
                {
                    Console.WriteLine(Help);
                    return 0;
                }
                if (cmd != "status" && cmd != "rotate" && cmd != "original") throw new Usage("unknown command: " + a[0]);
                bool? daily = null;
                Guid? want = null;
                bool dry = false, force = false;
                for (int i = 1; i < a.Length; i++)
                {
                    string o = a[i].Length == 0 ? "" : a[i][0] == '-' || a[i][0] == '/' ? Word(a[i]) : "";
                    if (o == "dry-run" && cmd != "status") { dry = true; continue; }
                    if (o == "force" && cmd != "status") { force = true; continue; }
                    if (o != "profile" && o != "interface" && o != "daily") throw new Usage("unknown option for " + cmd + ": " + a[i]);
                    if (i + 1 >= a.Length) throw new Usage(a[i] + " needs a value");
                    string v = a[++i];
                    if (o == "profile" && cmd != "status") profile = v;
                    else if (o == "interface" && Guid.TryParse(v, out var g)) want = g;
                    else if (o == "daily" && cmd == "rotate" && (Word(v) == "on" || Word(v) == "off")) daily = Word(v) == "on";
                    else throw new Usage("bad option for " + cmd + ": " + a[i - 1] + " " + v);
                }

                using (var w = new Wlan())
                {
                    var list = w.Adapters().Where(x => want == null || x.Id == want).ToList();
                    if (list.Count == 0) throw new InvalidOperationException("No matching Wi-Fi adapter.");
                    if (cmd == "status") { list.ForEach(x => Status(w, x)); return 0; }
                    if (list.Count > 1) throw new Usage("several Wi-Fi adapters; pick one with --interface <guid>");
                    var r = w.Apply(list[0], profile, cmd == "rotate" ? Change.Rotate : Change.Original, daily, force, dry);
                    Console.WriteLine("Seed           : {0} -> {1}", r.OldSeed, r.NewSeed);
                    Console.WriteLine("MAC before     : {0}", Wlan.Hex(r.Before));
                    Console.WriteLine("MAC expected   : {0}", Wlan.Hex(r.Expected));
                    if (r.After != null) Console.WriteLine("MAC after      : {0}", Wlan.Hex(r.After));
                    Console.WriteLine(r.Message);
                    return r.Ok ? 0 : 3;
                }
            }
            catch (Usage e) { Console.Error.WriteLine("error: " + e.Message + "\n\n" + Help); return 2; }
            catch (Exception e) { Console.Error.WriteLine("error: " + e.Message); return 1; }
        }

        static void Status(Wlan w, Adapter a)
        {
            var s = w.Read(a);
            Console.WriteLine("Adapter        : {0} {1:B}", a.Description, a.Id);
            Console.WriteLine("Randomization  : {0}", Wlan.Describe(s.Support));
            Console.WriteLine("Original MAC   : {0}", Wlan.Hex(s.Permanent));
            Console.WriteLine("Current MAC    : {0}", Wlan.Hex(s.Current));
            Console.WriteLine("Connected to   : {0}", s.Connected ? s.Ssid ?? "(name not available)" : "(not connected)");
            Console.WriteLine("\nSaved networks (MAC a connection made now should use):");
            foreach (var name in w.ProfileNames(a.Id))
            {
                var p = w.Load(a.Id, name);
                Console.WriteLine("  {0,-24} {1,-22} seed={2,-10} {3}", p.Name, !p.Enabled ? "off" : p.Daily ? "on, daily (UTC)" : "on, fixed per network",
                    p.Seed, p.Enabled && s.CanRandomize ? Wlan.Hex(Wlan.Predict(a.Id, p, s.Permanent)) : "original MAC");
            }
            Console.WriteLine();
        }
    }
}
