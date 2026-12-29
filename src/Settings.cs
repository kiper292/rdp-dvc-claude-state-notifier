// claude-notifier.json, next to claude-notifier.exe: what the ticks in the menu are set to. The user can
// also edit it while the program runs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

class Settings
{
    public const string FileName = "claude-notifier.json";
    const string DisableKey = "disableNotifications", TextKey = "sendText";

    readonly string path;
    string last;                        // what the file said when it was last read or written
    bool wrong, unsaved;

    public Settings(string path)
    {
        this.path = path;
        if (IsThere(path))
        {
            // Until something valid is read: better nothing sent than something the user has turned off.
            Disabled = wrong = true;
            Refresh();
        }
        else
        {
            SendText = true;
            Save();
        }
    }

    // Nothing is sent but test messages.
    public bool Disabled { get; private set; }

    // Whether messages carry what Claude said.
    public bool SendText { get; private set; }

    // For the menu, null if there is none. After a mistake in the file the last valid values stay in use, and
    // the file is left alone until the user corrects it or changes something in the menu.
    public string Problem
    {
        get { return unsaved ? "cannot write " + FileName : wrong ? "check " + FileName : null; }
    }

    // Takes over what the user has changed in the file. One that is gone or in the way changes nothing.
    public void Refresh()
    {
        if (unsaved)
        {
            Save();                     // what the menu shows counts, not the older file
            return;
        }
        string text;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file, Encoding.UTF8))
                text = reader.ReadToEnd();
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        if (text == last) return;
        last = text;
        wrong = !Take(text);
    }

    public void SetDisabled(bool value)
    {
        Refresh();                      // so that an edit of the other one is not lost
        Disabled = value;
        Save();
    }

    public void SetSendText(bool value)
    {
        Refresh();
        SendText = value;
        Save();
    }

    // All or nothing: a mistyped name must not turn on what the user meant to turn off.
    bool Take(string text)
    {
        Dictionary<string, object> root;
        try { root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text); }
        catch (Exception) { return false; }
        if (root == null || root.Any(e => !(e.Value is bool) || (e.Key != DisableKey && e.Key != TextKey))) return false;
        object value;
        Disabled = root.TryGetValue(DisableKey, out value) && (bool)value;
        SendText = !root.TryGetValue(TextKey, out value) || (bool)value;
        return true;
    }

    // If it cannot be written, the values last for this run, and Refresh tries again.
    void Save()
    {
        Func<bool, string> flag = b => b ? "true" : "false";
        string text = "{\r\n  \"" + DisableKey + "\": " + flag(Disabled) + ",\r\n  \"" + TextKey + "\": " + flag(SendText) + "\r\n}\r\n";
        unsaved = true;
        try { File.WriteAllText(path, text); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        last = text;
        wrong = unsaved = false;
    }

    // True also if it cannot be told.
    static bool IsThere(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}
