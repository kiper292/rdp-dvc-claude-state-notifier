// Claude's state: what the hook writes for each session and the tray program reads.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

enum State { Idle, Working, Waiting, Done }

class Session
{
    public string Id;
    public State State;
    public bool Question;      // waiting on a question or plan, not on a permission prompt
    public int Pid;            // Claude's process, 0 if unknown
    public string Cwd = "";
    public State Alert;        // the last event the user must hear about, and when it came
    public long AlertAt;
    public long DoneAfter;     // only a shell command is running: finished at this time anyway, 0 = no limit
    public DateTime Started;
    public DateTime Written;
}

// Turns Claude Code hook events into a session state.
static class Rules
{
    static readonly string[] WaitingNotifications = { "permission_prompt", "elicitation_dialog", "elicitation_url_dialog" };
    static readonly string[] QuestionTools = { "AskUserQuestion", "ExitPlanMode" };
    static readonly string[] OverStatuses = { "completed", "failed", "killed", "stopped" };

    // Returns null when the session has ended.
    public static Session Apply(Session old, IDictionary<string, object> ev, int pid)
    {
        State state = old == null ? State.Idle : old.State;
        bool question = old != null && old.Question;
        bool alert = false;
        long doneAfter = old == null ? 0 : old.DoneAfter;   // kept by events that say nothing about the turn

        switch (Text(ev, "hook_event_name"))
        {
            case "SessionEnd":
                return null;
            case "SessionStart":
                // Compaction also sends SessionStart, in the middle of a turn.
                if (Text(ev, "source") != "compact") { state = State.Idle; question = false; doneAfter = 0; }
                break;
            case "UserPromptSubmit":
                state = State.Working; question = false; doneAfter = 0;
                break;
            case "PreToolUse":
                if (QuestionTools.Contains(Text(ev, "tool_name"))) { state = State.Waiting; question = alert = true; doneAfter = 0; }
                break;
            case "Notification":
                // A question also sends a permission_prompt a little later; that is not news.
                if (WaitingNotifications.Contains(Text(ev, "notification_type"))) { state = State.Waiting; alert = !question; doneAfter = 0; }
                break;
            case "PostToolUse":
            case "PostToolUseFailure":
                // A background subagent keeps working while the user is being asked something.
                if (!(question && ev.ContainsKey("agent_id"))) { state = State.Working; question = false; doneAfter = 0; }
                break;
            case "Stop":
                var running = Running(ev);
                state = running.Count > 0 ? State.Working : State.Done; question = false; alert = state == State.Done;
                bool onlyShells = running.Count > 0 && running.All(t => t.ContainsKey("command"));
                doneAfter = onlyShells ? DateTime.UtcNow.AddMinutes(ShellMinutes).Ticks : 0;
                break;
            case "StopFailure":
                state = State.Waiting; question = false; alert = true; doneAfter = 0;
                break;
            case "Interrupt":
                state = State.Idle; question = false; doneAfter = 0;
                break;
        }
        long lastAlert = old == null ? 0 : old.AlertAt;
        return new Session
        {
            State = state,
            Question = question,
            Alert = alert ? state : (old == null ? State.Idle : old.Alert),
            AlertAt = alert ? Math.Max(DateTime.UtcNow.Ticks, lastAlert + 1) : lastAlert,
            DoneAfter = doneAfter,
            Pid = pid,
            Cwd = Text(ev, "cwd") != "" ? Text(ev, "cwd") : (old == null ? "" : old.Cwd),
            Started = old == null ? DateTime.UtcNow : old.Started
        };
    }

    // A build ends and Claude goes on, but a server never does and would hide that Claude is done.
    const int ShellMinutes = 180;   // longer than the longest build

    public static void Expire(Session s, DateTime now)
    {
        if (s.DoneAfter == 0 || now.Ticks < s.DoneAfter) return;
        s.State = s.Alert = State.Done;
        s.AlertAt = s.DoneAfter;
        s.DoneAfter = 0;
    }

