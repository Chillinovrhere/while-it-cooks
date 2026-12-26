// While It Cooks (reels.exe): opens a short-video window while Claude Code works, closes it when done.
// Idea borrowed from Gurugokul05/doomscroller (MIT). See README.md for how it behaves.
// Built with the C# 5 compiler that ships with Windows (build.ps1), so no newer syntax.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class Program
{
    public static readonly string Home = Path.GetFullPath(
        Environment.GetEnvironmentVariable("REELS_HOME") ?? AppDomain.CurrentDomain.BaseDirectory);
    public static readonly bool Fake = Environment.GetEnvironmentVariable("REELS_FAKE") == "1";
    public static string OffFlag { get { return Path.Combine(Home, "off.flag"); } }
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    static int Main(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "";
        try
        {
            switch (command)
            {
                case "hook": Hook(); return 0;
                case "daemon": Daemon.Run(); return 0;
                case "status":
                    string reply = Client.Send("status", 300);
                    Print(reply ?? Json.Serialize(new Dictionary<string, object> {
                        { "running", false }, { "off", File.Exists(OffFlag) }, { "window", "none" }, { "sessions", 0 } }));
                    return 0;
                case "stop": Client.Stop(); return 0;
                case "install": return Installer.Run(true);
                case "uninstall": return Installer.Run(false);
                default: Print("Usage: reels.exe status | stop | install | uninstall\n"); return 1;
            }
        }
        catch (Exception e)
        {
            Log.Write("ERROR " + command + ": " + e.Message);
            if (command == "hook") return 0; // a hook must never get in the way of a prompt
            Print(e.Message + "\n");
            return 1;
        }
    }

    public static void Print(string text)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        using (Stream o = Console.OpenStandardOutput()) o.Write(bytes, 0, bytes.Length);
    }

    static string Str(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) ? (v as string ?? "") : "";
    }

    static void Hook()
    {
        string raw;
        using (var r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8)) raw = r.ReadToEnd();
        Dictionary<string, object> input;
        try { input = Json.Deserialize<Dictionary<string, object>>(raw); }
        catch { return; }
        if (input == null) return;

        string session = Str(input, "session_id");
        switch (Str(input, "hook_event_name"))
        {
            case "UserPromptSubmit":
                // VS Code and Cursor put the open file in front of the message, in <ide_...> tags.
                Match m = Regex.Match(Str(input, "prompt").Trim(), @"^(?:<(?<tag>ide_\w+)>.*?</\k<tag>>\s*)*reels(?:\s+(?<to>on|off))?[.!]?$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (m.Success)
                {
                    bool off = m.Groups["to"].Success ? m.Groups["to"].Value.ToLowerInvariant() == "off" : !File.Exists(OffFlag);
                    if (off) { File.WriteAllText(OffFlag, ""); Client.Send("clear", 500); }
                    else File.Delete(OffFlag);
                    Print(Json.Serialize(new Dictionary<string, object> {
                        { "decision", "block" },
                        { "reason", off ? "Reels OFF. Type \"reels on\" to bring them back." : "Reels ON." } }));
                    return;
                }
                if (session == "" || File.Exists(OffFlag)) return;
                long claude = Native.ClaudeInFront(Config.Load().apps);
                if (claude < 0) return;
                Client.SendStarting("start\t" + session + "\t" + claude + "\t" + Str(input, "transcript_path"));
                return;
            case "Stop":
            case "StopFailure": // the turn died on an API error or usage limit, so Stop never fires
            case "SessionEnd":
                Client.Send("done\t" + session, 500);
                return;
            case "Notification":
                string type = Str(input, "notification_type");
                if (type == "permission_prompt" || type == "idle_prompt" || type == "elicitation_dialog")
                    Client.Send("done\t" + session, 500);
                return;
        }
    }
}

static class Log
{
    static readonly object Gate = new object();
    public static void Write(string text)
    {
        lock (Gate)
        {
            try
            {
                string path = Path.Combine(Program.Home, "reels.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 300000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff") + " " + text + "\r\n");
            }
            catch { }
        }
    }
}

/// Adds or removes the hooks in Claude Code's settings.json and leaves everything else in it alone.
static class Installer
{
    static readonly string[] Events = { "UserPromptSubmit", "Stop", "StopFailure", "SessionEnd", "Notification" };

