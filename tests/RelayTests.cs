using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NotifierPlugin;

static partial class Tests
{
    // A relay with one open channel; records what it posts and what it writes back.
    class Rig
    {
        public readonly List<string> Replies = new List<string>();
        public readonly List<string> Posted = new List<string>();   // accepted posts only
        public Note Last;                                          // the last of them, in the default format
        public int Tries;
        public bool Accept = true;
        public Action During;                                      // runs while a post is under way
        public readonly Relay Relay;
        public readonly Link Link;

        public Rig()
        {
            Relay = new Relay(message =>
            {
                Tries++;
                if (During != null) During();
                if (Accept) Posted.Add(Flat(message));
                if (Accept) Last = new Format(null).Apply(message);
                return Accept;
            });
            Link = new Link(Replies.Add);
        }

        public void Send(string line, long now = 0) { Relay.Receive(Link, line, now); }
        public void Hello(string name = "server1") { Send("hello\t1\tS\t" + name); }
        public void Drain(long now = 0) { for (int i = 0; i < 100 && Relay.Work(now); i++) { } }
        public string AllPosted { get { return string.Join("|", Posted); } }
        public string AllReplies { get { return string.Join("|", Replies); } }
    }

    const string Alert = "alert\tA\tqt5\tpermission\t";

    // A message as one string: "title: text", or the text on a line of its own if the title says what happened.
    static string Flat(Message message)
    {
        Note n = new Format(null).Apply(message);
        return n.Title + (n.Title.Contains(": ") ? "\n" : ": ") + n.Text;
    }

    static void RelayTests()
    {
        AlertRelayTests();
        InputRelayTests();
        SignalRelayTests();
        ConnectionNameTests();
        TextRelayTests();
        FormatTests();
        ConfigTests();
        CompletedConfigTests();
        TargetTests();
        ReplyQueueTests();
        LimitTests();
        ServingTests();
    }

    static void AlertRelayTests()
    {
        var r = new Rig();
        r.Hello();
        r.Send(Alert);
        Check("relay: no ack before the post", r.Replies.Count == 0 && r.Posted.Count == 0);
        r.Relay.Work(0);
        Check("relay: alert is posted", r.AllPosted == "server1 / qt5: needs permission");
        Check("relay: alert is acked", r.AllReplies == "ack\tA");

        string[] reasons = { "finished", "question", "plan", "permission", "input", "error" };
        string[] texts = { "finished", "has a question", "has a plan to approve", "needs permission", "needs your input", "stopped by an API error" };
        for (int i = 0; i < reasons.Length; i++)
        {
            r = new Rig();
            r.Hello();
            r.Send("alert\tA\tqt5\t" + reasons[i] + "\t");
            r.Drain();
            Check("relay: reason " + reasons[i], r.AllPosted == "server1 / qt5: " + texts[i]);
        }

        r = new Rig();
        r.Hello();
        r.Send("alert\tT\t\ttest\t");
        r.Drain();
        Check("relay: test message", r.AllPosted == "server1: test message");

        r = new Rig();
        r.Hello();
        r.Send("beat");
        Check("relay: beat is answered at once", r.AllReplies == "beat");

        r = new Rig { Accept = false };
        r.Hello();
        r.Send(Alert);
        r.Drain();
        Check("relay: refused alert gets no ack and no retry of its own", r.Replies.Count == 0 && r.Tries == 1);
        r.Accept = true;
        r.Send(Alert);
        r.Drain();
        Check("relay: refused alert is posted when sent again", r.Posted.Count == 1 && r.AllReplies == "ack\tA");

        r = new Rig();
        r.Hello();
        r.Send(Alert);
        r.Send(Alert);
        r.Drain();
        Check("relay: resent while queued is posted once", r.Posted.Count == 1 && r.AllReplies == "ack\tA");
        r.Send(Alert);
        r.Drain();
        Check("relay: resent after posting is only acked", r.Posted.Count == 1 && r.AllReplies == "ack\tA|ack\tA");

        r = new Rig();
        r.Hello();
        r.Send(Alert);
        r.During = () => r.Send(Alert);
        r.Drain();
        Check("relay: resent during the post is posted once", r.Posted.Count == 1 && r.AllReplies == "ack\tA");

        r = new Rig();
        r.Hello();
        r.Send(Alert);
        var replies = new List<string>();
        var next = new Link(replies.Add);
        r.Relay.Receive(next, "hello\t1\tS\tserver1", 0);
        r.Relay.Receive(next, Alert, 0);
        r.Drain();
        Check("relay: ack goes to the newest channel", r.Replies.Count == 0 && string.Join("|", replies) == "ack\tA");

        r = new Rig();
        var broken = new Link(line => { throw new InvalidOperationException(); });
        bool quiet = true;
        try
        {
            r.Relay.Receive(broken, "hello\t1\tS\tserver1", 0);
            r.Relay.Receive(broken, "beat", 0);
            r.Relay.Receive(broken, Alert, 0);
            r.Drain();
        }
        catch (InvalidOperationException) { quiet = false; }
        Check("relay: a closed channel does not throw", quiet && r.Posted.Count == 1);
    }

