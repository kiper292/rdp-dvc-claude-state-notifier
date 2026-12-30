using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

static partial class Tests
{
    static void TrackerTests()
    {
        NameTests();
        IdentityTests();
        StatusTests();
        ProjectNameTests();
        TrackerAlertTests();
        DisabledTests();
        RowTests();
        LabelTests();
        ColourTests();
        IconTests();
        ReadingTests();
    }

    static void NameTests()
    {
        string s = Names.Clean("a\tb\n" + new string('x', 60), 40);
        Check("names: no control characters, cut to 40", s.Length == 40 && !s.Any(char.IsControl) && s.StartsWith("a b x"));
        Check("names: a run is one space, ends are trimmed", Names.Clean(" \r\n a \t\u0001 b \n", 40) == "a b");
        Check("names: a surrogate pair is not split", Names.Clean("ab\ud83d\ude00", 3) == "ab");
        Check("names: no space left at the cut", Names.Clean("ab cd", 3) == "ab");
        Check("names: null is empty", Names.Clean(null, 3) == "");
        Check("lines: every kind of line break", Names.CleanLines("a\r\nb\nc\rd\u2028e", 40) == "a\u2028b\u2028c\u2028d\u2028e");
        Check("lines: each line is cleaned", Names.CleanLines("  a \t b  \n\u0001 c", 40) == "a b\u2028c");
        Check("lines: at most one empty line, none at the ends", Names.CleanLines("\n\na\n\n \n\nb\n\n", 40) == "a\u2028\u2028b");
        Check("lines: the cut", Names.CleanLines("abc\ndefg", 6) == "abc\u2026" && Names.CleanLines("abc\ndef", 7) == "abc\u2028def");
        Check("lines: one long line is marked too", Names.CleanLines(new string('x', 100), 10) == new string('x', 9) + "\u2026");
        Check("cut: what fits stays", Names.Cut("ab cd", 5) == "ab cd");
        Check("cut: at the end of a word", Names.Cut("one two three", 9) == "one two\u2026");
        Check("cut: right after a word", Names.Cut("one two three", 8) == "one two\u2026");
        Check("cut: a long word is cut inside", Names.Cut("a " + new string('x', 99), 60) == "a " + new string('x', 57) + "\u2026");
        Check("cut: a surrogate pair is not split", Names.Cut("abc\ud83d\ude00def", 5) == "abc\u2026");
        string cut = Names.Cut(new string('\u0416', 3000), 3000);
        Check("cut: at most 3500 bytes", cut.Length == 1749 && Encoding.UTF8.GetByteCount(cut) <= 3500);
        Check("lines: null is empty", Names.CleanLines(null, 3) == "");
    }

    static void IdentityTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "claude-notifier-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Identity a = Identity.Load(dir), b = Identity.Load(dir);
            Check("identity: no files: no name", a.Name == "");
            Check("identity: the sender id is kept", a.SenderId.Length == 32 && a.SenderId == b.SenderId);

            string name = Path.Combine(dir, "name.txt");
            File.WriteAllText(name, "  server1  \r\nsecond\r\n", new UTF8Encoding(true));
            Check("identity: first line of name.txt, BOM and spaces removed", Identity.Load(dir).Name == "server1");
            File.WriteAllText(name, "  \r\nsecond\r\n");
            Check("identity: blank name.txt: no name", Identity.Load(dir).Name == "");

            // A sender.txt that cannot be written: a directory is in its place.
            string sender = Path.Combine(dir, "sender.txt");
            File.Delete(sender);
            Directory.CreateDirectory(sender);
            Check("identity: an id for this run if it cannot be kept", Identity.Load(dir).SenderId.Length == 32);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    static void StatusTests()
    {
        Check("status: connected", Status.Text("server1", true, false) == "server1: connected");
        Check("status: not connected", Status.Text("server1", false, false) == "server1: not connected");
        Check("status: not connected wins over stuck", Status.Text("server1", false, true) == "server1: not connected");
        Check("status: stuck", Status.Text("server1", true, true) == "server1: phone service not reachable");
        Check("status: without a name", Status.Text("", true, false) == "Claude notifier: connected");
        Check("status: the tooltip is at most 63 characters",
            Status.Tooltip(Status.Text(new string('n', 40), true, true)).Length == 63);
    }

