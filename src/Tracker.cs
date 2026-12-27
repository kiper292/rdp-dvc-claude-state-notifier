// Who this PC is, and how text that goes on the channel is cleaned.
using System;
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
