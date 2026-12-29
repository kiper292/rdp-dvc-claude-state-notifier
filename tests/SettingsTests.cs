using System;
using System.IO;

static partial class Tests
{
    static void SettingsTests()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-notifier-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, Settings.FileName);
        Directory.CreateDirectory(root);
        try
        {
            const string Mistake = "check claude-notifier.json", Unwritten = "cannot write claude-notifier.json";
            Func<Settings, bool, bool, bool, bool> has = (x, off, text, wrong) =>
                x.Disabled == off && x.SendText == text && x.Problem == (wrong ? Mistake : null);
            Func<bool, bool, string> json = (off, text) => "{\r\n  \"disableNotifications\": " + (off ? "true" : "false") +
                ",\r\n  \"sendText\": " + (text ? "true" : "false") + "\r\n}\r\n";

            var s = new Settings(path);
            Check("settings: a new file has the defaults", has(s, false, true, false) && File.ReadAllText(path) == json(false, true));

            s.SetDisabled(true);
            s.SetSendText(false);
            Check("settings: a tick is written", has(s, true, false, false) && File.ReadAllText(path) == json(true, false));
            Check("settings: and read at the next start", has(new Settings(path), true, false, false));

            File.WriteAllText(path, "{\"disableNotifications\":true,\"sendText\":true}");
            s.Refresh();
            Check("settings: an edit counts", has(s, true, true, false));
            File.WriteAllText(path, "{\"disableNotifications\":false,\"sendText\":true}");
            s.SetSendText(false);
            Check("settings: a tick keeps an edit just made", has(s, false, false, false) && File.ReadAllText(path) == json(false, false));

            foreach (string wrong in new[] { "", "{", "[]", "5", "{\"sendtext\":true}", "{\"sendText\":\"false\"}", "{\"disableNotifications\":1}" })
            {
                File.WriteAllText(path, json(true, false));
                s.Refresh();
                File.WriteAllText(path, wrong);
                s.Refresh();
                Check("settings: the last valid values stay: " + wrong, has(s, true, false, true) && File.ReadAllText(path) == wrong);
                var t = new Settings(path);
                Check("settings: nothing is sent without valid ones: " + wrong, has(t, true, false, true) && File.ReadAllText(path) == wrong);
            }
            s.SetSendText(true);
            Check("settings: a tick mends the file", has(s, true, true, false) && File.ReadAllText(path) == json(true, true));

            File.WriteAllText(path, "{\"sendText\":false}");
            s.Refresh();
            Check("settings: a missing line is the default", has(s, false, false, false));

            File.Delete(path);
            s.Refresh();
            Check("settings: the values stay without the file", has(s, false, false, false) && !File.Exists(path));

            File.WriteAllText(path, json(false, true));
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                s.Refresh();
                Check("settings: a locked file changes nothing", has(s, false, false, false));
                s.SetDisabled(true);
                Check("settings: a tick that cannot be written lasts", s.Disabled && !s.SendText && s.Problem == Unwritten);
                s.Refresh();
                Check("settings: also at the next look", s.Disabled && !s.SendText && s.Problem == Unwritten);
            }
            s.Refresh();
            Check("settings: it is written as soon as that is possible", has(s, true, false, false) && File.ReadAllText(path) == json(true, false));

            File.WriteAllText(path, json(false, true));
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                s = new Settings(path);
                Check("settings: locked at the start, nothing is sent", has(s, true, false, true));
            }
            s.Refresh();
            Check("settings: and read later", has(s, false, true, false));

            string nowhere = Path.Combine(root, "missing", Settings.FileName);
            s = new Settings(nowhere);
            s.SetSendText(false);
            s.Refresh();
            Check("settings: without a file the choice lasts", !s.Disabled && !s.SendText && s.Problem == Unwritten);
        }
        finally { Directory.Delete(root, true); }
    }
}
