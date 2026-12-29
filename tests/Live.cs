// Plays both mstsc and ntfy on this PC against the real claude-notifier-plugin.exe. Run bin\live.exe after build.ps1;
// it takes about a minute and a half and leaves nothing in the registry.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NotifierPlugin;

// What mstsc is to the plugin: the channel manager, the listener and the channel.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public class FakeMstsc : IWTSVirtualChannelManager, IWTSListener, IWTSVirtualChannel
{
    public readonly BlockingCollection<string> Written = new BlockingCollection<string>();
    public string ChannelName;
    public IWTSListenerCallback Callback;

    public int CreateListener(string name, uint flags, IWTSListenerCallback callback, out IWTSListener listener)
    {
        ChannelName = name;
        Callback = callback;
        listener = this;
        return 0;
    }

    public int GetConfiguration(out object propertyBag)
    {
        propertyBag = null;
        return unchecked((int)0x80004001);      // E_NOTIMPL
    }

    public int Write(uint size, IntPtr buffer, IntPtr reserved)
    {
        byte[] data = new byte[size];
        Marshal.Copy(buffer, data, 0, data.Length);
        Written.Add(Encoding.UTF8.GetString(data));     // a BOM would stay in the text and fail the compare
        return 0;
    }

    public int Close() { return 0; }
}

// What the plugin takes for the window of mstsc: off the screen, never active, not in the taskbar.
class TitleWindow : Form
{
    public TitleWindow()
    {
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-20000, -20000);
        Size = new System.Drawing.Size(200, 100);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    // A tool window has no taskbar button. ShowInTaskbar = false would give it an owner instead, and
    // an owned window is not the main window of its process.
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x80 | 0x08000000;         // WS_EX_TOOLWINDOW, WS_EX_NOACTIVATE
            return p;
        }
    }

    // On a thread of its own, which pumps its messages.
    public static TitleWindow Open(string title)
    {
        TitleWindow window = null;
        ManualResetEventSlim shown = new ManualResetEventSlim();
        Thread thread = new Thread(() =>
        {
            window = new TitleWindow { Text = title };
            window.Shown += (s, e) => shown.Set();
            Application.Run(window);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!shown.Wait(10000)) throw new Exception("FAIL the test window did not open");
        return window;
    }

    public void Retitle(string title) { Invoke(new Action(() => Text = title)); }

    public void Shut() { if (!IsDisposed) Invoke(new Action(Close)); }
}

static class Live
{
    const string Server = "http://localhost:18766";
    const string AddInKey = @"Software\Microsoft\Terminal Server Client\Default\AddIns\ClaudeNotifier";
    const string ClsidKey = @"Software\Classes\CLSID\{8B33E0A8-DA17-4AD2-A957-F709E39049F8}";
    const string SettingsKey = @"Software\claude-notifier-plugin";
    static readonly string[] Keys = { AddInKey, ClsidKey, SettingsKey };
    const string Project = "\u043f\u0440\u043e\u0435\u043a\u0442";
    const string Text = "\u043f\u0440\u0438\u0432\u0435\u0442";

