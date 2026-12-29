using System;

static partial class Tests
{
    static int failures;

    static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
        if (!ok) failures++;
    }

    static int Main()
    {
        RelayTests();
        ProtocolTests();
        TrackerTests();
        ChannelTests();
        CoreTests();
        SettingsTests();
        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