    public static int Run(bool install)
    {
        string folder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        string path = Path.Combine(folder, "settings.json");
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        var settings = new Dictionary<string, object>();
        if (File.Exists(path) && File.ReadAllText(path).Trim() != "")
        {
            try { settings = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path)); }
            catch (Exception e) { return Fail(path + " is not valid JSON, so nothing was changed. " + e.Message); }
        }
        object raw;
        var hooks = new Dictionary<string, object>();
        if (settings.TryGetValue("hooks", out raw) && (hooks = raw as Dictionary<string, object>) == null)
            return Fail("\"hooks\" in " + path + " is not an object, so nothing was changed.");

        // Take out any older copy of ours first, so installing twice is harmless.
        bool hadOurs = false;
        foreach (string name in hooks.Keys.ToList())
        {
            var groups = hooks[name] as ArrayList;
            if (groups == null) continue;
            int before = groups.Count;
            foreach (var g in groups.OfType<Dictionary<string, object>>().ToList())
            {
                object list;
                var entries = g.TryGetValue("hooks", out list) ? list as ArrayList : null;
                if (entries == null) continue;
                var ours = entries.Cast<object>().Where(IsOurs).ToList();
                if (ours.Count == 0) continue;
                hadOurs = true;
                foreach (object h in ours) entries.Remove(h);
                if (entries.Count == 0) groups.Remove(g); // keep the group if the user put a hook of their own in it
            }
            if (groups.Count == 0 && before > 0) hooks.Remove(name);
        }
        if (install)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName.Replace('\\', '/');
            foreach (string name in Events)
            {
                if (!hooks.ContainsKey(name)) hooks[name] = new ArrayList();
                var groups = hooks[name] as ArrayList;
                if (groups == null) return Fail("hooks." + name + " in " + path + " is not a list, so nothing was changed.");
                groups.Add(new Dictionary<string, object> { { "hooks", new ArrayList { new Dictionary<string, object> {
                    // args makes Claude Code start the exe directly. A plain command line needs Git Bash: PowerShell can't parse it.
                    { "type", "command" }, { "command", exe }, { "args", new ArrayList { "hook" } }, { "timeout", 8 } } } } });
            }
        }
        if (hooks.Count > 0) settings["hooks"] = hooks; else settings.Remove("hooks");

        Directory.CreateDirectory(folder);
        if (File.Exists(path) && !hadOurs) File.Copy(path, path + ".before-reels.bak", true); // never replace a clean backup with a hooked one
        var text = new StringBuilder();
        Pretty(text, settings, "", json);
        string temp = path + ".reels.tmp";
        File.WriteAllText(temp, text + "\n", new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        Program.Print((install ? "Hooks added to " : "Hooks removed from ") + path + "\n");
        return 0;
    }

    static int Fail(string why) { Program.Print(why + "\n"); return 1; }

    static bool IsOurs(object hook)
    {
        var h = hook as Dictionary<string, object>;
        object command;
        if (h == null || !h.TryGetValue("command", out command) || !(command is string)) return false;
        string c = (string)command; // v1.0.0 wrote "...reels.exe" hook, later versions keep "hook" in args
        return c.EndsWith("/reels.exe\" hook") || (h.ContainsKey("args") && c.EndsWith("/reels.exe"));
    }

    static void Pretty(StringBuilder o, object v, string indent, JavaScriptSerializer json)
    {
        var map = v as Dictionary<string, object>;
        var list = v as ArrayList;
        string inner = indent + "  ";
        if (map != null && map.Count > 0)
        {
            o.Append("{\n");
            int i = 0;
            foreach (var p in map)
            {
                o.Append(inner).Append(Quote(p.Key)).Append(": ");
                Pretty(o, p.Value, inner, json);
                o.Append(++i < map.Count ? ",\n" : "\n");
            }
            o.Append(indent).Append("}");
        }
        else if (list != null && list.Count > 0)
        {
            o.Append("[\n");
            for (int i = 0; i < list.Count; i++)
            {
                o.Append(inner);
                Pretty(o, list[i], inner, json);
                o.Append(i + 1 < list.Count ? ",\n" : "\n");
            }
            o.Append(indent).Append("]");
        }
        else if (v is string) o.Append(Quote((string)v));
        else o.Append(json.Serialize(v));
    }

    static string Quote(string s)
    {
        var o = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') o.Append('\\').Append(c);
            else if (c == '\n') o.Append("\\n");
            else if (c == '\r') o.Append("\\r");
            else if (c == '\t') o.Append("\\t");
            else if (c < ' ' || char.IsSurrogate(c)) o.Append("\\u").Append(((int)c).ToString("x4"));
            else o.Append(c);
        }
        return o.Append('"').ToString();
    }
}

