// Who this PC is, how text that goes on the channel or into the menu is cleaned, and what the
// sessions mean for the menu and the phone.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

static class Names
{
    // Every run of white space and control characters as one space, trimmed, and at most max long
    // without ending in half a surrogate pair.
    public static string Clean(string text, int max)
    {
        var s = new StringBuilder();
        bool space = false;
        foreach (char c in text ?? "")
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = s.Length > 0;
                continue;
            }
            if (space) s.Append(' ');
            space = false;
            s.Append(c);
        }
        if (s.Length > max) s.Length = max > 0 && char.IsHighSurrogate(s[max - 1]) ? max - 1 : max;
        return s.ToString().TrimEnd(' ');
    }

    // Marks a line break inside a text. A real one would end a line of the state file, and the plugin
    // takes control characters out.
    public const char LineBreak = '\u2028';

    // Like Clean, but keeps the line breaks, and at most one empty line in a row: Markdown needs both.
    public static string CleanLines(string text, int max)
    {
        var s = new StringBuilder();
        bool empty = false;
        foreach (string line in (text ?? "").Replace("\r\n", "\n").Split('\n', '\r', LineBreak, '\u2029'))
        {
            string clean = Clean(line, max + 2);        // so that Cut sees that there was more
            if (clean == "")
            {
                empty = s.Length > 0;
                continue;
            }
            if (s.Length > 0) s.Append(LineBreak);
            if (empty) s.Append(LineBreak);
            empty = false;
            s.Append(clean);
            if (s.Length > max) break;
        }
        return Cut(s.ToString(), max);
    }

    // At most max characters and 3500 bytes, which leaves room below ntfy's 4096. A cut is marked, and
    // made at the end of a word if one is near.
    public static string Cut(string text, int max, int near = 30)
    {
        const int Bytes = 3500;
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
            for (int i = end - 1; i > 0 && i >= end - near; i--)
                if (char.IsWhiteSpace(text[i]))
                {
                    end = i;
                    break;
                }
        return text.Substring(0, end).TrimEnd() + "\u2026";
    }

    public const int LabelLength = 100;     // of a session on the phone, as the plugin cuts it
    public const int MenuLength = 40;       // of a session in the menu

    // The last part of the folder's path.
    public static string Project(string path)
    {
        string folder = (path ?? "").TrimEnd('\\', '/');
        string last = Clean(folder.Substring(folder.LastIndexOfAny(new[] { '\\', '/' }) + 1), LabelLength);
        return last == "" ? "unknown" : last;
    }

    // A single & in a menu only underlines the next letter.
    public static string MenuText(string text) { return text.Replace("&", "&&"); }

    // With a capital letter at the start.
    public static string Capital(string text) { return text == "" ? "" : char.ToUpperInvariant(text[0]) + text.Substring(1); }
}

class Identity
{
    const int NameLength = 40;

    public string SenderId { get; private set; }
    public string Name { get; private set; }

    public static Identity Load(string dir)
    {
        return new Identity
        {
            SenderId = LoadId(dir),
            Name = LoadName(Path.Combine(dir, "name.txt"))
        };
    }

    // Random, made once and kept in sender.txt. If it cannot be kept, it lasts for this run.
    static string LoadId(string dir)
    {
        string path = Path.Combine(dir, "sender.txt");
        try
        {
            Guid kept;
            if (File.Exists(path) && Guid.TryParseExact(File.ReadAllText(path).Trim(), "N", out kept))
                return kept.ToString("N");
        }
        catch (Exception) { }

        string id = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, id);
        }
        catch (Exception) { }
        return id;
    }

    // The first line of name.txt, "" without one: the main PC then uses the name of the connection. The
    // computer name is never used, the phone service is public.
    static string LoadName(string path)
    {
        string name = "";
        try
        {
            if (File.Exists(path))
            {
                using (var reader = new StreamReader(path, Encoding.UTF8)) name = Names.Clean(reader.ReadLine(), NameLength);
            }
        }
        catch (Exception) { }
        return name;
    }
}

// One session in the menu.
class Row
{
    public string Name, Text;
    public bool Waiting;
}

// What a session is called: by its name, or else by its folder.
class Label
{
    public string Source;       // what it was made from
    public string Full, Menu;   // for the phone, and cut for the menu
}

// Turns the live sessions into menu rows and queues a message for each new alert.
// Used by one thread only.
class Tracker
{
    // The plugin's words for the reasons: the menu says what the phone says.
    static readonly Dictionary<string, string> Waits = new Dictionary<string, string>
    {
        { "question", "has a question" },
        { "plan", "has a plan to approve" },
        { "permission", "needs permission" },
        { "input", "needs your input" },
        { "error", "stopped by an API error" }
    };

    readonly Outbox outbox;
    // The last alert of every session ever seen: one that is missed once does not alert again.
    readonly Dictionary<string, long> alerted = new Dictionary<string, long>();
    Dictionary<string, Label> labels = new Dictionary<string, Label>();      // of the live sessions
    bool started;       // what is there at the first update is old news
    bool enabled = true;

    public Tracker(Outbox outbox)
    {
        this.outbox = outbox;
        SendText = true;
    }

    // Whether alerts carry what Claude said.
    public bool SendText { get; set; }

    // While false, alerts are dropped, also those that still wait to be sent. None is sent later.
    public bool Enabled
    {
        get { return enabled; }
        set
        {
            if (enabled && !value) outbox.Clear();      // only once: a test message comes through
            enabled = value;
        }
    }

    public IList<Row> Update(IList<Session> live, long now)
    {
        // A session keeps its label until its name, or without one its folder, changes, so those that have one go first.
        var kept = new Dictionary<string, Label>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedInMenu = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Session s in live)
        {
            Label label;
            if (!labels.TryGetValue(s.Id, out label) || label.Source != Source(s)) continue;
            kept[s.Id] = label;
            used.Add(label.Full);
            usedInMenu.Add(label.Menu);
        }
        labels = kept;

        var rows = new List<Row>();
        foreach (Session s in live)
        {
            Label label;
            if (!labels.TryGetValue(s.Id, out label)) labels[s.Id] = label = Free(Source(s), used, usedInMenu);
            rows.Add(new Row { Name = label.Menu, Text = Describe(s), Waiting = s.State == State.Waiting });

            long last;
            alerted.TryGetValue(s.Id, out last);
            if (s.AlertAt <= last) continue;
            alerted[s.Id] = s.AlertAt;
            if (started && enabled) outbox.Add(label.Full, s.Reason, SendText ? s.Text : "", now);
        }
        started = true;
        return rows;
    }

    static string Source(Session s) { return s.Name != "" ? s.Name : Names.Project(s.Project); }

    // Numbered if another session has the same, or looks the same in the menu. The number is never cut off.
    static Label Free(string source, HashSet<string> used, HashSet<string> usedInMenu)
    {
        for (int i = 1; ; i++)
        {
            string number = i == 1 ? "" : " (" + i + ")";
            string full = Names.Clean(source, Names.LabelLength - number.Length) + number;
            string menu = Names.Cut(source, Names.MenuLength - number.Length, 10) + number;
            if (used.Contains(full) || usedInMenu.Contains(menu)) continue;
            used.Add(full);
            usedInMenu.Add(menu);
            return new Label { Source = source, Full = full, Menu = menu };
        }
    }

    static string Describe(Session s)
    {
        if (s.State == State.Idle) return "idle";
        if (s.State == State.Working) return "working";
        if (s.State == State.Done) return "finished";
        string words;
        return Waits.TryGetValue(s.Reason, out words) ? words : Waits["input"];
    }
}
