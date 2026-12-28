// The remote PC side of the protocol: which lines to send and when, without any I/O.
// The time is passed in, in milliseconds.
using System;
using System.Collections.Generic;

// Alerts waiting for their ack.
class Outbox
{
    const long ResendAfter = 15000, StuckAfter = 30000, DropAfter = 600000;
    const int ShortLength = 200;

    class Item
    {
        public string Id, Line, ShortLine;
        public long Added;
        public long? FirstSent, LastSent;       // null until sent
    }

    readonly object gate = new object();
    readonly List<Item> items = new List<Item>();   // oldest first
    bool lost;                                      // a sent alert was dropped, and no ack since

    // Project and text arrive already cleaned and cut.
    public void Add(string project, string reason, string text, long now)
    {
        string id = Guid.NewGuid().ToString("N");
        string start = "alert\t" + id + "\t" + project + "\t" + reason + "\t";
        var item = new Item { Id = id, Line = start + text, ShortLine = start + Names.Cut(text, ShortLength), Added = now };
        lock (gate) items.Add(item);
    }

    public void Clear() { lock (gate) items.Clear(); }

    // The lines to send now; they count as sent.
    public IList<string> Due(long now, bool newChannel)
    {
        var lines = new List<string>();
        lock (gate)
        {
            DropOld(now);
            foreach (Item item in items)
            {
                if (!newChannel && item.LastSent != null && now - item.LastSent < ResendAfter) continue;
                // Without an answer, the text may have been too long: older plugins ignore long lines.
                lines.Add(item.LastSent == null ? item.Line : item.ShortLine);
                item.LastSent = now;
                if (item.FirstSent == null) item.FirstSent = now;
            }
        }
        return lines;
    }

    public void Ack(string id)
    {
        lock (gate)
        {
            if (items.RemoveAll(i => i.Id == id) > 0) lost = false;
        }
    }

    // True if messages are not reaching the phone.
    public bool Stuck(long now)
    {
        lock (gate)
        {
            DropOld(now);
            return lost || items.Exists(i => i.FirstSent != null && now - i.FirstSent >= StuckAfter);
        }
    }

    void DropOld(long now)
    {
        items.RemoveAll(i =>
        {
            if (now - i.Added < DropAfter) return false;
            if (i.FirstSent != null) lost = true;
            return true;
        });
    }
}

// What goes over one channel after another.
class Protocol
{
    const long BeatEvery = 10000, DeadAfter = 30000;

    readonly string hello;
    readonly Outbox outbox;
    readonly object gate = new object();
    long beatSent, heard;       // heard: the last beat reply, or the opening of the channel
    bool answered;

    public Protocol(string senderId, string name, Outbox outbox)
    {
        hello = "hello\t1\t" + senderId + "\t" + name;
        this.outbox = outbox;
    }

    // The plugin has answered a beat on the current channel.
    public bool Answered { get { lock (gate) return answered; } }

    // The first lines on a new channel.
    public IList<string> Opened(long now)
    {
        lock (gate)
        {
            beatSent = heard = now;
            answered = false;
        }
        var lines = new List<string> { hello, "beat" };
        lines.AddRange(outbox.Due(now, true));
        return lines;
    }

    public IList<string> Tick(long now)
    {
        var lines = new List<string>();
        lock (gate)
        {
            if (now - beatSent >= BeatEvery)
            {
                beatSent = now;
                lines.Add("beat");
            }
        }
        lines.AddRange(outbox.Due(now, false));
        return lines;
    }

    public void Received(string line, long now)
    {
        if (line == "beat")
        {
            lock (gate)
            {
                heard = now;
                answered = true;
            }
        }
        else if (line.StartsWith("ack\t", StringComparison.Ordinal)) outbox.Ack(line.Substring(4));
    }

    // The plugin has stopped answering: the channel is to be opened again.
    public bool Dead(long now)
    {
        lock (gate) return now - heard >= DeadAfter;
    }
}
