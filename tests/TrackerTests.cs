using System;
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
    }

    static void NameTests()
    {
        string s = Names.Clean("a\tb\n" + new string('x', 60), 40);
        Check("names: no control characters, cut to 40", s.Length == 40 && !s.Any(char.IsControl) && s.StartsWith("a b x"));
        Check("names: a run is one space, ends are trimmed", Names.Clean(" \r\n a \t\u0001 b \n", 40) == "a b");
        Check("names: a surrogate pair is not split", Names.Clean("ab\ud83d\ude00", 3) == "ab");
        Check("names: no space left at the cut", Names.Clean("ab cd", 3) == "ab");
        Check("names: null is empty", Names.Clean(null, 3) == "");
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
}
