// The main PC side of the Claude notifier: turns lines from the RDP channel into phone messages.
// mstsc starts plugin.exe through COM when it connects. By hand:
//   plugin.exe register <topic> [server]
//   plugin.exe unregister
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NotifierPlugin
{
    // The COM interfaces of the RDP client, from tsvirtualchannels.h.
    [ComImport, ComVisible(true), Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IClassFactory
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
    }

    [ComImport, ComVisible(true), Guid("A1230201-1439-4E62-A414-190D0AC3D40E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSPlugin
    {
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannelManager manager);
        [PreserveSig] int Connected();
        [PreserveSig] int Disconnected(uint code);
        [PreserveSig] int Terminated();
    }

    [ComImport, ComVisible(true), Guid("A1230205-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelManager
    {
        [PreserveSig] int CreateListener(
            [MarshalAs(UnmanagedType.LPStr)] string channelName,
            uint flags,
            [MarshalAs(UnmanagedType.Interface)] IWTSListenerCallback callback,
            [MarshalAs(UnmanagedType.Interface)] out IWTSListener listener);
    }

    [ComImport, ComVisible(true), Guid("A1230206-9A39-4D58-8674-CDB4DFF4E73B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListener
    {
        [PreserveSig] int GetConfiguration([MarshalAs(UnmanagedType.Interface)] out object propertyBag);
    }

    [ComImport, ComVisible(true), Guid("A1230203-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListenerCallback
    {
        [PreserveSig] int OnNewChannelConnection(
            [MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannel channel,
            [MarshalAs(UnmanagedType.BStr)] string data,
            [MarshalAs(UnmanagedType.Bool)] out bool accept,
            [MarshalAs(UnmanagedType.Interface)] out IWTSVirtualChannelCallback callback);
    }

    [ComImport, ComVisible(true), Guid("A1230207-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannel
    {
        [PreserveSig] int Write(uint size, IntPtr buffer, IntPtr reserved);
        [PreserveSig] int Close();
    }

    [ComImport, ComVisible(true), Guid("A1230204-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelCallback
    {
        [PreserveSig] int OnDataReceived(uint size, IntPtr buffer);
        [PreserveSig] int OnClose();
    }

    // The writes of one channel on their way to mstsc, in order. It might not serve one made inside a
    // COM callback until the callback returns, so the callbacks only queue them. A thread of its own
    // writes: the main loop can sit in a post for longer than the notifier waits for a beat, and a
    // write that blocks must not hold up another channel. The thread ends when nothing is left to write.
    public class ReplyQueue
    {
        readonly Queue<Action> writes = new Queue<Action>();    // also the lock
        bool writing;                                           // a thread is at work on them

        public void Add(Action write)
        {
            lock (writes)
            {
                writes.Enqueue(write);
                if (writing) return;
                writing = true;
            }
            Thread writer = new Thread(Run) { IsBackground = true };
            writer.SetApartmentState(ApartmentState.MTA);
            writer.Start();
        }

        void Run()
        {
            while (true)
            {
                Action write;
                lock (writes)
                {
                    if (writes.Count == 0)
                    {
                        writing = false;
                        return;
                    }
                    write = writes.Dequeue();
                }
                // A channel that is gone needs no answer: the notifier asks again on the next one.
                try { write(); }
                catch (Exception) { }
            }
        }
    }

    // The name of the mstsc connection, from the title of its window.
    public static class Connection
    {
        [DllImport("rpcrt4.dll")] static extern int I_RpcBindingInqLocalClientPID(IntPtr binding, out uint pid);

        // The title is "<name> - <address> - Remote Desktop Connection", or without the name, and the
        // last part is localized. The name may hold " - " itself, so the parts are counted from the end.
        public static string NameOf(string windowTitle)
        {
            string[] parts = (windowTitle ?? "").Split(new[] { " - " }, StringSplitOptions.None);
            if (parts.Length < 2) return "";
            return string.Join(" - ", parts, 0, Math.Max(1, parts.Length - 2));
        }

        // The process that made the COM call being served; 0 if unknown.
        internal static int Caller()
        {
            try
            {
                uint pid;
                return I_RpcBindingInqLocalClientPID(IntPtr.Zero, out pid) == 0 ? (int)pid : 0;
            }
            catch (Exception) { return 0; }
        }

        // "" if unknown: no such process, no window yet, or no access to it.
        internal static string Of(int process)
        {
            if (process == 0) return "";
            try
            {
                using (Process p = Process.GetProcessById(process)) return NameOf(p.MainWindowTitle);
            }
            catch (Exception) { return ""; }
        }
    }

    // One per open channel.
    public class Link
    {
        readonly Action<string> reply;
        internal Sender Sender;                 // null until a hello arrived

        public Link(Action<string> reply) { this.reply = reply; }

        // The name of the mstsc connection; null or empty while unknown.
        public string Connection { get; set; }

        internal void Reply(string line)
        {
            // Whatever a reply does, the relay goes on.
            try { reply(line); }
            catch (Exception) { }
        }
    }

    // One remote PC, the same one across channels.
    class Sender
    {
        public string Name;                     // its own name, "" if it has none
        public Link Link;                       // the channel of its last hello
        public long Heard;
        public bool Lost;
        public bool Forgotten;                  // made room for another one: has to say hello again
    }

    // An alert waiting to be posted.
    class Alert
    {
        public string Id, Text;
        public Link Link;                       // where the ack goes: the channel that sent it last
    }

    // A message of the plugin itself.
    class Own
    {
        public string Text;
        public long Created, Due;
    }

    // What to do with each line and when. The time is passed in, in milliseconds.
    public class Relay
    {
        const long LostAfter = 60000, RetryAfter = 15000, DropAfter = 600000;
        const int NameLength = 40, TextLength = 200;
        const int IdLength = 64, MaxSenders = 32;

        static readonly Dictionary<string, string> Reasons = new Dictionary<string, string>
        {
            { "finished", "finished" },
            { "question", "has a question" },
            { "plan", "has a plan to approve" },
            { "permission", "needs permission" },
            { "input", "needs your input" },
            { "error", "stopped by an API error" },
            { "test", "test message" }
        };

        readonly Func<string, bool> post;
        readonly object gate = new object();    // never held while calling post or reply
        readonly Dictionary<string, Sender> senders = new Dictionary<string, Sender>();
        readonly Queue<Alert> alerts = new Queue<Alert>();
        readonly Dictionary<string, Alert> unposted = new Dictionary<string, Alert>();  // queued or being posted
        readonly HashSet<string> posted = new HashSet<string>();
        readonly Queue<Own> own = new Queue<Own>();

        public Relay(Func<string, bool> post) { this.post = post; }

        public bool Connected { get { lock (gate) return senders.Values.Any(s => !s.Lost); } }

        // Nothing left to post, and no "signal lost" still to come.
        public bool Idle { get { lock (gate) return unposted.Count == 0 && own.Count == 0 && senders.Values.All(s => s.Lost); } }

        public void Receive(Link link, string line, long now)
        {
            string[] f = (line ?? "").Split('\t');
            string answer = null;
            lock (gate)
            {
                if (f.Length == 4 && f[0] == "hello" && f[1] == "1" && IsId(f[2])) Hello(link, f[2], f[3]);
                Sender sender = link.Sender;
                if (sender == null || sender.Forgotten) return;

                sender.Heard = now;
                if (sender.Lost)
                {
                    sender.Lost = false;
                    Say(sender, "signal back", now);
                }

                if (line == "beat") answer = "beat";
                else if (f.Length == 5 && f[0] == "alert")
                    answer = Take(link, f[1], Clean(f[2], NameLength), f[3], Clean(f[4], TextLength));
            }
            if (answer != null) link.Reply(answer);
        }

        public void Tick(long now)
        {
            lock (gate)
            {
                DropOld(now);
                foreach (Sender s in senders.Values)
                {
                    if (s.Lost || now - s.Heard < LostAfter) continue;
                    s.Lost = true;
                    Say(s, "signal lost", now);
                }
            }
        }

        // Tries one post. False if none was ready.
        public bool Work(long now)
        {
            Own message = null;
            Alert alert = null;
            lock (gate)
            {
                DropOld(now);
                // Only the head of the own messages, so that "lost" and "back" stay in order.
                if (own.Count > 0 && own.Peek().Due <= now) message = own.Peek();
                else if (alerts.Count > 0) alert = alerts.Dequeue();
                else return false;
            }

            bool ok = post(message != null ? message.Text : alert.Text);

            Link link = null;
            lock (gate)
            {
                if (message != null)
                {
                    if (!ok) message.Due = now + RetryAfter;
                    else if (own.Count > 0 && own.Peek() == message) own.Dequeue();
                }
                else
                {
                    // A refused alert is forgotten: the notifier sends it again.
                    unposted.Remove(alert.Id);
                    if (ok)
                    {
                        posted.Add(alert.Id);
                        link = alert.Link;
                    }
                }
            }
            if (link != null) link.Reply("ack\t" + alert.Id);
            return true;
        }

        void Hello(Link link, string id, string name)
        {
            Sender sender;
            if (!senders.TryGetValue(id, out sender))
            {
                if (senders.Count >= MaxSenders && !ForgetLost()) return;
                senders[id] = sender = new Sender();
            }
            sender.Name = Clean(name, NameLength);
            sender.Link = link;
            link.Sender = sender;
        }

        // Forgets the longest silent of the senders already reported lost. False if there is none.
        bool ForgetLost()
        {
            var lost = senders.Where(s => s.Value.Lost).OrderBy(s => s.Value.Heard).Take(1).ToList();
            if (lost.Count == 0) return false;
            lost[0].Value.Forgotten = true;
            senders.Remove(lost[0].Key);
            return true;
        }

        static bool IsId(string id) { return id != "" && id.Length <= IdLength; }

        // Returns the answer to give at once, if any.
        string Take(Link link, string id, string project, string reason, string text)
        {
            string phrase;
            if (!IsId(id) || !Reasons.TryGetValue(reason, out phrase)) return null;
            if (posted.Contains(id)) return "ack\t" + id;

            Alert alert;
            if (unposted.TryGetValue(id, out alert))
            {
                alert.Link = link;
                return null;
            }
            string from = NameOf(link.Sender) + (project == "" ? "" : " / " + project);
            string message = from + ": " + phrase + (text == "" ? "" : "\n" + text);
            alert = new Alert { Id = id, Text = message, Link = link };
            unposted[id] = alert;
            alerts.Enqueue(alert);
            return null;
        }

        void Say(Sender sender, string what, long now)
        {
            own.Enqueue(new Own { Text = NameOf(sender) + ": " + what, Created = now, Due = now });
        }

        // The name a message starts with, as it is now.
        static string NameOf(Sender sender)
        {
            if (sender.Name != "") return sender.Name;
            string connection = Clean(sender.Link.Connection ?? "", NameLength);
            return connection == "" ? "remote" : connection;
        }

        // Own messages are queued as they are created, so the oldest is at the head.
        void DropOld(long now)
        {
            while (own.Count > 0 && now - own.Peek().Created >= DropAfter) own.Dequeue();
        }

        // Without control characters, at most max long, and never ending in half a surrogate pair.
        static string Clean(string value, int max)
        {
            string s = new string(value.Where(c => !char.IsControl(c)).ToArray());
            if (s.Length <= max) return s;
            return s.Substring(0, char.IsHighSurrogate(s[max - 1]) ? max - 1 : max);
        }
    }

    // COM makes one of these for each mstsc; they all share the relay.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class Plugin : IWTSPlugin, IWTSListenerCallback
    {
        readonly Relay relay;
        readonly Stopwatch clock;

        public Plugin(Relay relay, Stopwatch clock)
        {
            this.relay = relay;
            this.clock = clock;
        }

        public int Initialize(IWTSVirtualChannelManager manager)
        {
            try
            {
                IWTSListener listener;
                return manager.CreateListener("claude-notifier", 0, this, out listener);
            }
            catch (Exception) { return Com.Fail; }
        }

        public int Connected() { return Com.Ok; }
        public int Disconnected(uint code) { return Com.Ok; }
        public int Terminated() { return Com.Ok; }

        public int OnNewChannelConnection(IWTSVirtualChannel channel, string data, out bool accept,
            out IWTSVirtualChannelCallback callback)
        {
            accept = false;
            callback = null;
            try
            {
                // mstsc is the caller only during this call.
                callback = new ChannelCallback(channel, relay, clock, Connection.Caller());
                accept = true;
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class ChannelCallback : IWTSVirtualChannelCallback
    {
        readonly IWTSVirtualChannel channel;
        readonly Relay relay;
        readonly Stopwatch clock;
        readonly Link link;
        readonly ReplyQueue replies = new ReplyQueue();
        readonly int client;                    // the process of mstsc, 0 if unknown
        const uint MessageLimit = 1000;         // in bytes; no line of the notifier is as long

        public ChannelCallback(IWTSVirtualChannel channel, Relay relay, Stopwatch clock, int client)
        {
            this.channel = channel;
            this.relay = relay;
            this.clock = clock;
            this.client = client;
            link = new Link(line => replies.Add(() => Write(line)));
        }

        public int OnDataReceived(uint size, IntPtr buffer)
        {
            try
            {
                if (size > MessageLimit) return Com.Ok;
                byte[] data = new byte[size];
                Marshal.Copy(buffer, data, 0, data.Length);
                // Looked for until it is known, and outside the relay's lock.
                if (string.IsNullOrEmpty(link.Connection)) link.Connection = Connection.Of(client);
                relay.Receive(link, Encoding.UTF8.GetString(data), clock.ElapsedMilliseconds);
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }

        // The relay notices a lost sender by its silence.
        public int OnClose() { return Com.Ok; }

        void Write(string line)
        {
            byte[] data = Encoding.UTF8.GetBytes(line);
            IntPtr buffer = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, buffer, data.Length);
                channel.Write((uint)data.Length, buffer, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class Factory : IClassFactory
    {
        readonly Relay relay;
        readonly Stopwatch clock;

        public Factory(Relay relay, Stopwatch clock)
        {
            this.relay = relay;
            this.clock = clock;
        }

        public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
        {
            instance = IntPtr.Zero;
            try
            {
                if (outer != IntPtr.Zero) return unchecked((int)0x80040110);    // CLASS_E_NOAGGREGATION
                IntPtr unknown = Marshal.GetIUnknownForObject(new Plugin(relay, clock));
                try { return Marshal.QueryInterface(unknown, ref iid, out instance); }
                finally { Marshal.Release(unknown); }
            }
            catch (Exception) { return Com.Fail; }
        }

        public int LockServer(bool locked) { return Com.Ok; }
    }

    static class Com
    {
        public const int Ok = 0;
        public const int Fail = unchecked((int)0x80004005);     // E_FAIL

        [DllImport("ole32.dll")]
        public static extern int CoRegisterClassObject(ref Guid clsid,
            [MarshalAs(UnmanagedType.IUnknown)] object factory, int context, int flags, out int cookie);
        [DllImport("ole32.dll")] public static extern int CoResumeClassObjects();
        [DllImport("ole32.dll")] public static extern int CoSuspendClassObjects();
        [DllImport("ole32.dll")] public static extern int CoRevokeClassObject(int cookie);
    }

    static class Program
    {
        const string Clsid = "{8B33E0A8-DA17-4AD2-A957-F709E39049F8}";
        const string AddInKey = @"Software\Microsoft\Terminal Server Client\Default\AddIns\ClaudeNotifier";
        const string ClsidKey = @"Software\Classes\CLSID\" + Clsid;
        const string SettingsKey = @"Software\claude-notifier-plugin";

        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

        [MTAThread]
        static int Main(string[] args)
        {
            try
            {
                string command = args.Length == 0 ? "" : args[0];
                if (string.Equals(command, "-Embedding", StringComparison.OrdinalIgnoreCase))
                    return Quietly(Serve, Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-notifier-plugin.log"));
                if (command == "register" && (args.Length == 2 || args.Length == 3))
                    return Register(args[1], args.Length == 3 ? args[2] : "https://ntfy.sh");
                if (command == "unregister" && args.Length == 1) return Unregister();
                Show("Usage:\n  plugin.exe register <topic> [server]\n  plugin.exe unregister\n\n" +
                    "Once registered, mstsc starts the program by itself.");
            }
            catch (Exception e) { Show(e.Message); }
            return 1;
        }

        static void Show(string text) { MessageBox.Show(text, "Claude notifier"); }

        // For what mstsc started: nobody asked for a window, so an exception goes to the log instead.
        internal static int Quietly(Func<int> serve, string log)
        {
            try { return serve(); }
            catch (Exception e)
            {
                try { File.WriteAllText(log, DateTime.Now + "\r\n" + e); }
                catch (Exception) { }
                return 1;
            }
        }

        static int Register(string topic, string server)
        {
            if (!Regex.IsMatch(topic, @"^[-_A-Za-z0-9]{1,64}\z"))
            {
                Show("The topic must be 1 to 64 letters, digits, - or _.");
                return 1;
            }
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                key.SetValue("Topic", topic);
                key.SetValue("Server", server);
            }
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(ClsidKey + @"\LocalServer32"))
                key.SetValue(null, "\"" + Assembly.GetExecutingAssembly().Location + "\"");
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AddInKey))
                key.SetValue("Name", Clsid);

            if (Post(server, topic, "notifier installed")) return 0;
            Show("The plugin is registered, but the test message could not be sent to " + server + ".");
            return 1;
        }

        static int Unregister()
        {
            foreach (string key in new[] { AddInKey, ClsidKey, SettingsKey })
                Registry.CurrentUser.DeleteSubKeyTree(key, false);
            return 0;
        }

        // True once the server has accepted the message. Never throws.
        static bool Post(string server, string topic, string text)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(server.TrimEnd('/') + "/" + topic);
                request.Method = "POST";
                request.ContentType = "text/plain; charset=utf-8";
                request.Timeout = request.ReadWriteTimeout = 10000;
                request.AllowAutoRedirect = false;      // a followed redirect would lose the message
                byte[] body = Encoding.UTF8.GetBytes(text);
                request.ContentLength = body.Length;
                using (Stream stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (Exception) { return false; }
        }

        // Leaves both as they are unless both are there.
        static void ReadSettings(ref string topic, ref string server)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsKey))
            {
                if (key == null) return;
                string t = key.GetValue("Topic") as string, s = key.GetValue("Server") as string;
                if (t == null || s == null) return;
                topic = t;
                server = s;
            }
        }

        // Serves mstsc until there is none left and nothing more to tell the phone.
        static int Serve()
        {
            string topic = null, server = null;
            ReadSettings(ref topic, ref server);
            if (topic == null) return 1;

            Stopwatch clock = Stopwatch.StartNew();
            // Read again at each post, so that a later register counts while we still run. If that
            // fails, the values of before serve.
            Relay relay = new Relay(text =>
            {
                try { ReadSettings(ref topic, ref server); }
                catch (Exception) { }
                return Post(server, topic, text);
            });
            Guid clsid = new Guid(Clsid);
            int cookie;
            // local server, for many clients, suspended until resumed
            Marshal.ThrowExceptionForHR(Com.CoRegisterClassObject(ref clsid, new Factory(relay, clock), 4, 1 | 4, out cookie));
            Marshal.ThrowExceptionForHR(Com.CoResumeClassObjects());

            long look = 60000;                          // when to ask next whether we are still needed
            while (true)
            {
                Thread.Sleep(200);
                try
                {
                    relay.Tick(clock.ElapsedMilliseconds);
                    relay.Work(clock.ElapsedMilliseconds);
                    // continuous, and while connected the system is required: no idle sleep
                    SetThreadExecutionState(relay.Connected ? 0x80000001u : 0x80000000u);

                    if (clock.ElapsedMilliseconds < look) continue;
                    look = clock.ElapsedMilliseconds + 5000;
                    if (!Unused(relay)) continue;
                    // No new activation can arrive now; one that did just before shows in the second look.
                    Com.CoSuspendClassObjects();
                    if (Unused(relay)) break;
                    Com.CoResumeClassObjects();
                }
                // A failed pass must not leave a registered plugin that no longer serves. Resuming
                // does no harm if nothing was suspended.
                catch (Exception) { Com.CoResumeClassObjects(); }
            }
            Com.CoRevokeClassObject(cookie);
            return 0;
        }

        static bool Unused(Relay relay)
        {
            if (!relay.Idle) return false;
            Process[] found = Process.GetProcessesByName("mstsc");
            foreach (Process p in found) p.Dispose();
            return found.Length == 0;
        }
    }
}