    static void InputRelayTests()
    {
        var r = new Rig();
        r.Send("beat");
        r.Send(Alert);
        r.Drain();
        Check("relay: nothing before hello", r.Replies.Count == 0 && r.Tries == 0);

        r = new Rig();
        r.Send("hello\t2\tS\tserver1");
        r.Send("beat");
        Check("relay: other version is ignored", r.Replies.Count == 0 && !r.Relay.Connected);

        r = new Rig();
        r.Hello();
        bool quiet = true;
        try
        {
            foreach (string line in new[] { "", "alert\tA", "alert\tB\tqt5\thello world\t", "alert\t\tqt5\tpermission\t", "ack\tA", "hello", null })
                r.Send(line);
            r.Drain();
        }
        catch (Exception e) { quiet = false; Console.WriteLine("     threw " + e.GetType().Name); }
        Check("relay: bad input is ignored", quiet && r.Tries == 0 && r.Replies.Count == 0);

        r = new Rig();
        r.Hello(new string('n', 60));
        r.Send("alert\tA\tq\u0007t\n5\tfinished\t");
        r.Drain();
        Check("relay: names are cut and cleaned", r.AllPosted == new string('n', 40) + " / qt5: finished");

        var p = new Rig();
        p.Hello();
        p.Send("alert\tA\t" + new string('p', 100) + "\tfinished\t");
        p.Send("alert\tB\t" + new string('q', 101) + "\tfinished\t");
        p.Drain();
        Check("relay: the session has up to 100 characters", p.AllPosted ==
            "server1 / " + new string('p', 100) + ": finished|server1 / " + new string('q', 100) + ": finished");

        r = new Rig();
        r.Hello("");
        r.Send(Alert);
        r.Drain();
        Check("relay: empty name is remote", r.AllPosted == "remote / qt5: needs permission");
    }

    static void ConnectionNameTests()
    {
        const string End = " - Remote Desktop Connection";
        Check("title: the name of the connection", Connection.NameOf("office - 10.0.0.1:3389" + End) == "office");
        Check("title: without a name, the address", Connection.NameOf("10.0.0.5" + End) == "10.0.0.5");
        Check("title: a name with a dash stays whole", Connection.NameOf("office - 2 - 10.0.0.1" + End) == "office - 2");
        Check("title: no connection",
            Connection.NameOf("Remote Desktop Connection") == "" && Connection.NameOf("") == "" && Connection.NameOf(null) == "");

        Check("relay: a sender without a name gets the connection's", AlertFrom("office", "") == "office / qt5: needs permission");
        Check("relay: the sender's own name wins", AlertFrom("office", "server1") == "server1 / qt5: needs permission");
        Check("relay: neither name is remote",
            AlertFrom(null, "") == "remote / qt5: needs permission" && AlertFrom("", "") == "remote / qt5: needs permission");
        Check("relay: the connection's name is cut and cleaned",
            AlertFrom("a\u0007" + new string('n', 60), "") == "a" + new string('n', 39) + " / qt5: needs permission");

        var r = new Rig();
        r.Link.Connection = "";
        r.Hello("");
        r.Link.Connection = "office";
        r.Send("beat");
        r.Send(Alert);
        r.Drain();
        r.Relay.Tick(60000);
        r.Drain(60000);
        Check("relay: a name known later is used from then on",
            r.AllPosted == "office / qt5: needs permission|office: signal lost");
    }

    // What an alert posts, on a connection and from a sender of these names.
    static string AlertFrom(string connection, string name)
    {
        var r = new Rig();
        r.Link.Connection = connection;
        r.Hello(name);
        r.Send(Alert);
        r.Drain();
        return r.AllPosted;
    }