    static void ProjectNameTests()
    {
        Check("project name: the last folder", Names.Project(@"C:\trunk\qt5") == "qt5");
        Check("project name: forward slashes and one at the end", Names.Project("C:/trunk/qt5/") == "qt5");
        Check("project name: a drive", Names.Project(@"C:\") == "C:");
        Check("project name: empty", Names.Project("") == "unknown");
        Check("project name: one line, at most 100 characters",
            Names.Project(@"C:\a" + "\t" + new string('b', 120)) == "a " + new string('b', 98));
        Check("menu text: a single & is shown", Names.MenuText("R&D") == "R&&D");
    }

    // A session as the store would return it.
    static Session Live(string id, string project, State state = State.Working, long alertAt = 0, string reason = "", string text = "", string name = "")
    {
        return new Session { Id = id, Project = project, Name = name, State = state, AlertAt = alertAt, Reason = reason, Text = text };
    }

    class TrackerRig
    {
        public readonly Outbox Outbox = new Outbox();
        public readonly Tracker Tracker;
        public IList<Row> Rows;

        public TrackerRig() { Tracker = new Tracker(Outbox); }

        // What this update queued: project, reason and text of each alert.
        public string Update(params Session[] live)
        {
            Rows = Tracker.Update(live, 0);
            var queued = new List<string>();
            foreach (string line in Outbox.Due(0, true))
            {
                string[] f = line.Split('\t');
                queued.Add(f[2] + "|" + f[3] + "|" + f[4]);
                Outbox.Ack(f[1]);
            }
            return string.Join(";", queued);
        }

        public string Names { get { return string.Join(";", Rows.Select(r => r.Name)); } }
    }

    static void TrackerAlertTests()
    {
        const string Qt = @"C:\trunk\qt5";
        var t = new TrackerRig();
        Check("tracker: an alert that is there at the start is not queued",
            t.Update(Live("a", Qt, State.Done, 5, "finished")) == "");
        Check("tracker: a new alert is queued",
            t.Update(Live("a", Qt, State.Waiting, 6, "permission", "Bash: build")) == "qt5|permission|Bash: build");
        Check("tracker: and only once", t.Update(Live("a", Qt, State.Waiting, 6, "permission", "Bash: build")) == "");

        t.Tracker.SendText = false;
        Check("tracker: without the text the field is empty",
            t.Update(Live("a", Qt, State.Waiting, 7, "question", "Which one?")) == "qt5|question|");
        t.Tracker.SendText = true;

        Check("tracker: a new session that began with an alert",
            t.Update(Live("a", Qt, State.Waiting, 7, "question"), Live("b", @"C:\docs", State.Done, 1, "finished")) == "docs|finished|");
        Check("tracker: an alert already hidden by more work", t.Update(Live("a", Qt, State.Working, 8, "finished")) == "qt5|finished|");
        t.Update();
        Check("tracker: a session missing once and back", t.Update(Live("a", Qt, State.Working, 8, "finished")) == "");
        // A time limit is applied on reading only, so the next event brings the older time back.
        t.Update(Live("a", Qt, State.Working, 3, "finished"));
        Check("tracker: an older time does not make it new again", t.Update(Live("a", Qt, State.Done, 8, "finished")) == "");
    }

    static void DisabledTests()
    {
        const string Qt = @"C:\trunk\qt5";
        var t = new TrackerRig();
        t.Update();
        t.Tracker.Enabled = false;
        Check("disabled: a new alert is not queued", t.Update(Live("a", Qt, State.Waiting, 1, "question", "Which one?")) == "");
        Check("disabled: the rows go on", t.Rows.Single().Waiting && t.Rows[0].Text == "has a question");
        t.Tracker.Enabled = true;
        Check("disabled: what came meanwhile is not sent later", t.Update(Live("a", Qt, State.Waiting, 1, "question", "Which one?")) == "");
        Check("disabled: enabled again, a new alert is queued", t.Update(Live("a", Qt, State.Done, 2, "finished")) == "qt5|finished|");

        t.Outbox.Add("qt5", "question", "", 0);
        t.Tracker.Enabled = false;
        Check("disabled: a message that still waits is not sent", t.Outbox.Due(0, true).Count == 0);
        t.Outbox.Add("", "test", "", 0);
        t.Tracker.Enabled = false;
        Check("disabled: a test message is sent", t.Outbox.Due(0, true).Count == 1);

        const string Off = "server1: notifications disabled";
        Check("status: disabled wins over the connection", Status.Text("server1", true, false, false, true) == Off
            && Status.Text("server1", false, true, false, true) == Off);
        Check("status: an error wins over disabled", Status.Text("server1", true, false, true, true) == "server1: error, see error.log");
        Check("status: a problem with the settings", Status.Text("server1", true, false, false, true, "check x") == "server1: check x"
            && Status.Text("server1", true, false, false, false, "check x") == "server1: check x");
        Check("status: an error wins over it", Status.Text("server1", true, false, true, true, "check x") == "server1: error, see error.log");
        Check("status: and so does what keeps messages back", Status.Text("server1", false, false, false, false, "check x") == "server1: not connected"
            && Status.Text("server1", true, true, false, false, "check x") == "server1: phone service not reachable");
        Check("menu text: a capital letter", Names.Capital("has a question") == "Has a question" && Names.Capital("") == "");
        Check("status: grey while disabled", Status.Colour(true, false, true, false, true) == Colour.Grey);
    }

    static void RowTests()
    {
        var t = new TrackerRig();
        Session first = Live("a", @"C:\trunk\qt5"), second = Live("b", @"D:\QT5");
        t.Update(first, second);
        Check("tracker: two sessions in the same folder", t.Names == "qt5;QT5 (2)");
        t.Update(second);
        Check("tracker: the second keeps its name", t.Names == "QT5 (2)");
        t.Update(second, Live("c", @"C:\trunk\qt5"));
        Check("tracker: a new one takes the free name", t.Names == "QT5 (2);qt5");
        second.AlertAt = 1;
        second.Reason = "finished";
        Check("tracker: the alert has the name of the row", t.Update(second) == "QT5 (2)|finished|");

        t = new TrackerRig();
        string folder = @"C:\" + new string('n', 50);
        t.Update(Live("a", folder), Live("b", folder));
        Check("tracker: a long folder name is cut to 40 in the menu", t.Rows[0].Name == new string('n', 39) + "\u2026");
        Check("tracker: the number survives the cut", t.Rows[1].Name == new string('n', 35) + "\u2026 (2)");

        t = new TrackerRig();
        t.Update(Live("a", "a", State.Idle), Live("b", "b", State.Working), Live("c", "c", State.Done, 0, "finished"),
            Live("d", "d", State.Waiting, 0, "permission"));
        Check("tracker: row texts", string.Join(";", t.Rows.Select(r => r.Text)) == "idle;working;finished;needs permission");
        Check("tracker: only the waiting row is waiting", string.Join(";", t.Rows.Select(r => r.Waiting ? "1" : "0")) == "0;0;0;1");

        foreach (string reason in new[] { "finished", "question", "plan", "permission", "input", "error" })
        {
            var r = new Rig();
            r.Hello();
            r.Send("alert\tA\tqt5\t" + reason + "\t");
            r.Drain();
            t = new TrackerRig();
            t.Update(Live("a", "qt5", reason == "finished" ? State.Done : State.Waiting, 0, reason));
            Check("tracker: same words as the plugin for " + reason, r.AllPosted == "server1 / qt5: " + t.Rows[0].Text);
        }
    }

    // A session with a name, as the store would return it.
    static Session Named(string id, string project, string name, long alertAt = 0)
    {
        return Live(id, project, State.Waiting, alertAt, "question", "Which one?", name);
    }

    static void LabelTests()
    {
        const string Qt = @"C:\trunk_qt5", Issue = "GS-5258 issue";
        var t = new TrackerRig();
        t.Update();
        Check("label: the message has the name", t.Update(Named("a", Qt, Issue, 1)) == Issue + "|question|Which one?");
        Check("label: so has the menu", t.Names == Issue);
        t.Tracker.SendText = false;
        Check("label: also without Claude's text", t.Update(Named("a", Qt, Issue, 2)) == Issue + "|question|" && t.Names == Issue);

        const string Long = "GS5351 LWD stage 5.2 time filters and merge export plan";
        t = new TrackerRig();
        t.Update();
        Check("label: a long name is full in the message", t.Update(Named("a", Qt, Long, 1)) == Long + "|question|Which one?");
        Check("label: and cut in the menu", t.Names == "GS5351 LWD stage 5.2 time filters and\u2026");

        string longest = new string('n', 100);
        t = new TrackerRig();
        t.Update(Named("a", Qt, longest));
        Check("label: the number survives the cut in the message",
            t.Update(Named("a", Qt, longest), Named("b", Qt, longest, 1)) == new string('n', 96) + " (2)|question|Which one?");
        Check("label: and the cut in the menu", t.Rows[1].Name == new string('n', 35) + "\u2026 (2)");

        const string Start = "GS5351 LWD stage 5.2 time filters and";
        t = new TrackerRig();
        t.Update(Named("a", Qt, Start + " merge export plan"));
        Check("label: names that are the same once cut are numbered in the message",
            t.Update(Named("a", Qt, Start + " merge export plan"), Named("b", Qt, Start + " merge import plan", 1))
                == Start + " merge import plan (2)|question|Which one?");
        Check("label: and numbered in the menu", t.Rows[0].Name == Start + "\u2026" && t.Rows[1].Name == "GS5351 LWD stage 5.2 time filters\u2026 (2)");
        t.Update(Named("b", Qt, Start + " merge import plan"), Named("c", Qt, Start + " merge other plan"));
        Check("label: a named one keeps its number, a new one takes the free label", t.Rows[0].Name.EndsWith(" (2)") && t.Rows[1].Name == Start + "\u2026");

        t = new TrackerRig();
        t.Update(Named("a", Qt, Start + " merge export plan"), Named("b", Qt, Start + " merge import plan"),
            Named("c", Qt, Start + " merge other plan"));
        Check("label: also when all are new", t.Rows[0].Name == Start + "\u2026" && t.Rows[1].Name.EndsWith("\u2026 (2)")
            && t.Rows[2].Name.EndsWith("\u2026 (3)"));

        // The menu shows no (2) of the first, so only the full labels tell that it is taken.
        Session numbered = Named("a", Qt, Long + " (2)");
        t = new TrackerRig();
        t.Update(numbered);
        Check("label: a name that ends in a number, already known",
            t.Update(numbered, Named("b", Qt, Long, 1)) == Long + " (3)|question|Which one?");
        t = new TrackerRig();
        t.Update();
        Check("label: a name that ends in a number, both new", t.Update(numbered, Named("b", Qt, Long, 1)) == Long + " (3)|question|Which one?");

        const string Branch = "GS-5258 fix feature/GS-5258-time-filters-and-merge";
        t = new TrackerRig();
        t.Update(Named("a", Qt, Branch));
        Check("label: a long word is cut inside, not left out", t.Names == Branch.Substring(0, 39) + "\u2026");

        t = new TrackerRig();
        t.Update(Live("a", @"C:\qt5"), Named("b", Qt, "QT5"));
        Check("label: a name like the folder of another session", t.Names == "qt5;QT5 (2)");

        t = new TrackerRig();
        Session a = Live("a", @"C:\qt5"), b = Live("b", @"C:\qt5"), c = Live("c", @"C:\qt5");
        t.Update(a, b);
        a.Name = "x";
        t.Update(a, b, c);
        Check("label: a new name frees the old label, the others keep theirs", t.Names == "x;qt5 (2);qt5");
        a.Name = "";
        t.Update(a, b);
        Check("label: without its name the folder again", t.Names == "qt5;qt5 (2)");

        var outbox = new Outbox();
        var tracker = new Tracker(outbox);
        tracker.Update(new Session[0], 0);
        tracker.Update(new[] { Live("a", Qt, State.Waiting, 1, "permission", Names.Cut(new string('\u20ac', 3000), 3000), new string('\u20ac', 100)) }, 0);
        string line = outbox.Due(0, true).Single();
        Check("label: the longest one and the longest text fit into 4000 bytes",
            line.Contains(new string('\u20ac', 100) + "\t") && Encoding.UTF8.GetByteCount(line) <= 4000);
    }

    static void ColourTests()
    {
        bool ok = true;
        foreach (bool connected in new[] { false, true })
            foreach (bool stuck in new[] { false, true })
                foreach (bool waiting in new[] { false, true })
                {
                    Colour expected = !connected || stuck ? Colour.Grey : waiting ? Colour.Yellow : Colour.Blue;
                    ok &= Status.Colour(connected, stuck, waiting) == expected;
                }
        Check("status: grey if messages do not get through, else yellow if waiting, else blue", ok);
    }

    // The top of the bubble is what tells the states apart.
    static void IconTests()
    {
        var bubbles = new Dictionary<Colour, Color>
        {
            { Colour.Grey, Color.FromArgb(0x80, 0x80, 0x80) },
            { Colour.Blue, Color.FromArgb(0x1E, 0x6F, 0xFF) },
            { Colour.Yellow, Color.FromArgb(0xFF, 0xC8, 0x00) },
        };
        foreach (var bubble in bubbles)
        {
            bool ok = true;
            foreach (int size in new[] { 16, 20, 24, 32, 40, 48 })
                using (Icon icon = Tray.Picture(bubble.Key, new Size(size, size)))
                using (Bitmap bitmap = icon.ToBitmap())
                    ok &= bitmap.Width == size && bitmap.Height == size
                        && bitmap.GetPixel(size / 2, 0) == bubble.Value && bitmap.GetPixel(0, 0).A == 0;
            Check("icon: " + bubble.Key + " at every size of the tray", ok);
        }
    }

    static void ReadingTests()
    {
        const string Said = "server1: error, see error.log";
        Check("status: an error wins", Status.Text("server1", true, false, true) == Said
            && Status.Text("server1", false, true, true) == Said);
        Check("status: the tooltip keeps the end of an error",
            Status.Tooltip(Status.Text(new string('n', 40), true, false, true)).EndsWith("error, see error.log"));
        Check("status: grey after an error", Status.Colour(true, false, true, true) == Colour.Grey);

        var written = new List<Exception>();
        var reading = new Reading(written.Add);
        Action fine = () => { };
        Action bug = () => { throw new InvalidOperationException(); };
        Action busy = () => { throw new IOException(); };
        Action denied = () => { throw new UnauthorizedAccessException(); };

        reading.Try(bug, 0);
        Check("reading: an unexpected exception fails at once", reading.Failed && written.Count == 1);
        reading.Try(busy, 500);
        Check("reading: and lasts until a read succeeds", reading.Failed);
        reading.Try(fine, 1000);
        Check("reading: a read that succeeds ends it", !reading.Failed);

        written.Clear();
        reading.Try(busy, 2000);
        reading.Try(denied, 31999);
        Check("reading: a file in the way only skips the tick", !reading.Failed && written.Count == 0);
        reading.Try(busy, 32000);
        Check("reading: not for 30 s", reading.Failed && written.Count == 1 && written[0] is IOException);
        reading.Try(fine, 32500);
        reading.Try(denied, 40000);
        reading.Try(denied, 69999);
        Check("reading: the 30 s start over after a success", !reading.Failed);
        reading.Try(denied, 70000);
        Check("reading: access denied for 30 s too", reading.Failed);
    }
}
