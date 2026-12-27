# claude-notifier

Phone notifications from [Claude Code](https://claude.com/claude-code) on a remote Windows PC that you
reach over Remote Desktop and that cannot reach the internet itself.

The remote PC passes short messages through the RDP connection you already have, in a dynamic virtual
channel (DVC). A small plugin on your own PC hands them to [ntfy](https://ntfy.sh), which shows them on
your phone.

```
server1 / myproject: has a question
Should I also update the installer?
```

## Status: work in progress

| Part | State |
|---|---|
| Plugin for the main PC | works in tests with stand-ins for mstsc and ntfy |
| Channel and tray icon on the remote PC | work in tests with a stand-in for the channel |
| The whole way through a real mstsc connection | a test message arrives; long idle times and reconnects not confirmed yet |
| Messages from Claude Code sessions, through its hooks | **not built yet** |

So for now the tray icon can only send a test message.

## How it works

```
claude-notifier.exe  ->  RDP channel  ->  plugin.exe  ->  ntfy  ->  phone
|---- remote PC ---|                      |------- main PC ------|
```

- **Remote PC:** `claude-notifier.exe` is a tray icon without a window. It keeps the channel open and
  sends a message again until it is confirmed.
- **Main PC:** mstsc starts `plugin.exe` when you connect. It confirms a message only once ntfy has
  accepted it, and ends by itself after the last connection.

Nothing has to be installed on either PC, and no admin rights are needed.

| Tray icon | Meaning |
|---|---|
| grey | messages are not getting through: no channel, or one has waited over 30 seconds |
| blue | connected |

If a connection is silent for a minute, the plugin sends `server1: signal lost`, and
`server1: signal back` if it returns. Closing mstsc on purpose also sends one `signal lost`.

## Build

You need 64-bit Windows with .NET Framework 4.8. The compiler is part of Windows.

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

Exit the tray icon before you build, because Windows locks a running program.

## Try it

**Main PC**

1. Install the ntfy app on your phone and subscribe to a long random topic. Anyone who knows the topic
   can read the messages.
2. Copy `bin\plugin.exe` to a permanent folder. It needs no other file.
3. In that folder, run `.\plugin.exe register <topic>`. Your phone should show `notifier installed`.
   To use your own ntfy server, add its address: `.\plugin.exe register <topic> https://ntfy.example.com`
4. Close all mstsc windows and connect again. Do not start mstsc as administrator: it would not find the
   plugin.

If you move `plugin.exe`, register it again. Close all mstsc windows before you replace it.

**Remote PC**

1. Optional: write a name for this PC into the first line of `%LOCALAPPDATA%\claude-notifier\name.txt`.
   Without it, messages say `remote`. The computer name is never used.
2. Start `bin\claude-notifier.exe` in the RDP session. Windows may hide the icon behind the `^` arrow.
3. When the icon is blue, click it and choose `Send test message`.

The channel needs a real RDP connection. On the PC's own console the icon stays grey.

## Privacy

- ntfy.sh is a public service. Use a topic nobody can guess, or your own server.
- The channel is a way out of the remote PC. If that PC is isolated on purpose, ask whoever is
  responsible for it first.
- The plugin accepts only known kinds of messages, and cuts names to 40 characters and texts to 200. Any
  program in the same remote session can still use the channel to send short texts to your topic.
- Nothing can be sent from the main PC to Claude: the plugin only answers with confirmations.

## Protocol

The channel is called `claude-notifier`. Each write is one message in UTF-8, with fields separated by tabs.

| Direction | Message | Meaning |
|---|---|---|
| to main PC | `hello`, `1`, sender id, name | first message on every new channel |
| to main PC | `alert`, id, project, reason, text | something for the phone; the text may be empty |
| both | `beat` | sent by the remote PC every 10 seconds, and answered |
| to remote PC | `ack`, id | ntfy has accepted this message |

Reasons: `finished`, `question`, `plan`, `permission`, `input`, `error`, `test`.

An unconfirmed alert is sent again every 15 seconds and dropped after 10 minutes. The plugin never posts
the same id twice.

## Tests

```
bin\tests.exe
bin\live.exe
```

`live.exe` plays mstsc and ntfy against the real `plugin.exe` and takes about two and a half minutes. It
registers the plugin for your user and removes it again. It refuses to run where the plugin is already
registered.

## Remove

- **Main PC:** close mstsc, run `.\plugin.exe unregister`, then delete the file.
- **Remote PC:** choose `Exit` in the tray menu, then delete `%LOCALAPPDATA%\claude-notifier` and this
  folder.

## License

MIT, see `LICENSE`. The channel and plugin code is modelled on Microsoft's
[RDP DVC plugin samples](https://github.com/microsoft/rdp-dvc-plugin-samples), also MIT: see
`THIRD-PARTY-NOTICES.txt`.