    static void TextRelayTests()
    {
        const string Question = "alert\tA\tqt5\tquestion\t";
        const string Head = "server1 / qt5: has a question";
        const string Smile = "\ud83d\ude00";    // U+1F600, a surrogate pair

        Check("relay: text is the second line", Posts("server1", Question + "Update the installer?") == Head + "\nUpdate the installer?");
        Check("relay: no text, no line break", Posts("server1", Question) == Head);
        Check("relay: 1000 characters fit", Posts("server1", Question + new string('t', 1000)) == Head + "\n" + new string('t', 1000));
        Check("relay: longer text is cut to 1000", Posts("server1", Question + new string('t', 1001)) == Head + "\n" + new string('t', 999) + "\u2026");
        Check("relay: the cut keeps surrogate pairs whole in text",
            Posts("server1", Question + new string('t', 998) + Smile + "more") == Head + "\n" + new string('t', 998) + "\u2026");
        Check("relay: the cut keeps surrogate pairs whole in names",
            Posts(new string('n', 39) + Smile + "more", Question) == new string('n', 39) + " / qt5: has a question");
        Check("relay: control characters leave the text", Posts("server1", Question + "a\u0007b\nc") == Head + "\nabc");
        Check("relay: only control characters is no text", Posts("server1", Question + "\n\u0007") == Head);

        var r = new Rig();
        r.Hello();
        r.Send("alert\tA\tqt5\tpermission");
        r.Drain();
        Check("relay: four fields are ignored", r.Tries == 0 && r.Replies.Count == 0);
    }

    // The message made from one alert.
    static Note Made(string reason, string text)
    {
        var r = new Rig();
        r.Hello();
        r.Send("alert\tA\tqt5\t" + reason + "\t" + text);
        r.Drain();
        return r.Last;
    }

    static void FormatTests()
    {
        Note m = Made("question", "Go on?");
        Check("format: the title says who and what", m.Title == "server1 / qt5: has a question" && m.Text == "Go on?");
        m = Made("question", "");
        Check("format: without text the reason is the text", m.Title == "server1 / qt5" && m.Text == "has a question" && !m.Markdown);

        string[] reasons = { "finished", "question", "plan", "permission", "input", "error", "test" };
        string[] tags = { "white_check_mark", "question", "clipboard", "lock", "speech_balloon", "rotating_light", "bell" };
        for (int i = 0; i < reasons.Length; i++)
        {
            m = Made(reasons[i], "text");
            Check("format: emoji of " + reasons[i], m.Emoji == tags[i]);
            Check("format: only what Claude writes is Markdown, " + reasons[i], m.Markdown == (i < 3));
        }

        Check("format: line breaks", Made("finished", "Done:\u2028- a\u2028- b").Text == "Done:\n- a\n- b");
        Check("format: a picture becomes a link", Made("finished", "a ![x](http://h/p) b").Text == "a [x](http://h/p) b");
        Check("format: a picture hidden behind more marks too", Made("finished", "!!![x](http://h/p)").Text == "[x](http://h/p)");
        Check("format: plain text is left alone", Made("permission", "Bash: ![x] __init__").Text == "Bash: ![x] __init__");

        var r = new Rig();
        r.Hello();
        r.Relay.Tick(60000);
        r.Drain(60000);
        Check("format: signal lost", r.Last.Title == "server1" && r.Last.Text == "signal lost" && r.Last.Emoji == "electric_plug");

        Check("format: a header holds any title", Program.Header("\u0416 / a\r\nX: y") == "=?UTF-8?B?0JYgLyBhDQpYOiB5?=");
    }

    static Note With(string json, string reason = "finished", string text = "Done")
    {
        return new Format(json).Apply(new Message { From = "a / b", Reason = reason, Text = text });
    }

    static bool IsDefault(Note n, string problem)
    {
        return n.Title == "a / b: finished" && n.Text == "Done" + problem && n.Emoji == "white_check_mark" && n.Priority == 3 && n.Markdown;
    }

