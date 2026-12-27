// claude-notifier.exe: a tray icon in the RDP session that sends Claude's messages to the main PC.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    static string StateDir()
    {
        string dir = Environment.GetEnvironmentVariable("CLAUDE_NOTIFIER_DIR");
        return !string.IsNullOrEmpty(dir) ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-notifier");
    }

    [STAThread]
    static void Main()
    {
        bool first;
        using (new Mutex(true, @"Local\claude-notifier", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();

            Identity identity = Identity.Load(StateDir());
            Stopwatch watch = Stopwatch.StartNew();
            Func<long> clock = () => watch.ElapsedMilliseconds;
            var outbox = new Outbox();
            var channel = new ChannelThread(new Protocol(identity.SenderId, identity.Name, outbox), clock);
            channel.Start();
            using (var tray = new Tray(identity.Name, outbox, channel, clock)) Application.Run(tray);
            channel.Stop();
        }
    }
}