static class Client
{
    public static readonly string Name = PipeName();
    static string PipeName()
    {
        using (var sha = SHA256.Create())
        {
            byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(Program.Home.TrimEnd('\\', '/').ToLowerInvariant()));
            return "claude-reels-" + BitConverter.ToString(h, 0, 8).Replace("-", "");
        }
    }

    // NamedPipeClientStream.Connect spins for the whole timeout, so look for the pipe first.
    static bool Exists() { return Native.WaitNamedPipe(@"\\.\pipe\" + Name, 1) || Marshal.GetLastWin32Error() != 2; }

    /// Returns null if no daemon answered.
    public static string Send(string message, int timeoutMs)
    {
        if (!Exists()) return null;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut))
            {
                pipe.Connect(timeoutMs);
                var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var r = new StreamReader(pipe, Encoding.UTF8);
                w.WriteLine(message.Replace("\r", " ").Replace("\n", " "));
                return r.ReadLine();
            }
        }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
    }

    public static void Stop()
    {
        if (Send("quit", 1000) == null) return;
        var clock = Stopwatch.StartNew(); // a window still loading is closed first, so this can take a moment
        while (Exists() && clock.ElapsedMilliseconds < 10000) Thread.Sleep(50);
        Thread.Sleep(100);
    }

    public static void SendStarting(string message)
    {
        if (Send(message, 500) != null) return;
        // UseShellExecute so the daemon does not inherit (and hold open) the hook's stdout.
        Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "daemon") {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Program.Home });
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 3000)
        {
            Thread.Sleep(25);
            if (Send(message, 200) != null) return;
        }
        Log.Write("ERROR daemon did not start");
    }
}

class Config
{
    public string[] sites = { "https://www.instagram.com/reels/", "https://x.com/", "https://www.youtube.com/shorts" };
    public double delaySeconds = 10;
    public double minShowSeconds = 3;
    public double maxMinutes = 10;
    public int width = 460;
    public string browser = "auto"; // auto, brave, chrome, edge, vivaldi, or a full path to a Chromium browser
    public string[] apps = { // programs Claude Code runs in; reels only open if one of these is in front
        "claude", "WindowsTerminal", "Code", "Code - Insiders", "Cursor", "Windsurf", "wezterm-gui", "alacritty",
        "mintty", "Hyper", "Tabby", "conhost", "powershell", "pwsh", "cmd" };

    static readonly string[,] Browsers = {
        { "brave", @"BraveSoftware\Brave-Browser\Application\brave.exe" },
        { "chrome", @"Google\Chrome\Application\chrome.exe" },
        { "edge", @"Microsoft\Edge\Application\msedge.exe" },
        { "vivaldi", @"Vivaldi\Application\vivaldi.exe" } };