    static void ConfigTests()
    {
        Check("config: none", IsDefault(With(null), ""));
        Check("config: the file that is written changes nothing", IsDefault(With(Format.Defaults), ""));
        Check("config: an empty object changes nothing", IsDefault(With("{}"), ""));

        Note n = With("{\"finished\":{\"words\":\"\u0433\u043e\u0442\u043e\u0432\",\"emoji\":\"tada\",\"priority\":5,\"markdown\":false}}");
        Check("config: everything changed", n.Title == "a / b: \u0433\u043e\u0442\u043e\u0432" && n.Text == "Done" && n.Emoji == "tada" && n.Priority == 5 && !n.Markdown);
        n = With("{\"finished\":{\"priority\":1}}");
        Check("config: the rest stays", n.Title == "a / b: finished" && n.Emoji == "white_check_mark" && n.Priority == 1 && n.Markdown);
        Check("config: other kinds stay", With("{\"lost\":{\"send\":false}}").Priority == 3);
        Check("config: turned off", With("{\"lost\":{\"send\":false}}", "lost", "") == null);
        string words = string.Join(" ", Enumerable.Repeat("word", 1000));
        Check("config: length", With("{\"finished\":{\"length\":50}}", "finished", words).Text == string.Join(" ", Enumerable.Repeat("word", 10)) + "\u2026");
        Check("config: length up to 3000", With("{\"finished\":{\"length\":3000}}", "finished", words).Text.Length > 2990);
        n = With("{\"finished\":{\"length\":3000}}", "finished", new string('\u0416', 3000));
        Check("config: never more than ntfy takes", Encoding.UTF8.GetByteCount(n.Text) <= 3500 && n.Text.EndsWith("\u2026"));
        Check("config: no emoji", With("{\"finished\":{\"emoji\":\"\"}}").Emoji == "");

        foreach (string json in new[] { "", "null", "{", "[]", "{\"finished\":{},}x" })
            Check("config: not JSON: " + json, IsDefault(With(json), "\n\n(claude-notifier-plugin.json is not valid JSON)"));
        string[] wrong = { "\"priority\":6", "\"priority\":0", "\"priority\":\"5\"", "\"words\":\"\"", "\"words\":\"a\\nb\"", "\"emoji\":\"a\\r\\nX: y\"", "\"send\":\"no\"", "\"markdown\":null", "\"colour\":1", "\"length\":19", "\"length\":3001", "\"length\":\"9\"" };
        foreach (string field in wrong)
            Check("config: wrong value: " + field, IsDefault(With("{\"finished\":{" + field + "}}"),
                "\n\n(claude-notifier-plugin.json: check finished, " + field.Split('"')[1] + ")"));
        Check("config: unknown kind", IsDefault(With("{\"finish\":{}}"), "\n\n(claude-notifier-plugin.json: check finish)"));
        Check("config: a kind that is no object", IsDefault(With("{\"finished\":5}"), "\n\n(claude-notifier-plugin.json: check finished)"));
    }

    // claude-notifier-plugin.json from an older version gets the settings it lacks; null: it is left alone.
    static void CompletedConfigTests()
    {
        Check("complete: nothing is missing", Format.Completed(Format.Defaults) == null);
        string old = Format.Defaults.Replace("\"length\": 1000, ", "");
        Check("complete: a missing setting is added everywhere", old != Format.Defaults && Format.Completed(old) == Format.Defaults);
        Check("complete: an empty object gets everything", Format.Completed("{}") == Format.Defaults);

        string mine = "{\"finished\":{\"words\":\"\u0433\u043e\u0442\u043e\u0432 \\\"<b>\\\"\",\"priority\":5,\"send\":false},\"lost\":{\"emoji\":\"\"}}";
        string done = Format.Completed(mine);
        Check("complete: own values stay", done.Contains("\"finished\":   { \"send\": false, \"words\": \"\u0433\u043e\u0442\u043e\u0432 ") &&
            done.Contains("\"priority\": 5, \"length\": 1000") && With(done, "lost", "").Emoji == "");
        string on = done.Replace("\"send\": false", "\"send\": true");
        Check("complete: and still read the same", With(on).Title == "a / b: \u0433\u043e\u0442\u043e\u0432 \"<b>\"" && With(on).Priority == 5);
        Check("complete: only once", Format.Completed(done) == null);

        foreach (string json in new[] { "", "{", "{\"finish\":{}}", "{\"finished\":{\"priority\":9}}", "{\"finished\":{\"colour\":1}}" })
            Check("complete: a file with a mistake is left alone: " + json, Format.Completed(json) == null);
    }

    // The server and the topic, as "server topic"; null: nowhere to post to.
    static string TargetOf(string json)
    {
        Target t = new Format(json).Target;
        return t == null ? null : t.Server + " " + t.Topic;
    }

