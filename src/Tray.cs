// The tray icon and its menu.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Of the tray icon.
enum Colour { Grey, Blue, Yellow }

static class Status
{
    const int TooltipLength = 63;       // the most a tray icon takes

    public static string Text(string name, bool connected, bool stuck)
    {
        return (name == "" ? "Claude notifier" : name) + ": " +
            (!connected ? "not connected" : stuck ? "phone service not reachable" : "connected");
    }

    public static string Tooltip(string text) { return Names.Clean(text, TooltipLength); }

    // Grey: messages do not get through, which matters more than a session that waits.
    public static Colour Colour(bool connected, bool stuck, bool waiting)
    {
        return !connected || stuck ? global::Colour.Grey : waiting ? global::Colour.Yellow : global::Colour.Blue;
    }
}

class Tray : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    readonly string name;
    readonly Store store;
    readonly Outbox outbox;
    readonly ChannelThread channel;
    readonly Func<long> clock;
    readonly Tracker tracker;
    readonly string textOff;            // this file is there while the text is not to be sent
    IList<Row> rows = new Row[0];
    bool failed;                        // an unexpected error has been written down

    readonly Icon grey = Dot(Color.FromArgb(0x80, 0x80, 0x80));
    readonly Icon blue = Dot(Color.FromArgb(0x1E, 0x6F, 0xFF));
    readonly Icon yellow = Dot(Color.FromArgb(0xFF, 0xC8, 0x00));

    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripSeparator rowsEnd = new ToolStripSeparator();     // the rows of the sessions are above it
    readonly ToolStripMenuItem sendText = new ToolStripMenuItem("Send Claude's text") { CheckOnClick = true };
    readonly NotifyIcon icon = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

    public Tray(string name, Store store, Outbox outbox, ChannelThread channel, Func<long> clock)
    {
        this.name = name;
        this.store = store;
        this.outbox = outbox;
        this.channel = channel;
        this.clock = clock;
        textOff = Path.Combine(store.Dir, "text-off");
        tracker = new Tracker(outbox) { SendText = !TextIsOff() };

        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(rowsEnd);
        sendText.Checked = tracker.SendText;
        sendText.CheckedChanged += (s, e) => KeepTextChoice();
        menu.Items.Add(sendText);
        menu.Items.Add("Send test message", null, (s, e) => this.outbox.Add("", "test", "", this.clock()));
        menu.Items.Add("Exit", null, (s, e) => ExitThread());

        icon.ContextMenuStrip = menu;
        // The menu is filled when it opens. A button that goes down comes first: the menu is placed
        // by its size before Opening is raised.
        icon.MouseDown += (s, e) => Fill();
        menu.Opening += (s, e) => Fill();
        icon.MouseUp += OnMouseUp;
        Tick();
        Fill();
        icon.Visible = true;
        timer.Tick += (s, e) => Tick();
        timer.Start();
    }

    // Reads the sessions, queues their alerts and brings the icon and the tooltip up to date.
    void Tick()
    {
        try
        {
            try { rows = tracker.Update(store.Load(), clock()); }
            catch (IOException) { }                     // the next tick tries again
            catch (UnauthorizedAccessException) { }

            bool connected = channel.Connected, stuck = outbox.Stuck(clock());
            Colour colour = Status.Colour(connected, stuck, rows.Any(r => r.Waiting));
            icon.Icon = colour == Colour.Grey ? grey : colour == Colour.Yellow ? yellow : blue;
            icon.Text = Status.Tooltip(Status.Text(name, connected, stuck));
        }
        // A mistake in this program. Left to Windows Forms it would bring up a dialog twice a second,
        // so the first one is written down and the program goes on.
        catch (Exception e) { WriteDown(e); }
    }

    void WriteDown(Exception e)
    {
        if (failed) return;
        failed = true;
        try { File.WriteAllText(Path.Combine(store.Dir, "error.log"), DateTime.Now + "\r\n" + e); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Brings the status line and the rows of the sessions up to date.
    void Fill()
    {
        status.Text = Names.MenuText(Status.Text(name, channel.Connected, outbox.Stuck(clock())));

        const int first = 2;        // after the status line and its separator
        while (menu.Items[first] != rowsEnd)
        {
            ToolStripItem old = menu.Items[first];
            menu.Items.RemoveAt(first);
            old.Dispose();
        }
        int at = first;
        foreach (Row row in rows)
            menu.Items.Insert(at++, new ToolStripMenuItem(Names.MenuText(row.Name)) { ShortcutKeyDisplayString = row.Text });
        if (rows.Count == 0) menu.Items.Insert(at, new ToolStripMenuItem("no sessions") { Enabled = false });
        menu.PerformLayout();
    }

    // True also if it cannot be told: better no text than text the user has turned off.
    bool TextIsOff()
    {
        try
        {
            File.GetAttributes(textOff);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    // If it cannot be kept, the choice lasts for this run.
    void KeepTextChoice()
    {
        tracker.SendText = sendText.Checked;
        try
        {
            if (sendText.Checked) File.Delete(textOff);
            else
            {
                Directory.CreateDirectory(store.Dir);
                File.WriteAllBytes(textOff, new byte[0]);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The right button opens the menu by itself. NotifyIcon's own way of showing it also closes it on
    // a click elsewhere, and is not public.
    void OnMouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(icon, null);
    }

    static Icon Dot(Color color)
    {
        Size size = SystemInformation.SmallIconSize;
        using (var bitmap = new Bitmap(size.Width, size.Height))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(color))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, 1, 1, size.Width - 2, size.Height - 2);
            }
            return Icon.FromHandle(bitmap.GetHicon());      // to be destroyed by us
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            icon.Visible = false;       // or the dot stays in the tray until the mouse passes over it
            icon.Dispose();
            menu.Dispose();
            foreach (Icon dot in new[] { grey, blue, yellow })
            {
                DestroyIcon(dot.Handle);
                dot.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
