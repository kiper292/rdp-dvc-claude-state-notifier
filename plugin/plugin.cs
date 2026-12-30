// The main PC side of the Claude notifier: turns lines from the RDP channel into phone messages.
// mstsc starts claude-notifier-plugin.exe through COM when it connects. By hand:
//   claude-notifier-plugin.exe register [<topic> [server]]
//   claude-notifier-plugin.exe unregister
// The topic, the server and how the messages look are in claude-notifier-plugin.json, next to the program.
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
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Claude notifier plugin for mstsc")]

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

    // Something to tell the phone. The words for the reason come from the Format.
    public class Message
    {
        public string From, Reason, Text;       // the text may be empty
    }

    // A message as ntfy gets it.
    public class Note
    {
        public string Title, Text, Emoji;
        public int Priority;
        public bool Markdown;
    }

    // Where the messages go.
    public class Target
    {
        public string Server, Topic;
    }

    // What claude-notifier-plugin.json says, over the defaults: where the messages go, and how each kind of
    // them looks.
    public class Format
    {
        class Kind
        {
            public bool Send, Markdown;
            public string Words, Emoji;
            public int Priority, Length;
        }

        // Also what a new claude-notifier-plugin.json holds.
        public static readonly string Defaults = @"{
  'server':     'https://ntfy.sh',
  'topic':      '',
  'finished':   { 'send': true, 'words': 'finished', 'emoji': 'white_check_mark', 'priority': 3, 'length': 1000, 'markdown': true },
  'question':   { 'send': true, 'words': 'has a question', 'emoji': 'question', 'priority': 3, 'length': 1000, 'markdown': true },
  'plan':       { 'send': true, 'words': 'has a plan to approve', 'emoji': 'clipboard', 'priority': 3, 'length': 1000, 'markdown': true },
  'permission': { 'send': true, 'words': 'needs permission', 'emoji': 'lock', 'priority': 3, 'length': 1000, 'markdown': false },
  'input':      { 'send': true, 'words': 'needs your input', 'emoji': 'speech_balloon', 'priority': 3, 'length': 1000, 'markdown': false },
  'error':      { 'send': true, 'words': 'stopped by an API error', 'emoji': 'rotating_light', 'priority': 3, 'length': 1000, 'markdown': false },
  'test':       { 'send': true, 'words': 'test message', 'emoji': 'bell', 'priority': 3, 'length': 1000, 'markdown': false },
  'lost':       { 'send': true, 'words': 'signal lost', 'emoji': 'electric_plug', 'priority': 3, 'length': 1000, 'markdown': false },
  'back':       { 'send': true, 'words': 'signal back', 'emoji': 'electric_plug', 'priority': 3, 'length': 1000, 'markdown': false }
}
".Replace("\r", "").Replace("'", "\"");

        readonly Dictionary<string, Kind> kinds = new Dictionary<string, Kind>();
        string server, topic;                   // null if wrong; the topic is empty until it is set
        string problem;                         // the first thing wrong with claude-notifier-plugin.json

        // json is null if there is no claude-notifier-plugin.json.
        public Format(string json)
        {
            foreach (KeyValuePair<string, object> entry in Parse(Defaults))
                if (entry.Value is Dictionary<string, object>) kinds[entry.Key] = new Kind();
            Apply(Defaults);
            if (json != null) Apply(json);
        }

        public static Format Read(string path)
        {
            try { return new Format(File.Exists(path) ? File.ReadAllText(path) : null); }
            catch (Exception) { return new Format(null) { problem = "claude-notifier-plugin.json cannot be read" }; }
        }

        // Null if there is no topic, or if one of the two is wrong: a topic must not go to another server.
        public Target Target
        {
            get { return string.IsNullOrEmpty(topic) || server == null ? null : new Target { Server = server, Topic = topic }; }
        }

        // Null if nothing is wrong with claude-notifier-plugin.json.
        public string Problem { get { return problem; } }

        public static bool IsTopic(string s) { return s != null && Regex.IsMatch(s, @"^[-_A-Za-z0-9]{1,64}\z"); }

        public static bool IsServer(string s)
        {
            Uri uri;
            return s != null && !s.Any(char.IsWhiteSpace) && Uri.TryCreate(s, UriKind.Absolute, out uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host != "";
        }

        // Null if messages of this kind are turned off.
        public Note Apply(Message m)
        {
            Kind kind = kinds[m.Reason];
            if (!kind.Send) return null;
            // ntfy wants a text, so without one the words take its place.
            bool bare = m.Text == "";
            bool markdown = kind.Markdown && !bare;
            // The phone would load a picture by itself, from wherever the text says.
            string text = bare ? kind.Words : markdown ? Regex.Replace(m.Text, @"!+\[", "[") : m.Text;
            return new Note
            {
                Title = m.From + (bare ? "" : ": " + kind.Words),
                Text = Cut(text, kind.Length).Replace('\u2028', '\n') + (problem == null ? "" : "\n\n(" + problem + ")"),
                Emoji = kind.Emoji,
                Priority = kind.Priority,
                Markdown = markdown
            };
        }

        static Dictionary<string, object> Parse(string json)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        }

        // Takes over what is valid. A mistake never costs a message, but the messages tell of it.
        void Apply(string json)
        {
            Dictionary<string, object> root = null;
            try { root = Parse(json); }
            catch (Exception) { }
            if (root == null)
            {
                problem = "claude-notifier-plugin.json is not valid JSON";
                return;
            }
            foreach (KeyValuePair<string, object> entry in root)
            {
                Kind kind;
                var fields = entry.Value as Dictionary<string, object>;
                string value = entry.Value as string;
                if (entry.Key == "server")
                {
                    server = IsServer(value) ? value : null;
                    if (server == null) Wrong("server");
                }
                else if (entry.Key == "topic")
                {
                    topic = value == "" || IsTopic(value) ? value : null;
                    if (topic == null) Wrong("topic");
                }
                else if (!kinds.TryGetValue(entry.Key, out kind) || fields == null) Wrong(entry.Key);
                else
                    foreach (KeyValuePair<string, object> field in fields)
                        if (!Set(kind, field.Key, field.Value)) Wrong(entry.Key + ", " + field.Key);
            }
            // An unknown name may be a mistyped "server": then the default could be the wrong one.
            if (!root.ContainsKey("server") && root.Any(e => e.Key != "topic" && !kinds.ContainsKey(e.Key) &&
                !(e.Value is Dictionary<string, object>))) server = null;
        }

        // The text of a claude-notifier-plugin.json with the settings it lacks, such as those of a newer
        // version. Null if it lacks none, or has a mistake: the user is to correct that, not to lose it.
        public static string Completed(string json)
        {
            var format = new Format(json);
            if (format.problem != null) return null;
            Dictionary<string, object> has = Parse(json), all = Parse(Defaults);
            return all.All(k => has.ContainsKey(k.Key) && Count(has[k.Key]) == Count(k.Value)) ? null : format.Text();
        }

        // The text of claude-notifier-plugin.json with this topic and server. Without a json there is no file
        // yet, and without one of the two the one in the file stays. Null if the file has a mistake.
        public static string Registered(string json, string topic, string server)
        {
            var format = new Format(json);
            if (format.problem != null) return null;
            if (topic != null) format.topic = topic;
            if (server != null) format.server = server;
            return format.Text();
        }

        // How many settings an entry has.
        static int Count(object entry)
        {
            var fields = entry as Dictionary<string, object>;
            return fields == null ? 1 : fields.Count;
        }

        string Text()
        {
            var quote = new JavaScriptSerializer();
            Func<string, string> start = name => "  " + ("\"" + name + "\":").PadRight(14);
            Func<bool, string> flag = b => b ? "true" : "false";
            var lines = new List<string> { start("server") + quote.Serialize(server), start("topic") + quote.Serialize(topic) };
            foreach (string name in Parse(Defaults).Keys.Where(kinds.ContainsKey))
            {
                Kind k = kinds[name];
                lines.Add(start(name) + "{ \"send\": " + flag(k.Send) +
                    ", \"words\": " + quote.Serialize(k.Words) + ", \"emoji\": " + quote.Serialize(k.Emoji) +
                    ", \"priority\": " + k.Priority + ", \"length\": " + k.Length + ", \"markdown\": " + flag(k.Markdown) + " }");
            }
            return "{\n" + string.Join(",\n", lines) + "\n}\n";
        }

        void Wrong(string where)
        {
            if (problem == null) problem = "claude-notifier-plugin.json: check " + where;
        }

        // At most max characters and 3500 bytes, which leaves room below ntfy's 4096. A cut is marked, and
        // made at the end of a word if one is near.
        static string Cut(string text, int max)
        {
            const int Bytes = 3500, Near = 30;
            if (text.Length <= max && Encoding.UTF8.GetByteCount(text) <= Bytes) return text;
            int end = 0, bytes = 3;                 // of the mark
            while (end < text.Length)
            {
                int step = char.IsSurrogatePair(text, end) ? 2 : 1;
                bytes += Encoding.UTF8.GetByteCount(text.Substring(end, step));
                if (end + step > max - 1 || bytes > Bytes) break;
                end += step;
            }
            if (end < text.Length && !char.IsWhiteSpace(text[end]))
                for (int i = end - 1; i > 0 && i >= end - Near; i--)
                    if (char.IsWhiteSpace(text[i]))
                    {
                        end = i;
                        break;
                    }
            return text.Substring(0, end).TrimEnd() + "\u2026";
        }

        static bool Set(Kind kind, string field, object value)
        {
            string s = value as string;
            if (field == "send" && value is bool) kind.Send = (bool)value;
            else if (field == "markdown" && value is bool) kind.Markdown = (bool)value;
            else if (field == "words" && s != null && s.Trim() != "" && s.Length <= 100 && !s.Any(char.IsControl)) kind.Words = s;
            else if (field == "emoji" && s != null && Regex.IsMatch(s, @"^[-+_,A-Za-z0-9]{0,100}\z")) kind.Emoji = s;
            else if (field == "priority" && value is int && (int)value >= 1 && (int)value <= 5) kind.Priority = (int)value;
            else if (field == "length" && value is int && (int)value >= 20 && (int)value <= Relay.TextLength) kind.Length = (int)value;
            else return false;
            return true;
        }
    }

    // An alert waiting to be posted.
    class Alert
    {
        public string Id;
        public Message Message;
        public Link Link;                       // where the ack goes: the channel that sent it last
    }

    // A message of the plugin itself.
    class Own
    {
        public Message Message;
        public long Created, Due;
    }

    // What to do with each line and when. The time is passed in, in milliseconds.
    public class Relay
    {
        const long LostAfter = 60000, RetryAfter = 15000, DropAfter = 600000;
        const int NameLength = 40;              // of the connection
        const int ProjectLength = 100;          // the session's name or its folder
        internal const int TextLength = 3000;   // the Format cuts further
        const int IdLength = 64, MaxSenders = 32;

        // What an alert may be about.
        static readonly string[] Reasons = { "finished", "question", "plan", "permission", "input", "error", "test" };

        readonly Func<Message, bool> post;
        readonly object gate = new object();    // never held while calling post or reply
        readonly Dictionary<string, Sender> senders = new Dictionary<string, Sender>();
        readonly Queue<Alert> alerts = new Queue<Alert>();
        readonly Dictionary<string, Alert> unposted = new Dictionary<string, Alert>();  // queued or being posted
        readonly HashSet<string> posted = new HashSet<string>();
        readonly Queue<Own> own = new Queue<Own>();

        public Relay(Func<Message, bool> post) { this.post = post; }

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
                    Say(sender, "back", now);
                }

                if (line == "beat") answer = "beat";
                else if (f.Length == 5 && f[0] == "alert")
                    answer = Take(link, f[1], Clean(f[2], ProjectLength), f[3], Clean(f[4], TextLength));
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
                    Say(s, "lost", now);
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

            bool ok = post(message != null ? message.Message : alert.Message);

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
            if (!IsId(id) || !Reasons.Contains(reason)) return null;
            if (posted.Contains(id)) return "ack\t" + id;

            Alert alert;
            if (unposted.TryGetValue(id, out alert))
            {
                alert.Link = link;
                return null;
            }
            string from = NameOf(link.Sender) + (project == "" ? "" : " / " + project);
            alert = new Alert { Id = id, Message = new Message { From = from, Reason = reason, Text = text }, Link = link };
            unposted[id] = alert;
            alerts.Enqueue(alert);
            return null;
        }

        void Say(Sender sender, string reason, long now)
        {
            var message = new Message { From = NameOf(sender), Reason = reason, Text = "" };
            own.Enqueue(new Own { Message = message, Created = now, Due = now });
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
        const uint MessageLimit = 4000;         // in bytes; no line of the notifier is as long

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
        const string SettingsKey = @"Software\claude-notifier-plugin";     // of version 1.1.0 and older, only deleted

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
                if (command == "register" && args.Length <= 3)
                    return Register(args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null);
                if (command == "unregister" && args.Length == 1) return Unregister();
                Show("Usage:\n  claude-notifier-plugin.exe register [<topic> [server]]\n  claude-notifier-plugin.exe unregister\n\n" +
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

        // What is not given, null, is taken from claude-notifier-plugin.json. Nothing is changed unless all is
        // well.
        static int Register(string topic, string server)
        {
            if (topic != null && !Format.IsTopic(topic))
            {
                Show("The topic must be 1 to 64 letters, digits, - or _.");
                return 1;
            }
            if (server != null && !Format.IsServer(server))
            {
                Show("The server must be an address such as https://ntfy.example.com.");
                return 1;
            }
            string old = File.Exists(FormatFile) ? File.ReadAllText(FormatFile) : null;
            string json = Format.Registered(old, topic, server);
            if (json == null)
            {
                Show(new Format(old).Problem + ". Correct it and register again.");
                return 1;
            }
            Target target = new Format(json).Target;
            if (target == null)
            {
                Show("There is no topic in claude-notifier-plugin.json. Use: claude-notifier-plugin.exe register <topic>");
                return 1;
            }
            File.WriteAllText(FormatFile, json.Replace("\n", "\r\n"));

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(ClsidKey + @"\LocalServer32"))
                key.SetValue(null, "\"" + Assembly.GetExecutingAssembly().Location + "\"");
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AddInKey))
                key.SetValue("Name", Clsid);
            Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, false);

            if (Post(target, new Note { Title = "Claude notifier", Text = "notifier installed", Emoji = "bell", Priority = 3 })) return 0;
            Show("The plugin is registered, but the test message could not be sent to " + target.Server + ".");
            return 1;
        }

        static int Unregister()
        {
            foreach (string key in new[] { AddInKey, ClsidKey, SettingsKey })
                Registry.CurrentUser.DeleteSubKeyTree(key, false);
            return 0;
        }

        // Next to claude-notifier-plugin.exe, so that it can be found.
        static string FormatFile
        {
            get { return Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "claude-notifier-plugin.json"); }
        }

        // Something to edit, with every setting there is.
        static void WriteFormat()
        {
            try
            {
                string json = File.Exists(FormatFile) ? Format.Completed(File.ReadAllText(FormatFile)) : Format.Defaults;
                if (json != null) File.WriteAllText(FormatFile, json.Replace("\n", "\r\n"));
            }
            catch (Exception) { }
        }

        // Any text as the value of a header, which takes ASCII only.
        internal static string Header(string value)
        {
            return "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=";
        }

        // True once the server has accepted the message. Never throws. False without a target.
        static bool Post(Target target, Note note)
        {
            if (target == null) return false;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(target.Server.TrimEnd('/') + "/" + target.Topic);
                request.Method = "POST";
                request.ContentType = "text/plain; charset=utf-8";
                request.Timeout = request.ReadWriteTimeout = 10000;
                request.AllowAutoRedirect = false;      // a followed redirect would lose the message
                request.Headers["Title"] = Header(note.Title);
                if (note.Emoji != "") request.Headers["Tags"] = note.Emoji;
                request.Headers["Priority"] = note.Priority.ToString();
                if (note.Markdown) request.Headers["Markdown"] = "yes";
                byte[] body = Encoding.UTF8.GetBytes(note.Text);
                request.ContentLength = body.Length;
                using (Stream stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (Exception) { return false; }
        }

        // Serves mstsc until there is none left and nothing more to tell the phone.
        static int Serve()
        {
            WriteFormat();
            Stopwatch clock = Stopwatch.StartNew();
            // Read again at each post, so that a change counts while we still run. Without a valid topic
            // and server the last ones serve; if there are none yet, the message waits for them.
            Target target = Format.Read(FormatFile).Target;
            Relay relay = new Relay(message =>
            {
                Format format = Format.Read(FormatFile);
                target = format.Target ?? target;
                Note note = format.Apply(message);
                return note == null || Post(target, note);              // turned off counts as done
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