    static void TargetTests()
    {
        Check("target: none without a file", TargetOf(null) == null);
        Check("target: an empty topic is no mistake", TargetOf(Format.Defaults) == null && new Format(Format.Defaults).Problem == null);
        Check("target: the server has a default", TargetOf("{\"topic\":\"abc\"}") == "https://ntfy.sh abc");
        Check("target: both", TargetOf("{\"server\":\"http://localhost:1\",\"topic\":\"a-B_9\"}") == "http://localhost:1 a-B_9");

        foreach (string topic in new[] { "\"https://ntfy.sh/abc\"", "12345", "null", "\"a b\"", "\"" + new string('a', 65) + "\"" })
        {
            string json = "{\"topic\":" + topic + "}";
            Check("target: wrong topic: " + topic, TargetOf(json) == null && IsDefault(With(json), "\n\n(claude-notifier-plugin.json: check topic)"));
        }
        foreach (string server in new[] { "\"ntfy.example.com\"", "\"\"", "\"ftp://a\"", "\" https://a\"", "\"https://\"", "5", "null" })
        {
            string json = "{\"topic\":\"abc\",\"server\":" + server + "}";
            Check("target: wrong server: " + server, TargetOf(json) == null && IsDefault(With(json), "\n\n(claude-notifier-plugin.json: check server)"));
        }
        // Or the messages would go to ntfy.sh instead of the user's own server.
        foreach (string name in new[] { "sever", "Server" })
            Check("target: a typo in the name of the server: " + name, TargetOf("{\"topic\":\"abc\",\"" + name + "\":\"https://a\"}") == null);
        Check("target: a mistake elsewhere does not matter", TargetOf("{\"topic\":\"abc\",\"finish\":{}}") == "https://ntfy.sh abc");

        string old = "{\"finished\":{\"priority\":5}}";
        string done = Format.Completed(old);
        Check("target: the lines are added to an older file", done.StartsWith("{\n  \"server\":     \"https://ntfy.sh\",\n  \"topic\":      \"\",\n  \"finished\":"));
        done = Format.Completed("{\"topic\":\"abc\",\"server\":\"http://a\"}");
        Check("target: completing keeps both", TargetOf(done) == "http://a abc" && Format.Completed(done) == null);

        Check("register: new file", TargetOf(Format.Registered(null, "abc", null)) == "https://ntfy.sh abc");
        done = Format.Registered(old, "abc", "http://a");
        Check("register: the rest stays", TargetOf(done) == "http://a abc" && With(done).Priority == 5);
        Check("register: the server stays", TargetOf(Format.Registered(done, "new", null)) == "http://a new");
        Check("register: both stay", Format.Registered(done, null, null) == done);
        foreach (string json in new[] { "{", "{\"finish\":{}}", "{\"topic\":\"a b\"}" })
            Check("register: a file with a mistake is left alone: " + json, Format.Registered(json, "abc", null) == null);
    }

    // What one line posts, from a sender of this name.
    static string Posts(string name, string line)
    {
        var r = new Rig();
        r.Hello(name);
        r.Send(line);
        r.Drain();
        return r.AllPosted;
    }

    // mstsc's end of a channel; records the writes, or fails every one.
    class FakeChannel : IWTSVirtualChannel
    {
        public readonly ConcurrentQueue<string> Written = new ConcurrentQueue<string>();
        public bool Broken, Background;
        public ApartmentState Apartment;
        public int Thread;
        public Thread Writer;
        public ManualResetEventSlim Block;              // a write stays inside until this is set

        public int Write(uint size, IntPtr buffer, IntPtr reserved)
        {
            if (Broken) throw new InvalidOperationException();
            if (Block != null) Block.Wait(20000);
            byte[] data = new byte[size];
            Marshal.Copy(buffer, data, 0, data.Length);
            System.Threading.Thread writer = System.Threading.Thread.CurrentThread;
            Writer = writer;
            Thread = writer.ManagedThreadId;
            Apartment = writer.GetApartmentState();
            Background = writer.IsBackground;
            Written.Enqueue(Encoding.UTF8.GetString(data));
            return 0;
        }

        public int Close() { return 0; }
    }