    // Claude resumes by itself when a background task ends.
    static List<IDictionary<string, object>> Running(IDictionary<string, object> ev)
    {
        object tasks;
        if (!ev.TryGetValue("background_tasks", out tasks) || !(tasks is IEnumerable)) return new List<IDictionary<string, object>>();
        return ((IEnumerable)tasks).OfType<IDictionary<string, object>>().Where(t => !OverStatuses.Contains(Text(t, "status"))).ToList();
    }

    public static string Text(IDictionary<string, object> ev, string key)
    {
        object value;
        return ev.TryGetValue(key, out value) && value is string ? (string)value : "";
    }
}

// One small text file per session: state, question flag, pid, start time, alert, alert time,
// folder, time limit. A lock per session keeps simultaneous hooks and the tray program out of each other's way.
class Store
{
    static readonly Regex ValidId = new Regex("^[A-Za-z0-9-]{1,64}$");
    readonly string dir;
    readonly Func<int, bool> alive;

    public Store(string dir) : this(dir, IsClaude) { }

    public Store(string dir, Func<int, bool> alive)
    {
        this.dir = dir;
        this.alive = alive;
    }

    public void HandleEvent(string json, int pid)
    {
        Dictionary<string, object> ev;
        try
        {
            ev = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
        }
        catch (Exception) { return; }
        if (ev == null) return;
        string id = Rules.Text(ev, "session_id");
        if (!ValidId.IsMatch(id)) return;

        string path = Path.Combine(dir, id + ".txt");
        Locked(path, () =>
        {
            Session next = Rules.Apply(Read(path), ev, pid);
            if (next == null) Retry(() => File.Delete(path));
            else Write(path, next);
        });
    }

    public List<Session> Load()
    {
        var result = new List<Session>();
        if (!Directory.Exists(dir)) return result;
        foreach (string path in Directory.GetFiles(dir, "*.txt"))
        {
            Locked(path, () =>
            {
                Session s = Read(path);
                if (s == null) return;
                bool over = s.Pid != 0 ? !alive(s.Pid) : s.Written < DateTime.UtcNow.AddHours(-24);
                if (over) Retry(() => File.Delete(path));
                else { Rules.Expire(s, DateTime.UtcNow); result.Add(s); }
            });
        }
        return result.OrderBy(s => s.Started).ToList();
    }

    static Session Read(string path)
    {
        try
        {
            string text;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file, Encoding.UTF8))
                text = reader.ReadToEnd();
            string[] lines = text.Split('\n');
            return new Session
            {
                Id = Path.GetFileNameWithoutExtension(path),
                State = (State)Enum.Parse(typeof(State), lines[0]),
                Question = lines[1] == "1",
                Pid = int.Parse(lines[2]),
                Started = new DateTime(long.Parse(lines[3]), DateTimeKind.Utc),
                Alert = (State)Enum.Parse(typeof(State), lines[4]),
                AlertAt = long.Parse(lines[5]),
                Cwd = lines[6],
                DoneAfter = lines.Length > 7 ? long.Parse(lines[7]) : 0,
                Written = File.GetLastWriteTimeUtc(path)
            };
        }
        catch (Exception) { return null; }
    }

    void Write(string path, Session s)
    {
        Directory.CreateDirectory(dir);
        string text = string.Join("\n", s.State, s.Question ? "1" : "0", s.Pid, s.Started.Ticks, s.Alert, s.AlertAt, s.Cwd, s.DoneAfter);
        Retry(() => File.WriteAllText(path, text, new UTF8Encoding(false)));
    }

    static void Locked(string path, Action action)
    {
        using (var mutex = new Mutex(false, @"Local\claude-notifier-" + Path.GetFileNameWithoutExtension(path)))
        {
            bool owned;
            try { owned = mutex.WaitOne(1000); }
            catch (AbandonedMutexException) { owned = true; }   // its owner was killed
            try { action(); }                                   // after a second, go on without the lock
            finally { if (owned) mutex.ReleaseMutex(); }
        }
    }

    static void Retry(Action action)
    {
        for (int i = 0; i < 10; i++)
        {
            try { action(); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Thread.Sleep(20);
        }
    }

    static bool IsClaude(int pid)
    {
        try
        {
            using (Process p = Process.GetProcessById(pid))
                return p.ProcessName.Equals("claude", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }       // no such process
        catch (InvalidOperationException) { return false; } // ended meanwhile
    }
}