    static readonly string Exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "claude-notifier-plugin.exe");
    static readonly BlockingCollection<string> posts = new BlockingCollection<string>();    // "path title: text"
    static readonly string FormatFile = Path.Combine(Path.GetDirectoryName(Exe), "claude-notifier-plugin.json");
    static volatile string tags, markdown, priority;                    // headers of the last post
    static volatile int status = 200;
    static volatile int hold;                   // how long ntfy sits on a post before answering, in ms
    static int skipped;
    static TitleWindow window;

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object instance);

    [MTAThread]
    static int Main()
    {
        if (Exists(AddInKey))
        {
            Console.WriteLine("FAIL the plugin is already registered for this user; nothing was touched");
            return 1;
        }
        DateTime start = DateTime.Now.AddSeconds(-1);
        HttpListener http = new HttpListener();
        http.Prefixes.Add(Server + "/");
        http.Start();                           // may fail, so before the user's file is touched
        string format = File.Exists(FormatFile) ? File.ReadAllText(FormatFile) : null;     // of the user
        File.Delete(FormatFile);
        new Thread(() => Serve(http)) { IsBackground = true }.Start();
        try
        {
            Checks(start);
            Console.WriteLine(skipped == 0 ? "all passed" : "passed, " + skipped + " skipped");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            return 1;
        }
        finally
        {
            Cleanup(start);
            http.Close();
            File.Delete(FormatFile);
            if (format != null) File.WriteAllText(FormatFile, format);
        }
    }

    static void Checks(DateTime start)
    {
        File.WriteAllText(FormatFile, "{");
        int code = Run("register test " + Server, 5);       // ends in a message box
        string post = NextPost(0);
        Check("1 register leaves a broken file alone",
            code == -1 && post == null && File.ReadAllText(FormatFile) == "{" && !Exists(AddInKey), "exit " + code + ", " + post);
        File.Delete(FormatFile);
        code = Run("register", 5);
        Check("1 register needs a topic", code == -1 && !Exists(AddInKey), "exit " + code);

        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsKey)) key.SetValue("Topic", "old");
        code = Run("register first " + Server);
        post = NextPost(5);
        Check("1 register posts the test message", code == 0 && post == "/first Claude notifier: notifier installed", "exit " + code + ", " + post);
        Check("1 register removes the old settings", !Exists(SettingsKey), "the key is still there");
        code = Run("register test");
        post = NextPost(5);
        Check("1 register keeps the server", code == 0 && post == "/test Claude notifier: notifier installed", "exit " + code + ", " + post);
        string before = File.ReadAllText(FormatFile);
        code = Run("register");
        post = NextPost(5);
        Check("1 register alone uses the file", code == 0 && post == "/test Claude notifier: notifier installed" &&
            File.ReadAllText(FormatFile) == before, "exit " + code + ", " + post);

        // From an older version, with a change of the user; COM starts the plugin below.
        string written, format = File.ReadAllText(FormatFile);
        File.WriteAllText(FormatFile, format.Replace("\"length\": 1000, ", "").Replace("needs permission", "asks"));

        Guid clsid = new Guid("8B33E0A8-DA17-4AD2-A957-F709E39049F8");
        Guid iid = typeof(IWTSPlugin).GUID;
        object instance = null;
        int hr = Within(150, () => CoCreateInstance(ref clsid, IntPtr.Zero, 4 /* CLSCTX_LOCAL_SERVER */, ref iid, out instance));
        Check("2 COM starts the plugin", hr == 0, "0x" + hr.ToString("X8"));
        IWTSPlugin plugin = (IWTSPlugin)instance;
        List<Process> servers = Started(start);
        Check("2 it runs in its own process", servers.Count == 1, servers.Count + " processes");

        written = File.ReadAllText(FormatFile);
        Check("2 it adds missing settings to claude-notifier-plugin.json", written == format.Replace("needs permission", "asks"), written);
        File.Delete(FormatFile);                // the plugin knows the topic since its start

        FakeMstsc mstsc = new FakeMstsc();
        hr = Within(10, () => plugin.Initialize(mstsc));
        Check("2 it listens on claude-notifier", hr == 0 && mstsc.ChannelName == "claude-notifier" && mstsc.Callback != null,
            "0x" + hr.ToString("X8") + ", " + mstsc.ChannelName);

        bool accept = false;
        IWTSVirtualChannelCallback channel = null;
        hr = Within(10, () => mstsc.Callback.OnNewChannelConnection(mstsc, null, out accept, out channel));
        Check("3 it accepts the channel", hr == 0 && accept && channel != null, "0x" + hr.ToString("X8"));
        // No name from the remote PC, and none in the window title yet.
        window = TitleWindow.Open("Remote Desktop Connection");
        Send(channel, "hello\t1\tsender\t");
        Send(channel, "beat");
        written = NextWrite(mstsc, 5);
        Check("3 it answers a beat", written == "beat", written);
        window.Retitle("office - 10.0.0.1:3389 - Remote Desktop Connection");

        Send(channel, "alert\tfirst\t" + Project + "\tpermission\t" + Text);
        post = NextPost(5);
        Check("4 an alert is posted with the connection's name", post == "/test office / " + Project + ": needs permission\n" + Text, post);
        Check("4 with an emoji, and not as Markdown", tags == "lock" && markdown == null, tags + ", " + markdown);
        written = NextWrite(mstsc, 5);
        Check("4 then it is acknowledged", written == "ack\tfirst", written);

        Send(channel, "alert\tlines\tqt5\tfinished\tDone:\u2028- **a**");
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("4 a reply is posted as Markdown with its line breaks",
            post == "/test office / qt5: finished\nDone:\n- **a**" && markdown == "yes" && written == "ack\tlines", post + ", " + markdown);

        File.WriteAllText(FormatFile, "{\"finished\":{\"words\":\"is done\",\"priority\":5}}");
        Send(channel, "alert\tformat\tqt5\tfinished\tDone");
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("4 a change in claude-notifier-plugin.json is used from the next post",
            post == "/test office / qt5: is done\nDone" && priority == "5" && written == "ack\tformat", post + ", " + priority);
        File.WriteAllText(FormatFile, "{\"finished\":{\"send\":false}}");
        Send(channel, "alert\toff\tqt5\tfinished\tDone");
        written = NextWrite(mstsc, 5);
        post = NextPost(1);
        Check("4 a kind that is turned off is only acknowledged", post == null && written == "ack\toff", post + ", " + written);
        File.Delete(FormatFile);

        string words = string.Join(" ", Enumerable.Repeat("\u0441\u043b\u043e\u0432\u043e", 300));    // over 3000 bytes
        File.WriteAllText(FormatFile, "{\"finished\":{\"length\":1600}}");
        Send(channel, "alert\tlong\tqt5\tfinished\t" + words.Substring(0, 1700));
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("4 a long text is cut where claude-notifier-plugin.json says",
            post.Length > 1500 && post.EndsWith("\u043e\u2026") && written == "ack\tlong", post.Length + " characters, " + written);
        File.Delete(FormatFile);

        SetTopic("other");
        Send(channel, "alert\tmoved\tqt5\tfinished\t");
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("4 a changed topic is used from the next post",
            post == "/other office / qt5: finished" && written == "ack\tmoved", post + ", " + written);
        SetTopic("test");
        Send(channel, "alert\tagain\tqt5\tfinished\t");
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        File.Delete(FormatFile);                // from here on the plugin has to remember the topic
        Check("4 and so is the next change", post == "/test office / qt5: finished" && written == "ack\tagain", post + ", " + written);

        hold = 5000;
        Send(channel, "alert\tslow\tqt5\tquestion\t");
        post = NextPost(5);
        Send(channel, "beat");
        written = NextWrite(mstsc, 1);
        Check("4 a beat is answered while a post is under way",
            post == "/test office / qt5: has a question" && written == "beat", post + ", " + written);
        written = NextWrite(mstsc, 10);
        Check("4 the slow post is acknowledged afterwards", written == "ack\tslow", written);
        hold = 0;

        status = 500;
        Send(channel, "alert\tsecond\tqt5\tfinished\t");
        post = NextPost(5);
        written = NextWrite(mstsc, 3);
        Check("5 a refused post gives no ack", post == "/test office / qt5: finished" && written == null, post + ", " + written);
        status = 200;
        window.Shut();                          // the name that was read stays
        Send(channel, "alert\tsecond\tqt5\tfinished\t");
        Stopwatch silence = Stopwatch.StartNew();
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("5 the same alert again is posted and acknowledged",
            post == "/test office / qt5: finished" && written == "ack\tsecond", post + ", " + written);

        post = NextPost(75);
        double seconds = silence.Elapsed.TotalSeconds;
        Check("6 silence is reported after a minute", post == "/test office: signal lost" && seconds > 55,
            post + " after " + (int)seconds + " s");

        if (Process.GetProcessesByName("mstsc").Length > 0)
        {
            Console.WriteLine("skip 7 a real mstsc is running, so the plugin has to stay");
            skipped++;
            End(servers[0]);                    // or COM would hand it out again below
        }
        else
            Check("7 it ends by itself", servers[0].WaitForExit(70000), "still running");

        File.WriteAllText(FormatFile, "{");
        hr = Within(150, () => CoCreateInstance(ref clsid, IntPtr.Zero, 4 /* CLSCTX_LOCAL_SERVER */, ref iid, out instance));
        Check("8 COM starts the plugin with a broken file", hr == 0, "0x" + hr.ToString("X8"));
        plugin = (IWTSPlugin)instance;
        mstsc = new FakeMstsc();
        hr = Within(10, () => plugin.Initialize(mstsc));
        if (hr == 0) hr = Within(10, () => mstsc.Callback.OnNewChannelConnection(mstsc, null, out accept, out channel));
        Check("8 it accepts the channel", hr == 0 && accept && channel != null, "0x" + hr.ToString("X8"));
        Send(channel, "hello\t1\tsender\toffice");
        Send(channel, "alert\tbroken\tqt5\tfinished\t");
        post = NextPost(3);
        written = NextWrite(mstsc, 0);
        Check("8 nothing is posted or confirmed", post == null && written == null, post + ", " + written);
        SetTopic("test");
        Send(channel, "alert\tbroken\tqt5\tfinished\t");
        post = NextPost(5);
        written = NextWrite(mstsc, 5);
        Check("8 once the file is corrected, the message goes out",
            post == "/test office / qt5: finished" && written == "ack\tbroken", post + ", " + written);
        foreach (Process p in Started(start)) End(p);

        before = File.ReadAllText(FormatFile);
        code = Run("unregister");
        Check("9 unregister removes the registry keys", code == 0 && !Keys.Any(Exists),
            "exit " + code + ", left: " + string.Join(", ", Keys.Where(Exists)));
        Check("9 unregister leaves claude-notifier-plugin.json", File.Exists(FormatFile) && File.ReadAllText(FormatFile) == before, "changed or gone");
    }

    static void SetTopic(string topic)
    {
        File.WriteAllText(FormatFile, "{\"topic\":\"" + topic + "\",\"server\":\"" + Server + "\"}");
    }

    static void End(Process p)
    {
        try { p.Kill(); }
        catch (InvalidOperationException) { }   // it has ended by itself
        p.WaitForExit(5000);
    }

    static void Cleanup(DateTime start)
    {
        try { if (window != null) window.Shut(); }
        catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        try { Run("unregister"); }
        catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        foreach (string key in Keys.Where(Exists))
        {
            Console.WriteLine("cleanup: unregister left " + key);
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }
        foreach (Process p in Started(start))
        {
            Console.WriteLine("cleanup: ending claude-notifier-plugin.exe " + p.Id);
            try { p.Kill(); p.WaitForExit(5000); }
            catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        }
    }

    static void Check(string name, bool ok, string got)
    {
        if (!ok) throw new Exception("FAIL " + name + " (got: " + got + ")");
        Console.WriteLine("ok   " + name);
    }

    static bool Exists(string path)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path)) return key != null;
    }

    // The exit code of claude-notifier-plugin.exe, or -1 if it has to be ended because a message box keeps it open.
    static int Run(string arguments, int seconds = 30)
    {
        using (Process p = Process.Start(new ProcessStartInfo(Exe, arguments) { UseShellExecute = false }))
        {
            if (p.WaitForExit(seconds * 1000)) return p.ExitCode;
            p.Kill();
            p.WaitForExit(5000);
            return -1;
        }
    }

    // The processes of our claude-notifier-plugin.exe that began during this run.
    static List<Process> Started(DateTime start)
    {
        List<Process> found = new List<Process>();
        foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe)))
        {
            try
            {
                if (string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase) && p.StartTime >= start)
                    found.Add(p);
            }
            catch (Exception) { }               // gone, or not ours to look at
        }
        return found;
    }

    // A COM call into a hung plugin must not hang the test.
    static int Within(int seconds, Func<int> call)
    {
        int result = 0;
        Exception error = null;
        Thread thread = new Thread(() =>
        {
            try { result = call(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(seconds * 1000)) throw new Exception("FAIL a COM call took over " + seconds + " s");
        if (error != null) throw new Exception("FAIL a COM call threw " + error);
        return result;
    }

    static void Send(IWTSVirtualChannelCallback channel, string line)
    {
        byte[] data = Encoding.UTF8.GetBytes(line);
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            int hr = Within(10, () => channel.OnDataReceived((uint)data.Length, buffer));
            if (hr != 0) throw new Exception("FAIL OnDataReceived gave 0x" + hr.ToString("X8"));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static string NextPost(int seconds)
    {
        string post;
        return posts.TryTake(out post, seconds * 1000) ? post : null;
    }

    static string NextWrite(FakeMstsc mstsc, int seconds)
    {
        string line;
        return mstsc.Written.TryTake(out line, seconds * 1000) ? line : null;
    }

    // ntfy: records every post and answers with the current status.
    static void Serve(HttpListener http)
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = http.GetContext();
                MemoryStream body = new MemoryStream();
                context.Request.InputStream.CopyTo(body);
                int code = status;                      // before the test hears of the post
                tags = context.Request.Headers["Tags"];
                markdown = context.Request.Headers["Markdown"];
                priority = context.Request.Headers["Priority"];
                // "=?UTF-8?B?...?="
                string title = Encoding.UTF8.GetString(Convert.FromBase64String(context.Request.Headers["Title"].Split('?')[3]));
                posts.Add(context.Request.Url.AbsolutePath + " " + title + (title.Contains(": ") ? "\n" : ": ") +
                    Encoding.UTF8.GetString(body.ToArray()));
                Thread.Sleep(hold);
                context.Response.StatusCode = code;
                context.Response.Close();
            }
        }
        catch (Exception) { }                   // the listener was closed
    }
}