    static string Find(string name)
    {
        for (int i = 0; i < Browsers.GetLength(0); i++)
        {
            if (Browsers[i, 0] != name) continue;
            foreach (string root in new[] { "ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA" })
            {
                string path = Path.Combine(Environment.GetEnvironmentVariable(root) ?? @"C:\", Browsers[i, 1]);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    /// Full path of the browser to use. "auto" is the default browser if it is Chromium-based, else the first one found.
    public string BrowserPath()
    {
        if (File.Exists(browser)) return browser;
        string choice = (browser ?? "auto").ToLowerInvariant();
        if (choice == "auto")
        {
            string id = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice", "ProgId", "") as string ?? "";
            choice = id.StartsWith("Brave") ? "brave" : id.StartsWith("Chrome") ? "chrome" : id.StartsWith("Vivaldi") ? "vivaldi" : "edge";
        }
        string found = Find(choice) ?? Find("edge") ?? Find("chrome") ?? Find("brave") ?? Find("vivaldi");
        if (found == null) throw new FileNotFoundException("no Chromium browser found, set \"browser\" in config.json");
        return found;
    }

    public static Config Load()
    {
        try
        {
            string path = Path.Combine(Program.Home, "config.json");
            if (File.Exists(path))
            {
                var c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(path));
                if (c != null && c.sites != null && c.sites.Length > 0) return c;
            }
        }
        catch (Exception e) { Log.Write("ERROR config.json, using defaults: " + e.Message); }
        return new Config();
    }
}

class Session
{
    public DateTime Start;
    public string Transcript;
    public long Offset;
}

static class Daemon
{
    static readonly object Gate = new object();
    static readonly AutoResetEvent Wake = new AutoResetEvent(false);
    static readonly Dictionary<string, Session> Sessions = new Dictionary<string, Session>();
    static Config config = Config.Load();
    static string window = "none"; // none, opening, open
    static DateTime since;         // when the current window state began
    static DateTime lastUsed = DateTime.UtcNow;
    static DateTime lastTranscriptCheck;
    static IWindow view;
    static bool quit;

    public static void Run()
    {
        bool mine;
        using (var mutex = new Mutex(true, Client.Name, out mine))
        {
            if (!mine) return;
            if (Program.Fake) view = new FakeWindow(); else view = new BrowserWindow();
            new Thread(Serve) { IsBackground = true }.Start();
            while (true)
            {
                bool busy;
                lock (Gate)
                {
                    try { Tick(); }
                    catch (Exception e) { Log.Write("ERROR tick: " + e.Message); }
                    if (quit && window != "opening") break; // a window still loading must be closed first
                    busy = Sessions.Count > 0 || window != "none";
                    if (!busy && (DateTime.UtcNow - lastUsed).TotalMinutes > 240) break;
                }
                Wake.WaitOne(busy ? 100 : 60000);
            }
            Thread.Sleep(50); // let the reply to "quit" go out
        }
    }

    static void Serve()
    {
        // One pipe for the daemon's whole life: recreating it per message leaves a gap where a "done" gets lost.
        using (var pipe = new NamedPipeServerStream(Client.Name, PipeDirection.InOut, 1))
        {
            while (true)
            {
                try
                {
                    pipe.WaitForConnection();
                    var r = new StreamReader(pipe, Encoding.UTF8);
                    var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    string line = r.ReadLine();
                    if (line != null)
                    {
                        string reply;
                        lock (Gate) reply = Handle(line.Split('\t'));
                        w.WriteLine(reply);
                        pipe.WaitForPipeDrain();
                    }
                }
                catch (IOException) { }
                catch (Exception e) { Log.Write("ERROR pipe: " + e.Message); Thread.Sleep(100); }
                try { pipe.Disconnect(); } catch { }
                Wake.Set();
            }
        }
    }

    static string Handle(string[] m)
    {
        if (m[0] == "status")
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
                { "running", true }, { "off", File.Exists(Program.OffFlag) }, { "window", window }, { "sessions", Sessions.Count } });
        lastUsed = DateTime.UtcNow;
        switch (m[0])
        {
            case "start":
                quit = false;
                config = Config.Load();
                var s = new Session { Start = DateTime.UtcNow, Transcript = m.Length > 3 ? m[3] : "" };
                try { if (s.Transcript != "") s.Offset = new FileInfo(s.Transcript).Length; } catch { }
                Sessions[m[1]] = s;
                view.Claude = new IntPtr(long.Parse(m[2]));
                break;
            case "done": Sessions.Remove(m[1]); break;
            case "clear": Sessions.Clear(); if (window == "open") Close("switched off"); break;
            case "quit": Sessions.Clear(); if (window == "open") Close("stopped"); quit = true; break;
        }
        return "ok";
    }

    static void Tick()
    {
        DateTime now = DateTime.UtcNow;
        double max = config.maxMinutes * 60;

        if ((now - lastTranscriptCheck).TotalSeconds >= 1)
        {
            lastTranscriptCheck = now;
            foreach (string id in Sessions.Where(p => Interrupted(p.Value)).Select(p => p.Key).ToList()) Sessions.Remove(id);
        }

        if (window == "opening")
        {
            if (view.Found()) { window = "open"; since = now; }
            else if ((now - since).TotalSeconds > 60) // long, so a slow browser start is not left orphaned
            {
                Log.Write("ERROR the window never showed up");
                window = "none";
                Sessions.Clear();
            }
        }
        if (window == "open")
        {
            double shown = (now - since).TotalSeconds;
            if (quit) Close("stopped");
            else if (view.ClosedByUser())
            {
                Log.Write("CLOSE by hand");
                window = "none";
                Sessions.Clear(); // stay closed until a new prompt
            }
            else if (shown >= max) { Sessions.Clear(); Close("time limit"); }
            else if (Sessions.Count == 0 && shown >= config.minShowSeconds) Close("all done");
        }
        else if (window == "none")
        {
            if (Sessions.Values.Any(s => (now - s.Start).TotalSeconds >= config.delaySeconds))
            {
                string site = NextSite();
                Log.Write("OPEN " + site);
                try { view.Open(site, config); }
                catch { Sessions.Clear(); throw; } // don't retry until the next prompt
                window = "opening";
                since = DateTime.UtcNow;
            }
        }
    }

    static void Close(string reason)
    {
        Log.Write("CLOSE " + reason);
        view.Close();
        window = "none";
    }

    static string NextSite()
    {
        string path = Path.Combine(Program.Home, "next.txt");
        int i = 0;
        try { int.TryParse(File.ReadAllText(path), out i); } catch { }
        i = Math.Abs(i) % config.sites.Length;
        try { File.WriteAllText(path, ((i + 1) % config.sites.Length).ToString()); } catch { }
        return config.sites[i];
    }

    // Pressing stop in Claude fires no Stop hook, but it does write this line to the transcript.
    static bool Interrupted(Session s)
    {
        if (s.Transcript == "") return false;
        try
        {
            using (var f = new FileStream(s.Transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (f.Length <= s.Offset) return false;
                f.Seek(s.Offset, SeekOrigin.Begin);
                var buffer = new byte[Math.Min(f.Length - s.Offset, 4000000)];
                int n = f.Read(buffer, 0, buffer.Length);
                // Only move past whole lines, so a half-written line is read again next time.
                int end = Array.LastIndexOf(buffer, (byte)10, n - 1) + 1;
                if (end == 0) { if (n == 4000000) s.Offset += n; return false; }
                s.Offset += end;
                return Encoding.UTF8.GetString(buffer, 0, end).Contains("\"text\":\"[Request interrupted by user");
            }
        }
        catch { return false; }
    }
}

interface IWindow
{
    IntPtr Claude { get; set; }
    void Open(string site, Config config);
    bool Found();
    bool ClosedByUser();
    void Close();
}

class FakeWindow : IWindow
{
    public IntPtr Claude { get; set; }
    public void Open(string site, Config config) { }
    public bool Found() { return true; }
    public bool ClosedByUser()
    {
        string p = Path.Combine(Program.Home, "closed-by-user");
        if (!File.Exists(p)) return false;
        File.Delete(p);
        return true;
    }
    public void Close() { }
}

class BrowserWindow : IWindow
{
    public IntPtr Claude { get; set; }
    IntPtr hwnd, previous;
    uint pid;
    string process;
    int width;
    HashSet<IntPtr> before;
    string siteName;
    DateTime opened;

    public void Open(string site, Config config)
    {
        string exe = config.BrowserPath();
        process = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        width = config.width;
        opened = DateTime.UtcNow;
        string[] host = new Uri(site).Host.Split('.');
        siteName = host.Length > 1 ? host[host.Length - 2] : host[0];
        before = new HashSet<IntPtr>(Native.Windows());
        previous = Native.GetForegroundWindow();
        hwnd = IntPtr.Zero;
        Native.RECT r = Target(width);
        // --app opens in the normal, logged-in profile but without tabs or an address bar.
        Process.Start(new ProcessStartInfo(exe, string.Format(
            "--app=\"{0}\" --window-position={1},{2} --window-size={3},{4}",
            site, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)) { UseShellExecute = false });
    }

    public bool Found()
    {
        foreach (IntPtr h in Native.Windows())
        {
            if (before.Contains(h) || Native.ClassName(h) != "Chrome_WidgetWin_1") continue;
            string title = Native.Title(h);
            // Normal browser windows end in the browser's name; app windows don't. Never grab one of the user's own.
            // (Edge hides a zero-width space in its name, hence the \W+.)
            if (title == "" || Regex.IsMatch(title, @"- (Brave|Google Chrome|Chromium|Vivaldi|Microsoft\W+Edge)")) continue;
            if (Native.IsToolWindow(h) || Regex.IsMatch(title, "^picture.in.picture$", RegexOptions.IgnoreCase)) continue;
            // Prefer a title naming the site; accept another one only if nothing better shows up.
            if (title.IndexOf(siteName, StringComparison.OrdinalIgnoreCase) < 0 && (DateTime.UtcNow - opened).TotalSeconds < 5) continue;
            uint owner;
            if (Native.ProcessName(h, out owner) != process) continue;
            hwnd = h;
            pid = owner;
            Native.RECT r = Target(width);
            // Twice: crossing to a screen with different scaling makes the browser resize itself once.
            for (int i = 0; i < 2; i++)
                Native.SetWindowPos(h, new IntPtr(-1), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, 0x0010 | 0x0040 | 0x4000); // no activate, show, async
            // Hand focus back so typing elsewhere is not interrupted. The mouse wheel still scrolls it.
            if (Native.GetForegroundWindow() == h) Native.Focus(previous);
            return true;
        }
        return false;
    }

    bool Alive()
    {
        uint owner;
        if (!Native.IsWindow(hwnd)) return false;
        Native.GetWindowThreadProcessId(hwnd, out owner);
        return owner == pid; // window handles get reused
    }

    public bool ClosedByUser() { return !Alive(); }

    public void Close()
    {
        if (!Alive()) return;
        bool focused = Native.GetForegroundWindow() == hwnd;
        Native.PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
        if (focused) Native.Focus(Claude);
    }

    // Right-hand edge of the screen Claude is on.
    Native.RECT Target(int logicalWidth)
    {
        IntPtr monitor = Native.MonitorFromWindow(Claude, 2);
        var info = new Native.MONITORINFO { Size = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
        Native.GetMonitorInfo(monitor, ref info);
        uint dx = 96, dy;
        try { Native.GetDpiForMonitor(monitor, 0, out dx, out dy); } catch { }
        Native.RECT r = info.Work;
        r.Left = Math.Max(r.Left, r.Right - (int)(logicalWidth * dx / 96.0));
        return r;
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int Size; public RECT Monitor; public RECT Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint Size; public uint Time; }
    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    public static bool IsToolWindow(IntPtr h) { return (GetWindowLong(h, -20) & 0x80) != 0; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO i);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr m, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool WaitNamedPipe(string name, uint ms);

    static Native() { try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } }

    public static List<IntPtr> Windows()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => { if (IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static string Title(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
    public static string ClassName(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }

    public static string ProcessName(IntPtr h, out uint pid)
    {
        GetWindowThreadProcessId(h, out pid);
        try { using (Process p = Process.GetProcessById((int)pid)) return p.ProcessName.ToLowerInvariant(); }
        catch { return ""; }
    }

    public static void Focus(IntPtr h)
    {
        if (!IsWindow(h)) return;
        uint ignore, me = GetCurrentThreadId(), front = GetWindowThreadProcessId(GetForegroundWindow(), out ignore);
        bool attached = front != 0 && front != me && AttachThreadInput(me, front, true);
        SetForegroundWindow(h);
        if (attached) AttachThreadInput(me, front, false);
    }

    static bool IsClaude(IntPtr h) { uint pid; return ProcessName(h, out pid) == "claude"; }

    /// Claude's window if it is in front and the PC was touched in the last 30 seconds, else -1.
    /// Keeps scheduled jobs and prompts sent from the phone from opening reels.
    public static long ClaudeInFront(string[] apps)
    {
        string pretend = Environment.GetEnvironmentVariable("REELS_PRESENT"); // tests only
        if (Program.Fake) return pretend == "1" ? 0 : -1;
        uint pid;
        if (pretend == "1") return Windows().FirstOrDefault(w => Title(w) != "" && IsClaude(w)).ToInt64();
        var i = new LASTINPUTINFO { Size = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
        if (!GetLastInputInfo(ref i) || unchecked((uint)Environment.TickCount - i.Time) > 30000) return -1;
        IntPtr h = GetForegroundWindow();
        string front = ProcessName(h, out pid);
        return apps.Any(a => string.Equals(a, front, StringComparison.OrdinalIgnoreCase)) ? h.ToInt64() : -1;
    }
}
