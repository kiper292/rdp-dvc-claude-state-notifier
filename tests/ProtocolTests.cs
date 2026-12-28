using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NotifierPlugin;

static partial class Tests
{
    static void ProtocolTests()
    {
        LineTests();
        ResendTests();
        StuckTests();
        BeatTests();
        LongTextTests();
        BothSidesTests();
    }

    static void LineTests()
    {
        var o = new Outbox();
        var p = new Protocol("S", "server1", o);
        o.Add("qt5", "question", "Go on?", 0);
        o.Add("qt5", "finished", "", 0);
        IList<string> lines = p.Opened(0);
        Check("protocol: opened is hello, beat, alerts", lines.Count == 4 && lines[0] == "hello\t1\tS\tserver1" && lines[1] == "beat");
        string[] a = lines[2].Split('\t'), b = lines[3].Split('\t');
        Check("protocol: alert line", a.Length == 5 && a[0] == "alert" && a[2] == "qt5" && a[3] == "question" && a[4] == "Go on?");
        Check("protocol: oldest first, empty text is an empty field", b.Length == 5 && b[3] == "finished" && b[4] == "");
        Check("protocol: ids are 32 hex digits and differ",
            a[1].Length == 32 && a[1].All(Uri.IsHexDigit) && b[1].Length == 32 && a[1] != b[1]);

        o = new Outbox();
        o.Add(new string('\u0436', 40), "permission", new string('\u20ac', 200), 0);
        Check("protocol: the longest line is below 1000 bytes", Encoding.UTF8.GetByteCount(o.Due(0, false)[0]) < 1000);
    }

    static void ResendTests()
    {
        var o = new Outbox();
        o.Add("qt5", "question", "", 0);
        string line = o.Due(0, false).Single();
        Check("protocol: not sent again before 15 s", o.Due(14999, false).Count == 0);
        Check("protocol: sent again after 15 s", o.Due(15000, false).SequenceEqual(new[] { line }));

        o = new Outbox();
        o.Add("qt5", "question", "", 0);
        o.Due(0, false);
        Check("protocol: sent at once on a new channel", o.Due(1000, true).Count == 1);

        o = new Outbox();
        var p = new Protocol("S", "server1", o);
        o.Add("qt5", "question", "", 0);
        string id = p.Opened(0)[2].Split('\t')[1];
        p.Received("ack\tunknown", 1);
        Check("protocol: unknown ack is ignored", o.Due(1000, true).Count == 1);
        p.Received("ack\t" + id, 2);
        Check("protocol: acked alert is never due again", o.Due(20000, true).Count == 0);

        o = new Outbox();
        o.Add("qt5", "question", "", 0);
        Check("protocol: unsent alert is due before 10 min", o.Due(599999, false).Count == 1);
        o = new Outbox();
        o.Add("qt5", "question", "", 0);
        Check("protocol: unsent alert is dropped after 10 min", o.Due(600000, false).Count == 0);
    }

    static void StuckTests()
    {
        var o = new Outbox();
        o.Add("qt5", "question", "", 0);
        string id = o.Due(0, false)[0].Split('\t')[1];
        o.Due(15000, false);                                // a resend does not restart the 30 s
        Check("protocol: not stuck before 30 s", !o.Stuck(29999));
        Check("protocol: stuck after 30 s", o.Stuck(30000));
        o.Ack(id);
        Check("protocol: not stuck after the ack", !o.Stuck(30000));

        o = new Outbox();
        o.Add("qt5", "question", "", 0);
        o.Due(0, false);
        Check("protocol: stuck stays after a drop", o.Stuck(600000) && o.Due(600000, true).Count == 0 && o.Stuck(700000));
        o.Add("qt5", "finished", "", 700000);
        id = o.Due(700000, false)[0].Split('\t')[1];
        o.Ack("unknown");
        Check("protocol: unknown ack leaves it stuck", o.Stuck(700000));
        o.Ack(id);
        Check("protocol: a later ack ends stuck", !o.Stuck(700000));

        o = new Outbox();
        o.Add("qt5", "question", "", 0);
        Check("protocol: never sent is not stuck", !o.Stuck(30000) && !o.Stuck(600000) && o.Due(600000, true).Count == 0);
    }

