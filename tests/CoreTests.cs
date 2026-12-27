using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

static partial class Tests
{
    static void CoreTests()
    {
        RuleTests();
        StoreTests();
    }

    // --- rules ---------------------------------------------------------------------------

    const string Prompt = "{'hook_event_name':'UserPromptSubmit'}";
    const string Ask = "{'hook_event_name':'PreToolUse','tool_name':'AskUserQuestion'}";
    const string Permission = "{'hook_event_name':'Notification','notification_type':'permission_prompt'}";

    static Dictionary<string, object> Parse(string json)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json.Replace('\'', '"'));
    }

    static Session Run(params string[] events)
    {
        Session s = null;
        foreach (string e in events)
        {
            s = Rules.Apply(s, Parse(e), 7);
        }
        return s;
    }

    static void Rule(string name, State expected, params string[] events)
    {
        Session s = Run(events);
        Check("rule: " + name, s != null && s.State == expected);
    }

    const string Shell = "{'type':'shell','status':'running','command':'x'}";

    static string Stop(string tasks)
    {
        return "{'hook_event_name':'Stop','background_tasks':[" + tasks + "]}";
    }

    static void RuleTests()
    {
        Rule("start", State.Idle, "{'hook_event_name':'SessionStart','source':'startup'}");
        Rule("resume resets", State.Idle, Prompt, "{'hook_event_name':'SessionStart','source':'resume'}");
        Rule("compact keeps state", State.Working, Prompt, "{'hook_event_name':'SessionStart','source':'compact'}");
        Rule("prompt", State.Working, Prompt);
        Rule("question", State.Waiting, Prompt, Ask);
        Rule("plan", State.Waiting, Prompt, "{'hook_event_name':'PreToolUse','tool_name':'ExitPlanMode'}");
        Rule("other tool", State.Working, Prompt, "{'hook_event_name':'PreToolUse','tool_name':'Bash'}");
        Rule("answered", State.Working, Prompt, Ask, "{'hook_event_name':'PostToolUse','tool_name':'AskUserQuestion'}");
        Rule("subagent during question", State.Waiting, Prompt, Ask, "{'hook_event_name':'PostToolUse','tool_name':'Bash','agent_id':'a1'}");
        Rule("subagent failure during question", State.Waiting, Prompt, Ask, "{'hook_event_name':'PostToolUseFailure','tool_name':'Bash','agent_id':'a1'}");
        Rule("subagent during question, after its notification", State.Waiting, Prompt, Ask, Permission, "{'hook_event_name':'PostToolUse','tool_name':'Bash','agent_id':'a1'}");
        Rule("permission", State.Waiting, Prompt, Permission);
        Rule("permission granted", State.Working, Prompt, Permission, "{'hook_event_name':'PostToolUse','tool_name':'Bash'}");
        Rule("subagent permission granted", State.Working, Prompt, Permission, "{'hook_event_name':'PostToolUse','tool_name':'Bash','agent_id':'a1'}");
        Rule("failed tool", State.Working, Prompt, Permission, "{'hook_event_name':'PostToolUseFailure','tool_name':'Bash'}");
        Rule("elicitation dialog", State.Waiting, Prompt, "{'hook_event_name':'Notification','notification_type':'elicitation_dialog'}");
        Rule("elicitation url dialog", State.Waiting, Prompt, "{'hook_event_name':'Notification','notification_type':'elicitation_url_dialog'}");
        Rule("idle prompt ignored", State.Done, Prompt, Stop(""), "{'hook_event_name':'Notification','notification_type':'idle_prompt'}");
        Rule("stop", State.Done, Prompt, Stop(""));
        Rule("stop, no task list", State.Done, Prompt, "{'hook_event_name':'Stop'}");
        Rule("stop, subagent running", State.Working, Prompt, Stop("{'type':'subagent','status':'running'}"));
        Rule("stop, build still running", State.Working, Prompt, Stop(Shell));
        Rule("stop, build is over", State.Done, Prompt, Stop("{'type':'shell','status':'completed','command':'x'}"));
        Rule("stop, dev server and subagent", State.Working, Prompt, Stop("{'type':'shell','status':'running','command':'x'},{'type':'subagent','status':'running'}"));
        foreach (string over in new[] { "completed", "failed", "killed", "stopped" })
            Rule("stop, subagent " + over, State.Done, Prompt, Stop("{'type':'subagent','status':'" + over + "'}"));
        Rule("api error", State.Waiting, Prompt, "{'hook_event_name':'StopFailure'}");
        Rule("interrupt", State.Idle, Prompt, Ask, "{'hook_event_name':'Interrupt'}");
        Rule("question flag is cleared by the next prompt", State.Working, Ask, Prompt, Permission, "{'hook_event_name':'PostToolUse','tool_name':'Bash','agent_id':'a1'}");
        Rule("unknown event, unknown session", State.Idle, "{'hook_event_name':'Whatever'}");
        Rule("unknown event keeps state", State.Working, Prompt, "{'hook_event_name':'Whatever'}");
        AlertTests();
        ShellTests();
        Check("rule: end", Run(Prompt, "{'hook_event_name':'SessionEnd'}") == null);
    }

    static State After(Session s, double minutes)
    {
        Rules.Expire(s, DateTime.UtcNow.AddMinutes(minutes));
        return s.State;
    }

    static void ShellTests()
    {
        Check("shell: still working after 2 h 59 min", After(Run(Prompt, Stop(Shell)), 179) == State.Working);
        Session late = Run(Prompt, Stop(Shell));
        Check("shell: finished after 3 h 1 min", After(late, 181) == State.Done && late.Alert == State.Done && late.AlertAt > 0);
        long first = late.AlertAt; After(late, 190);
        Check("shell: that alert comes only once", late.AlertAt == first && first > 0);
        Check("shell: idle prompt does not restart or stop the clock", After(Run(Prompt, Stop(Shell), "{'hook_event_name':'Notification','notification_type':'idle_prompt'}"), 181) == State.Done);
        Check("shell: Claude resumed, so no limit", After(Run(Prompt, Stop(Shell), "{'hook_event_name':'PostToolUse','tool_name':'Bash'}"), 181) == State.Working);
        Check("shell: a new prompt, so no limit", After(Run(Prompt, Stop(Shell), Prompt), 181) == State.Working);
        Check("shell: a question stays a question", After(Run(Prompt, Stop(Shell), Ask), 181) == State.Waiting);
        Check("shell: a subagent has no limit", After(Run(Prompt, Stop(Shell + ",{'type':'subagent','status':'running'}")), 181) == State.Working);
        Check("shell: a normal turn has no limit", After(Run(Prompt), 181) == State.Working);
    }

    static long AlertAt(params string[] events) { return Run(events).AlertAt; }

    static void AlertTests()
    {
        Check("alert: question", Run(Prompt, Ask).Alert == State.Waiting && AlertAt(Prompt, Ask) > 0);
        Check("alert: finished", Run(Prompt, Stop("")).Alert == State.Done && AlertAt(Prompt, Stop("")) > 0);
        Check("alert: none for a prompt", AlertAt(Prompt) == 0);
        Check("alert: none while a subagent is running", AlertAt(Prompt, Stop("{'type':'subagent','status':'running'}")) == 0);
        Check("alert: api error", Run(Prompt, "{'hook_event_name':'StopFailure'}").Alert == State.Waiting);

        Session first = Run(Prompt, Permission);
        Session after = Rules.Apply(first, Parse("{'hook_event_name':'PostToolUse','tool_name':'Bash','agent_id':'a1'}"), 7);
        Check("alert: remembered when a subagent hides a permission prompt", after.State == State.Working && after.Alert == State.Waiting && after.AlertAt == first.AlertAt && first.AlertAt > 0);
        Check("alert: next permission prompt is new", Rules.Apply(first, Parse(Permission), 7).AlertAt > first.AlertAt);

        Session asked = Run(Prompt, Ask);
        Check("alert: a question's own notification is not a second alert", Rules.Apply(asked, Parse(Permission), 7).AlertAt == asked.AlertAt);
        Check("alert: a second question is new", Rules.Apply(asked, Parse(Ask), 7).AlertAt > asked.AlertAt);
        Session done = Run(Prompt, Stop(""));
        Check("alert: finishing again is new", Rules.Apply(done, Parse(Stop("")), 7).AlertAt > done.AlertAt);
    }

    // --- store ---------------------------------------------------------------------------

    static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "claude-notifier-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string Event(string id, string name, string extra)
    {
        return ("{'session_id':'" + id + "','hook_event_name':'" + name + "'" + extra + "}").Replace('\'', '"');
    }

    static bool Quiet(Action action)
    {
        try { action(); return true; }
        catch (Exception e) { Console.WriteLine("     threw " + e.GetType().Name); return false; }
    }

    static void StoreTests()
    {
        string dir = NewDir();
        try
        {
            var store = new Store(Path.Combine(dir, "a"), pid => true);
            store.HandleEvent(Event("s1", "PreToolUse", ",'tool_name':'AskUserQuestion','cwd':'C:\\\\\u0440\u0430\u0431\u043e\u0442\u0430\\\\x'"), 42);
            Session s = store.Load().SingleOrDefault() ?? new Session();
            Check("store: id", s.Id == "s1");
            Check("store: state", s.State == State.Waiting);
            Check("store: question flag", s.Question);
            Check("store: alert", s.Alert == State.Waiting && s.AlertAt > 0);
            Check("store: pid", s.Pid == 42);
            Check("store: cwd with Cyrillic letters", s.Cwd == "C:\\\u0440\u0430\u0431\u043e\u0442\u0430\\x");

            store.HandleEvent(Event("s1", "PostToolUse", ",'tool_name':'Bash','agent_id':'a1'"), 42);
            Check("store: question survives between hook calls", store.Load().Count == 1 && store.Load()[0].State == State.Waiting);

            store.HandleEvent(Event("s1", "SessionEnd", ""), 42);
            Check("store: end removes the file", Directory.Exists(Path.Combine(dir, "a")) && Directory.GetFiles(Path.Combine(dir, "a")).Length == 0);

            string bad = Path.Combine(dir, "bad");
            var badStore = new Store(bad, pid => true);
            foreach (string json in new[] { "", "not json", "[]", "{}", "null", Event("..\\\\evil", "UserPromptSubmit", ""), Event(new string('x', 65), "UserPromptSubmit", "") })
            {
                string shown = json.Length > 20 ? json.Substring(0, 20) + "..." : json;
                bool quiet = Quiet(() => badStore.HandleEvent(json, 1));
                Check("store: ignores bad input '" + shown + "'", quiet && Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 0);
            }

            string big = Path.Combine(dir, "big");
            var bigStore = new Store(big, pid => true);
            bigStore.HandleEvent(Event("s1", "Stop", ",'last_assistant_message':'" + new string('x', 5000000) + "'"), 1);
            Check("store: very long last message", bigStore.Load().Count == 1);

            string shell = Path.Combine(dir, "shell");
            var shellStore = new Store(shell, pid => true);
            shellStore.HandleEvent(Event("s1", "Stop", ",'cwd':'C:\\\\p','background_tasks':[" + Shell + "]"), 1);
            string file = Path.Combine(shell, "s1.txt");
            string[] lines = File.ReadAllText(file).Split('\n');
            Check("store: a running shell counts as working", shellStore.Load()[0].State == State.Working && shellStore.Load()[0].Cwd == "C:\\p");
            File.WriteAllText(file, string.Join("\n", lines.Take(7)) + "\n" + DateTime.UtcNow.AddMinutes(-1).Ticks);
            Check("store: past its limit it counts as finished", shellStore.Load()[0].State == State.Done && shellStore.Load()[0].AlertAt > 0);

            string order = Path.Combine(dir, "order");
            var orderStore = new Store(order, pid => true);
            foreach (string id in new[] { "z", "m", "a" })
            {
                orderStore.HandleEvent(Event(id, "SessionStart", ""), 1);
                System.Threading.Thread.Sleep(20);
            }
            orderStore.HandleEvent(Event("z", "UserPromptSubmit", ""), 1);
            Directory.CreateDirectory(order);
            File.WriteAllText(Path.Combine(order, "corrupt.txt"), "\0\0garbage");
            Check("store: oldest first, corrupt file skipped", string.Join(",", orderStore.Load().Select(x => x.Id)) == "z,m,a");

            string dead = Path.Combine(dir, "dead");
            var deadStore = new Store(dead, pid => pid != 13);
            deadStore.HandleEvent(Event("gone", "UserPromptSubmit", ""), 13);
            deadStore.HandleEvent(Event("live", "UserPromptSubmit", ""), 14);
            deadStore.HandleEvent(Event("nopid", "UserPromptSubmit", ""), 0);
            deadStore.HandleEvent(Event("old", "UserPromptSubmit", ""), 0);
            if (File.Exists(Path.Combine(dead, "old.txt")))
                File.SetLastWriteTimeUtc(Path.Combine(dead, "old.txt"), DateTime.UtcNow.AddHours(-25));
            Check("store: dead and stale sessions omitted", string.Join(",", deadStore.Load().Select(x => x.Id).OrderBy(x => x)) == "live,nopid");
            Check("store: dead and stale files deleted", Directory.Exists(dead) && Directory.GetFiles(dead).Length == 2);

            RaceTests(Path.Combine(dir, "race"));

            var real = new Store(Path.Combine(dir, "real"));
            real.HandleEvent(Event("me", "UserPromptSubmit", ""), System.Diagnostics.Process.GetCurrentProcess().Id);
            Check("store: a running process that is not claude counts as dead", Directory.Exists(Path.Combine(dir, "real")) && real.Load().Count == 0);
        }
        finally { Directory.Delete(dir, true); }
    }

    static void RaceTests(string dir)
    {
        var store = new Store(dir, pid => true);
        int lost = 0;
        for (int i = 0; i < 30; i++)
        {
            string id = "r" + i;
            store.HandleEvent(Event(id, "UserPromptSubmit", ""), 1);
            Parallel(
                () => { System.Threading.Thread.Sleep(5); store.HandleEvent(Event(id, "PreToolUse", ",'tool_name':'AskUserQuestion'"), 1); },
                () => { for (int k = 0; k < 30; k++) store.HandleEvent(Event(id, "PostToolUse", ",'tool_name':'Bash','agent_id':'a1'"), 1); });
            Session s = store.Load().FirstOrDefault(x => x.Id == id);
            if (s == null || s.State != State.Waiting) lost++;
            store.HandleEvent(Event(id, "SessionEnd", ""), 1);
        }
        Check("store: simultaneous hooks lose no question (" + lost + " of 30 lost)", lost == 0);

        store.HandleEvent(Event("w", "UserPromptSubmit", ""), 1);
        bool writing = true; int reads = 0, missed = 0;
        Parallel(
            () => { for (int i = 0; i < 300; i++) store.HandleEvent(Event("w", "PostToolUse", ""), 1); writing = false; },
            () => { while (writing) { reads++; if (store.Load().Count != 1) missed++; } });
        Check("store: session never vanishes while it is written (" + missed + " of " + reads + " missed)", missed == 0 && reads > 0);
    }

    static void Parallel(params System.Threading.ThreadStart[] actions)
    {
        var threads = actions.Select(a => new System.Threading.Thread(a)).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
    }
}
