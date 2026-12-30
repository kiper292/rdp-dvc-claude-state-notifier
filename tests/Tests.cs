using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

static partial class Tests
{
    static int failures;

    static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
        if (!ok) failures++;
    }

    // Of the programs next to this one, as Windows shows them.
    static void VersionTests()
    {
        string here = Assembly.GetExecutingAssembly().Location;
        string version = FileVersionInfo.GetVersionInfo(here).FileVersion;
        Check("version: there is one", version != "0.0.0.0");
        foreach (string[] file in new[] { new[] { "claude-notifier.exe", "Claude notifier" },
            new[] { "claude-notifier-plugin.exe", "Claude notifier plugin for mstsc" } })
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(Path.Combine(Path.GetDirectoryName(here), file[0]));
            Check("version: " + file[0], info.FileVersion == version && info.ProductVersion == version
                && info.ProductName == "claude-notifier" && info.FileDescription == file[1]);
        }
    }

    static int Main()
    {
        RelayTests();
        ProtocolTests();
        TrackerTests();
        ChannelTests();
        CoreTests();
        SettingsTests();
        VersionTests();
        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
