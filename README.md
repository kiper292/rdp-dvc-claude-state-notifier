# claude-notifier

Phone notifications from [Claude Code](https://claude.com/claude-code) on a remote Windows PC that you
reach over Remote Desktop and that cannot reach a phone service itself.

The remote PC passes short messages through the RDP connection you already have, in a dynamic virtual
channel (DVC). A small plugin on your own PC hands them to [ntfy](https://ntfy.sh), which shows them on
your phone.

> ❓ **server1 / myproject: has a question**<br>
> Should I also update the installer?

## How it works

```
claude-notifier.exe  ->  RDP channel  ->  claude-notifier-plugin.exe  ->  ntfy  ->  phone
|---- remote PC ---|                      |---------------- main PC -------------|
```

- **Remote PC:** `claude-notifier.exe` is a tray icon without a window. It keeps the channel open and
  sends a message again until it is confirmed.
- **Main PC:** mstsc starts `claude-notifier-plugin.exe` when you connect. It confirms a message only
  once ntfy has accepted it, and ends by itself about a minute after the last connection.

Nothing has to be installed on either PC, and no admin rights are needed.

The tray icon is the Claude Code creature with a message bubble. Its colour tells the state:

| Colour | Meaning |
|---|---|
| all grey | messages are not getting through: no channel, one has waited over 30 seconds, or one was lost. After a lost one, the next message that gets through turns it blue again. Also if the sessions cannot be read, or if you have disabled the notifications: the menu then says so |
| blue bubble | connected |
| yellow bubble | connected, and a session is waiting for you |

Click the icon to see every Claude Code session and its state, to send a test message, or to exit.

| Title | Text |
|---|---|
| ✅ `finished` | the start of Claude's last reply |
| ❓ `has a question` | the question |
| 📋 `has a plan to approve` | the start of the plan |
| 🔒 `needs permission` | what for, such as `Bash: Remove node_modules directory` |
| 💬 `needs your input` | the request |
| 🚨 `stopped by an API error` | the error |

Titles start with the name of the mstsc connection and the name of the Claude session, or the folder where it
was started if you have not named it, see [Name](#name).
Replies, questions and plans keep their line breaks and are shown as Markdown where ntfy supports it: in the
Android app and the web app. The iPhone app shows the plain text.

## Install

You need 64-bit Windows with .NET Framework 4.8 on both PCs, and Claude Code 2.1.335 or later on the
remote PC. You do not need admin rights.

### 1. Phone

Install the ntfy app and subscribe to a long random topic. Anyone who knows the topic can read the
messages.

### 2. Build, on the remote PC

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

The compiler is part of Windows. The result is `bin\claude-notifier.exe` for the remote PC and
`bin\claude-notifier-plugin.exe` for the main PC.

### 3. Main PC

1. Copy `bin\claude-notifier-plugin.exe` to a permanent folder that you can write to. It needs no other file.
2. In that folder, run `.\claude-notifier-plugin.exe register <topic>`. Your phone should show `notifier installed`.
   To use your own ntfy server, add its address: `.\claude-notifier-plugin.exe register <topic> https://ntfy.example.com`
   Both are written into `claude-notifier-plugin.json`, next to `claude-notifier-plugin.exe`.
3. Close all mstsc windows and connect again. Do not start mstsc as administrator: it would not find the
   plugin.

### 4. Remote PC

1. In the RDP session, start `bin\claude-notifier.exe`. The icon's bubble should turn blue within a few seconds.
   Windows may hide it behind the `^` arrow; drag it out to keep it visible.
2. Click the icon and choose `Send test message`. It should arrive on your phone.
3. To start it at every logon, press Win+R, open `shell:startup` and put a shortcut to
   `claude-notifier.exe` there.
4. Merge these hooks into `%USERPROFILE%\.claude\settings.json`, with your own path. They cover every
   project.

```json
{
  "hooks": {
    "SessionStart": [{"matcher": "startup|resume|clear|fork", "hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "UserPromptSubmit": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "PreToolUse": [{"matcher": "AskUserQuestion|ExitPlanMode", "hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "PermissionRequest": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "Notification": [{"matcher": "permission_prompt|elicitation_dialog|elicitation_url_dialog", "hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "PostToolUse": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "PostToolUseFailure": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "Stop": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "StopFailure": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "Interrupt": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}],
    "SessionEnd": [{"hooks": [{"type": "command", "command": "C:\\path\\to\\claude-notifier\\bin\\claude-notifier.exe", "args": ["hook"], "timeout": 5}]}]
  }
}
```

5. Restart the Claude Code sessions that are already open.

### Pause

To get nothing on the phone for a while, tick `Disable notifications` in the tray menu. The icon turns grey, and
it stays so after a restart until you untick it. What Claude reports meanwhile is not sent later.
`Send test message` still works. The connection stays open, and `signal lost` and `signal back` still arrive,
because they come from the main PC: turn them off with `lost` and `back` in `claude-notifier-plugin.json`.

### Name

Messages start with the name of the connection in the mstsc window title: the name of the `.rdp` file, or
the address you typed. If it cannot be read, they start with `remote`. To use another name, write it into the first line of `%LOCALAPPDATA%\claude-notifier\name.txt`
on the remote PC and restart the tray program.

Then comes the name of the Claude session, if you gave it one with `/rename` or `claude --name`, or a hook did.
A new name shows from your next prompt on. The titles that Claude Code gives to sessions by itself do not reach
the hooks, so without a name of your own a session is shown by its folder. If two sessions would look the same in the
tray menu, the later one gets `(2)`, there and on the phone. The name or folder is cut to 40 characters in the tray
menu, and to 100 in the title on the phone.

Names were tested with Claude Code 2.1.358. If an older version does not pass them on, the folder is shown.

### Settings

On the remote PC, `claude-notifier.json` next to `claude-notifier.exe` holds the two ticks of the tray menu:

```json
{
  "disableNotifications": false,
  "sendText": true
}
```

| Setting | Meaning |
|---|---|
| `disableNotifications` | `true` sends nothing but test messages, see [Pause](#pause) |
| `sendText` | `false` leaves Claude's text out of the messages |

A tick in the menu writes the file, and a change in the file counts within a second. The tray program creates
the file when it starts, so its folder must be one that you can write to. If it cannot write the file, the menu says so, and the ticks last
only until you exit. If something in the file is wrong, the
last valid values are used, and the menu says `check claude-notifier.json`. If the tray program starts with
such a file, it sends nothing until you correct it or untick `Disable notifications`.

The other settings are in `claude-notifier-plugin.json`, next to `claude-notifier-plugin.exe` on the main PC: where
the messages go, and a line for each kind of message:

```json
"server":     "https://ntfy.sh",
"topic":      "my-long-random-topic",
"finished":   { "send": true, "words": "finished", "emoji": "white_check_mark", "priority": 3, "length": 1000, "markdown": true },
```

| Setting | Meaning |
|---|---|
| `server` | the address of the ntfy server, with `https://` or `http://` |
| `topic` | the ntfy topic: 1 to 64 letters, digits, `-` or `_` |
| `send` | `false` turns this kind of message off |
| `words` | what the title says after the connection and the session |
| `emoji` | an [emoji short code](https://docs.ntfy.sh/emojis/), or empty for none |
| `priority` | 1 to 5: how urgently the phone tells you. 3 is normal, 1 and 2 are silent, 5 is urgent |
| `length` | the most characters of Claude's text, 20 to 3000. Longer text is cut and ends in `…`. ntfy also has a limit in bytes, so Cyrillic text ends at about 1750 |
| `markdown` | whether the text is shown as Markdown |

`lost` and `back` are the lines for `signal lost` and `signal back`. A change counts from the next message;
nothing has to be restarted. After a change of the topic or the server, choose `Send test message` in the tray
menu to see that it arrives.

If something in the file is wrong, the default is used for it, and the messages say what to check. The topic
and the server have no such default: a running plugin goes on with the last valid ones, but one that starts
without valid ones sends nothing until you correct the file, and the tray icon turns grey.

To get the defaults back, delete the file. The topic is lost with it, so run
`.\claude-notifier-plugin.exe register <topic>` again, with the address if you use your own server.

Whenever mstsc starts the plugin, it creates the file if it is missing, and adds settings that a newer version
brings. Your own values stay. A file with a mistake is left as it is.

### Update or move

To see which version a program is, right-click its file and choose `Properties`, `Details`. Programs up to 1.2.3 show
0.0.0.0 there.

- **Main PC:** close all mstsc windows and wait until `claude-notifier-plugin.exe` is gone from the `Details` tab of Task Manager, a
  little over a minute. Until then Windows locks the file. Then replace it; `claude-notifier-plugin.json` can stay.
  If you move it, take `claude-notifier-plugin.json` along and run `.\claude-notifier-plugin.exe register` in the new folder.
- **From 1.2.3 or older:** replace the program on both PCs. An older `claude-notifier-plugin.exe` still works, but cuts
  the names of sessions at 40 characters, also a `(2)` at their end.
- **From 1.2.1 or older:** the settings file was called `plugin.json` then. Rename it to
  `claude-notifier-plugin.json` before you connect again. On the remote PC, set the two ticks in the tray menu again.
- **From 1.2.0 or older:** the program was called `plugin.exe` then. Put `claude-notifier-plugin.exe` next to
  `claude-notifier-plugin.json`, run `.\claude-notifier-plugin.exe register` once, and delete `plugin.exe`.
- **From 1.1.0 or older:** the topic was not in the settings file then. Add it to the command above:
  `.\claude-notifier-plugin.exe register <topic>`, with the address if you use your own server.
- **Remote PC:** choose `Exit` in the tray menu before you build, because Windows locks a running program.
  If you move the folder, take `claude-notifier.json` along, and update the path in the hooks and in
  the shortcut.

## Uninstall

**Remote PC**

1. Delete the hooks above from `%USERPROFILE%\.claude\settings.json`, and restart open Claude Code
   sessions. Do this first, or they keep calling a program that is gone.
2. Choose `Exit` in the tray menu.
3. Delete the shortcut in `shell:startup`, the folder `%LOCALAPPDATA%\claude-notifier`, and this folder.

**Main PC**

1. Close all mstsc windows and wait until `claude-notifier-plugin.exe` is gone from the `Details` tab of Task Manager, a little over
   a minute.
2. Run `.\claude-notifier-plugin.exe unregister`. This removes everything it wrote to the registry.
3. Delete `claude-notifier-plugin.exe` and `claude-notifier-plugin.json`, which holds your topic.

## Good to know

- The channel needs a real RDP connection. On the PC's own console the icon stays grey.
- A permission prompt is reported after about 6 seconds without an answer.
- While background work such as a build or a subagent is running, a session does not count as finished. If
  only shell commands are left, it counts as finished after 3 hours.
- A message that cannot be delivered is dropped after 10 minutes.
- If a connection is silent for a minute, you get `signal lost`, and `signal back` if it returns. Closing
  mstsc or the tray program on purpose also gives one `signal lost`.

## Privacy

- ntfy.sh is a public service. Use a topic nobody can guess, or your own server.
- `claude-notifier-plugin.json` holds the topic. Take it out before you show the file to anyone.
- Each message holds the connection's name, the session's name or folder, and up to 1000 characters of Claude's own text
  (`length` in `claude-notifier-plugin.json`),
  which can include code or file names. Untick `Send Claude's text` in the tray menu to leave the text out,
  and use `name.txt` to hide a real server name. The session's name or folder is always sent.
  Claude Code makes a name up from the conversation if you type `/rename` without one: that is sent too.
- Pictures in Claude's text become links, so that the phone does not load anything by itself.
- The channel is a way out of the remote PC. If that PC is isolated on purpose, ask whoever is
  responsible for it first.
- The plugin accepts only known kinds of messages, and cuts the connection's name to 40
  characters, the session's to 100 and texts to `length`. Any
  program in the same remote session can still use the channel to send short texts to your topic.
- Nothing can be sent from the main PC to Claude: the plugin only answers with confirmations.

## Protocol

The channel is called `claude-notifier`. Each write is one message in UTF-8, with fields separated by tabs.

| Direction | Message | Meaning |
|---|---|---|
| to main PC | `hello`, `1`, sender id, name | first message on every new channel |
| to main PC | `alert`, id, project, reason, text | something for the phone; `project` is the session's name or its folder; the text may be empty |
| both | `beat` | sent by the remote PC every 10 seconds, and answered |
| to remote PC | `ack`, id | ntfy has accepted this message |

In the text, U+2028 stands for a line break.

Reasons: `finished`, `question`, `plan`, `permission`, `input`, `error`, `test`.

An unconfirmed alert is sent again every 15 seconds and dropped after 10 minutes. The plugin remembers the
ids it has posted, so an alert that is sent again does not normally reach the phone twice. It can if ntfy
accepted it but answered too late. Messages over 4000 bytes are ignored.
A long text is only sent once: if it is not confirmed, the next tries carry its first 200 characters.

## Tests

```
bin\tests.exe
bin\live.exe
```

`live.exe` plays mstsc and ntfy against the real `claude-notifier-plugin.exe` and takes about a minute and a half.
It registers the plugin for your user and removes it again. It refuses to run where the plugin is already
registered.

## Release

Set the version in `src\Version.cs`, commit, and push the tag `v` with the same version, such as `v1.2.4`. GitHub builds
the release, and stops if the two differ.

## License

MIT, see `LICENSE`. The channel and plugin code is modelled on Microsoft's
[RDP DVC plugin samples](https://github.com/microsoft/rdp-dvc-plugin-samples), also MIT: see
`THIRD-PARTY-NOTICES.txt`.
