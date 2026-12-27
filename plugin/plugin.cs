// The main PC side of the Claude notifier: turns lines from the RDP channel into phone messages.
using System;
using System.Collections.Generic;
using System.Linq;

namespace NotifierPlugin
{
    // One per open channel.
    public class Link
    {
        readonly Action<string> reply;
        internal Sender Sender;                 // null until a hello arrived

        public Link(Action<string> reply) { this.reply = reply; }

        internal void Reply(string line)
        {
            // A channel that is gone needs no answer: the notifier asks again on the next one.
            try { reply(line); }
            catch (Exception) { }
        }
    }

    // One remote PC, the same one across channels.
    class Sender
    {
        public string Name;
        public long Heard;
        public bool Lost;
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
        const int NameLength = 40;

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
                if (f.Length == 4 && f[0] == "hello" && f[1] == "1" && f[2] != "") Hello(link, f[2], f[3]);
                Sender sender = link.Sender;
                if (sender == null) return;

                sender.Heard = now;
                if (sender.Lost)
                {
                    sender.Lost = false;
                    Say(sender, "signal back", now);
                }

                if (line == "beat") answer = "beat";
                else if (f.Length == 4 && f[0] == "alert") answer = Take(link, f[1], Clean(f[2]), f[3]);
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
            if (!senders.TryGetValue(id, out sender)) senders[id] = sender = new Sender();
            sender.Name = Clean(name);
            if (sender.Name == "") sender.Name = "remote";
            link.Sender = sender;
        }

        // Returns the answer to give at once, if any.
        string Take(Link link, string id, string project, string reason)
        {
            string text;
            if (id == "" || !Reasons.TryGetValue(reason, out text)) return null;
            if (posted.Contains(id)) return "ack\t" + id;

            Alert alert;
            if (unposted.TryGetValue(id, out alert))
            {
                alert.Link = link;
                return null;
            }
            string from = link.Sender.Name + (project == "" ? "" : " / " + project);
            alert = new Alert { Id = id, Text = from + ": " + text, Link = link };
            unposted[id] = alert;
            alerts.Enqueue(alert);
            return null;
        }

        void Say(Sender sender, string what, long now)
        {
            own.Enqueue(new Own { Text = sender.Name + ": " + what, Created = now, Due = now });
        }

        // Own messages are queued as they are created, so the oldest is at the head.
        void DropOld(long now)
        {
            while (own.Count > 0 && now - own.Peek().Created >= DropAfter) own.Dequeue();
        }

        static string Clean(string name)
        {
            string s = new string(name.Where(c => !char.IsControl(c)).ToArray());
            return s.Length > NameLength ? s.Substring(0, NameLength) : s;
        }
    }
}
