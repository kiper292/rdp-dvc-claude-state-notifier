// claude-notifier.exe: a tray icon in the RDP session that sends Claude's messages to the main PC.
// As "claude-notifier.exe hook" it is run by Claude Code's hooks and notes what Claude is doing.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Claude notifier")]

static class Program
{
    static string StateDir()
    {
        string dir = Environment.GetEnvironmentVariable("CLAUDE_NOTIFIER_DIR");
        return !string.IsNullOrEmpty(dir) ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-notifier");
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Apart, so that a hook, which runs on every tool call, loads nothing of the tray program.
        if (args.Length > 0 && args[0] == "hook") Hook();
        else ShowTray();
        return 0;
    }

    static void ShowTray()
    {
        bool first;
        using (new Mutex(true, @"Local\claude-notifier", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();

            string dir = StateDir();
            Identity identity = Identity.Load(dir);
            Stopwatch watch = Stopwatch.StartNew();
            Func<long> clock = () => watch.ElapsedMilliseconds;
            var outbox = new Outbox();
            var channel = new ChannelThread(new Protocol(identity.SenderId, identity.Name, outbox), clock);
            channel.Start();
            var settings = new Settings(Path.Combine(Application.StartupPath, Settings.FileName));
            using (var tray = new Tray(identity.Name, settings, new Store(dir), outbox, channel, clock)) Application.Run(tray);
            channel.Stop();
        }
    }

    // Runs inside Claude Code: whatever happens, stay silent and exit 0.
    static void Hook()
    {
        try
        {
            string json;
            using (var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8)) json = reader.ReadToEnd();
            int pid;
            int.TryParse(Environment.GetEnvironmentVariable("CLAUDE_PID"), out pid);
            new Store(StateDir()).HandleEvent(json, pid, Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR"));
        }
        catch (Exception) { }
    }
}
