// The tray icon and its menu.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class Status
{
    const int TooltipLength = 63;       // the most a tray icon takes

    public static string Text(string name, bool connected, bool stuck)
    {
        return (name == "" ? "Claude notifier" : name) + ": " +
            (!connected ? "not connected" : stuck ? "phone service not reachable" : "connected");
    }

    public static string Tooltip(string text) { return Names.Clean(text, TooltipLength); }
}

class Tray : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    readonly string name;
    readonly Outbox outbox;
    readonly ChannelThread channel;
    readonly Func<long> clock;

    readonly Icon grey = Dot(Color.FromArgb(0x80, 0x80, 0x80));
    readonly Icon blue = Dot(Color.FromArgb(0x1E, 0x6F, 0xFF));
    readonly Icon yellow = Dot(Color.FromArgb(0xFF, 0xC8, 0x00));

    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
    readonly NotifyIcon icon = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

    public Tray(string name, Outbox outbox, ChannelThread channel, Func<long> clock)
    {
        this.name = name;
        this.outbox = outbox;
        this.channel = channel;
        this.clock = clock;

        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Send test message", null, (s, e) => this.outbox.Add("", "test", "", this.clock()));
        menu.Items.Add("Exit", null, (s, e) => ExitThread());

        icon.ContextMenuStrip = menu;
        icon.MouseUp += OnMouseUp;
        Show();
        icon.Visible = true;
        timer.Tick += (s, e) => Show();
        timer.Start();
    }

    // Brings the icon, the tooltip and the status line up to date.
    void Show()
    {
        bool connected = channel.Connected, stuck = outbox.Stuck(clock());
        string text = Status.Text(name, connected, stuck);
        icon.Icon = connected && !stuck ? blue : grey;
        icon.Text = Status.Tooltip(text);
        status.Text = text.Replace("&", "&&");     // a single & only underlines the next letter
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