    static void BeatTests()
    {
        var p = new Protocol("S", "server1", new Outbox());
        p.Opened(0);
        Check("protocol: no beat before 10 s", p.Tick(9999).Count == 0);
        Check("protocol: beat at 10 s", p.Tick(10000).SequenceEqual(new[] { "beat" }));
        Check("protocol: no second beat", p.Tick(10001).Count == 0);
        Check("protocol: beat at 20 s", p.Tick(20000).SequenceEqual(new[] { "beat" }));

        var o = new Outbox();
        p = new Protocol("S", "server1", o);
        p.Opened(0);
        o.Add("qt5", "question", "", 1000);
        Check("protocol: tick sends a new alert", p.Tick(1000).Single().StartsWith("alert\t"));

        p = new Protocol("S", "server1", new Outbox());
        p.Opened(0);
        Check("protocol: alive before 30 s", !p.Dead(29999));
        Check("protocol: dead after 30 s", p.Dead(30000));
        p.Received("beat", 20000);
        Check("protocol: a reply moves the limit", !p.Dead(49999) && p.Dead(50000));

        p = new Protocol("S", "server1", new Outbox());
        p.Opened(0);
        Check("protocol: not answered after opened", !p.Answered);
        p.Received("beat", 100);
        Check("protocol: answered after a beat", p.Answered);
        p.Opened(200);
        Check("protocol: not answered on a new channel", !p.Answered);
    }

    // A plugin from before long texts ignores them, so a long text is only tried once.
    static void LongTextTests()
    {
        string words = string.Join(" ", System.Linq.Enumerable.Repeat("word", 100));
        var outbox = new Outbox();
        outbox.Add("qt5", "finished", words, 0);
        outbox.Add("qt5", "finished", "short", 0);
        IList<string> first = outbox.Due(0, true), again = outbox.Due(15000, false);
        Check("outbox: the whole text first", first[0].EndsWith("\t" + words));
        string rest = again[0].Split('\t')[4];
        Check("outbox: at most 200 characters when sent again", rest.Length <= 200 && rest.EndsWith("word\u2026"));
        Check("outbox: with the same id", first[0].Split('\t')[1] == again[0].Split('\t')[1]);
        Check("outbox: a short text stays the same", first[1] == again[1]);
    }

    static void BothSidesTests()
    {
        foreach (bool loseAck in new[] { false, true })
        {
            var posted = new List<string>();
            var relay = new Relay(message => { posted.Add(Flat(message)); return true; });
            var outbox = new Outbox();
            var protocol = new Protocol("S", "server1", outbox);
            long now = 0;
            int lost = 0;
            var link = new Link(line =>
            {
                if (loseAck && lost == 0 && line.StartsWith("ack\t")) lost++;
                else protocol.Received(line, now);
            });
            Action<IList<string>> send = lines => { foreach (string line in lines) relay.Receive(link, line, now); };

            outbox.Add("qt5", "question", "Go on?", now);
            send(protocol.Opened(now));
            relay.Work(now);
            for (now = 1000; now <= 40000; now += 1000)
            {
                send(protocol.Tick(now));
                relay.Work(now);
            }
            string name = loseAck ? "protocol: both sides, first ack lost" : "protocol: both sides";
            Check(name, posted.SequenceEqual(new[] { "server1 / qt5: has a question\nGo on?" })
                && outbox.Due(now, true).Count == 0 && !outbox.Stuck(now) && protocol.Answered && !protocol.Dead(now)
                && lost == (loseAck ? 1 : 0));
        }
    }
}