    static void Receive(ChannelCallback callback, string line)
    {
        byte[] data = Encoding.UTF8.GetBytes(line);
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            callback.OnDataReceived((uint)data.Length, buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static void ReplyQueueTests()
    {
        var relay = new Relay(text => true);
        var clock = Stopwatch.StartNew();
        var broken = new FakeChannel { Broken = true };
        var good = new FakeChannel();
        foreach (FakeChannel channel in new[] { broken, good })
        {
            var callback = new ChannelCallback(channel, relay, clock, 0);
            Receive(callback, "hello\t1\tS\tserver1");
            Receive(callback, "beat");
        }
        SpinWait.SpinUntil(() => good.Written.Count > 0, 5000);
        Check("channel: a failing write does not disturb the others", string.Join("|", good.Written) == "beat");
        Check("channel: the writer is a background MTA thread of its own",
            good.Background && good.Apartment == ApartmentState.MTA && good.Thread != Thread.CurrentThread.ManagedThreadId);
        BlockedChannelTest();
    }

    static void BlockedChannelTest()
    {
        var relay = new Relay(text => true);
        var clock = Stopwatch.StartNew();
        var gate = new ManualResetEventSlim();
        var stuck = new FakeChannel { Block = gate };
        var good = new FakeChannel();
        var first = new ChannelCallback(stuck, relay, clock, 0);
        var second = new ChannelCallback(good, relay, clock, 0);
        Receive(first, "hello\t1\tS1\tserver1");
        Receive(first, "beat");
        Receive(second, "hello\t1\tS2\tserver2");
        Receive(second, "beat");
        Receive(second, Alert);
        relay.Work(0);
        Receive(second, "beat");
        SpinWait.SpinUntil(() => good.Written.Count >= 3, 5000);
        Check("channel: a blocked write holds up no other channel, order kept",
            string.Join("|", good.Written) == "beat|ack\tA|beat" && stuck.Written.Count == 0);
        Check("channel: no thread stays when all is written", good.Writer != null && good.Writer.Join(5000));
        Receive(first, Alert.Replace("\tA\t", "\tB\t"));
        relay.Work(0);
        gate.Set();
        SpinWait.SpinUntil(() => stuck.Written.Count >= 2, 5000);
        Check("channel: the blocked one gets its replies afterwards, in order",
            string.Join("|", stuck.Written) == "beat|ack\tB");
    }

    static void LimitTests()
    {
        // A channel message of exactly this many bytes, through the callback that copies it.
        Func<int, int> posted = size =>
        {
            int posts = 0;
            var relay = new Relay(text => { posts++; return true; });
            var callback = new ChannelCallback(new FakeChannel(), relay, Stopwatch.StartNew(), 0);
            Receive(callback, "hello\t1\tS\tserver1");
            Receive(callback, Alert + new string('t', size - Alert.Length));
            relay.Work(0);
            return posts;
        };
        Check("limit: a message of 4000 bytes is taken", posted(4000) == 1);
        Check("limit: a message of 4001 bytes is ignored", posted(4001) == 0);

        var r = new Rig();
        r.Hello();
        r.Send("alert\t" + new string('i', 64) + "\tqt5\tfinished\t");
        r.Drain();
        Check("limit: an alert id of 64 characters is taken", r.Tries == 1);
        r.Send("alert\t" + new string('i', 65) + "\tqt5\tfinished\t");
        r.Send("alert\t\tqt5\tfinished\t");
        r.Drain();
        Check("limit: a longer or empty alert id is ignored", r.Tries == 1 && r.Replies.Count == 1);

        Check("limit: a sender id of 64 characters is taken", Answers(new Rig().Relay, new string('s', 64), 0));
        Check("limit: a longer sender id is ignored", !Answers(new Rig().Relay, new string('s', 65), 0));
        Check("limit: an empty sender id is ignored", !Answers(new Rig().Relay, "", 0));

        r = new Rig();
        var replies = new List<string>();
        var first = new Link(replies.Add);
        r.Relay.Receive(first, "hello\t1\tS0\t", 0);
        for (int i = 1; i < 32; i++) Answers(r.Relay, "S" + i, 1000);
        Check("limit: a 33rd sender is ignored", !Answers(r.Relay, "new", 2000));
        Check("limit: a known sender is never refused", Answers(r.Relay, "S31", 2000));
        r.Relay.Tick(60000);        // only the first one has been silent long enough
        Check("limit: a lost sender makes room", Answers(r.Relay, "new", 60000));
        r.Drain(60000);
        int before = r.Tries;
        r.Relay.Receive(first, "beat", 60000);
        r.Drain(60000);
        Check("limit: the forgotten sender has to say hello again", replies.Count == 0 && r.Tries == before);
        Check("limit: and there is no room for it now", !Answers(r.Relay, "S0", 60000));
    }

    // Whether a sender on a channel of its own gets its beat answered after a hello.
    static bool Answers(Relay relay, string id, long now)
    {
        var replies = new List<string>();
        var link = new Link(replies.Add);
        relay.Receive(link, "hello\t1\t" + id + "\t", now);
        relay.Receive(link, "beat", now);
        return replies.Count > 0;
    }

    // What claude-notifier-plugin.exe does when mstsc started it and something goes wrong.
    static void ServingTests()
    {
        string log = Path.Combine(Path.GetTempPath(), "claude-notifier-test-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            Check("serving: its exit code is passed on", NotifierPlugin.Program.Quietly(() => 0, log) == 0 && !File.Exists(log));
            File.WriteAllText(log, "older");
            int code = NotifierPlugin.Program.Quietly(() => { throw new InvalidOperationException("broke"); }, log);
            string text = File.ReadAllText(log);
            Check("serving: an exception gives 1 and is written over the log",
                code == 1 && text.Contains("broke") && !text.Contains("older"));
            Check("serving: a log that cannot be written is ignored",
                NotifierPlugin.Program.Quietly(() => { throw new InvalidOperationException(); }, Path.GetTempPath()) == 1);
        }
        finally { File.Delete(log); }
    }

    static void SignalRelayTests()
    {
        var r = new Rig();
        r.Hello();
        r.Relay.Tick(59999);
        r.Drain(59999);
        Check("relay: not lost before 60 s", r.Tries == 0);
        r.Relay.Tick(60000);
        r.Drain(60000);
        r.Relay.Tick(70000);
        r.Drain(70000);
        Check("relay: signal lost once", r.AllPosted == "server1: signal lost");
        r.Send("beat", 80000);
        r.Drain(80000);
        Check("relay: signal back", r.AllPosted == "server1: signal lost|server1: signal back");

        r = new Rig();
        r.Hello();
        r.Relay.Receive(new Link(line => { }), "hello\t1\tS\tserver1", 50000);
        r.Relay.Tick(100000);
        r.Drain(100000);
        Check("relay: short drop is silent", r.Tries == 0);

        r = new Rig();
        r.Send("hello\t1\tS1\tserver1");
        var other = new Link(line => { });
        r.Relay.Receive(other, "hello\t1\tS2\tserver1", 0);
        for (long now = 10000; now <= 120000; now += 10000)
        {
            r.Relay.Receive(other, "beat", now);
            r.Relay.Tick(now);
            r.Drain(now);
        }
        Check("relay: same name, two senders", r.AllPosted == "server1: signal lost" && r.Relay.Connected);

        r = new Rig { Accept = false };
        r.Hello();
        r.Relay.Tick(60000);
        r.Drain(60000);
        r.Accept = true;
        r.Drain(74000);
        Check("relay: own message is not retried after 14 s", r.Tries == 1);
        r.Drain(75000);
        Check("relay: own message is retried after 15 s", r.Tries == 2 && r.AllPosted == "server1: signal lost");

        r = new Rig { Accept = false };
        r.Hello();
        r.Relay.Tick(60000);
        r.Drain(60000);
        r.Send("beat", 61000);
        r.Drain(62000);
        Check("relay: back waits behind a refused lost", r.Tries == 1);
        r.Accept = true;
        r.Drain(75000);
        Check("relay: lost and back stay in order", r.AllPosted == "server1: signal lost|server1: signal back");

        r = new Rig { Accept = false };
        r.Hello();
        r.Relay.Tick(60000);
        for (long now = 60000; now < 660000; now += 15000) r.Drain(now);
        Check("relay: own message is still waiting before 10 min", !r.Relay.Idle);
        int tries = r.Tries;
        Check("relay: own message is dropped after 10 min", !r.Relay.Work(660000) && r.Relay.Idle && r.Tries == tries);

        r = new Rig();
        Check("relay: new is idle, not connected", r.Relay.Idle && !r.Relay.Connected);
        r.Hello();
        Check("relay: after hello busy and connected", !r.Relay.Idle && r.Relay.Connected);
        r.Relay.Tick(60000);
        Check("relay: not idle while signal lost waits", !r.Relay.Idle && !r.Relay.Connected);
        r.Drain(60000);
        Check("relay: idle after signal lost was posted", r.Relay.Idle && !r.Relay.Connected);
    }
}
