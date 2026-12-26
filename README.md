# While It Cooks

Opens Instagram Reels, X or YouTube Shorts beside Claude Code while it works, and closes them when it's done.

![Animation: a prompt is sent, reels open at the right edge while Claude works, then close when Claude is done](docs/demo.svg)

<sub>Illustration, not a recording.</sub>

Send Claude a job. If it's still going after 10 seconds, a slim window opens at the right edge of your screen with the next site in the list. When Claude finishes, the window closes and you're back at it.

## Install

You need Windows 10 or 11, [Claude Code](https://claude.com/claude-code) 2.1.139 or newer (desktop app or terminal) and a Chromium browser: Brave, Chrome, Edge or Vivaldi.

```powershell
git clone https://github.com/Chillinovrhere/while-it-cooks.git
cd while-it-cooks
powershell -ExecutionPolicy Bypass -File install.ps1
```

There is no .exe to download. The installer builds one on your PC from [reels.cs](reels.cs), using the compiler that already comes with Windows. It then adds five hooks to Claude Code's `settings.json` and keeps a backup next to it.

Keep the folder where it is afterwards. If you move it, run `install.ps1` again.

## Turn it off when you need to lock in

Type one of these to Claude like a normal message:

| Type | What happens |
|---|---|
| `reels off` | Closes the window and keeps it off, even after a restart |
| `reels on` | Brings it back |
| `reels` | Flips it |

Your PC catches the message before it gets to Claude, so it doesn't use any of your usage.

## How it behaves

- **Several chats at once.** The window stays until every chat is done.
- **Leaves your other windows alone.** It never minimises or moves them, and it hands keyboard focus back after it opens. It does sit on top of whatever is at that edge of the screen.
- **Your own logins.** It opens in your normal browser profile, without tabs or an address bar.
- **Closed it yourself?** It stays closed until your next prompt.
- **Only when you're there.** It won't open unless Claude is in front and you've touched the PC in the last 30 seconds, so scheduled jobs don't set it off.
- **Needs you?** If Claude asks for permission or is waiting on you, that chat counts as done.
- **Ten minute limit.** It closes after that even if Claude is still going.

## Settings

Edit `config.json`. Changes apply from your next prompt.

| Setting | Default | What it does |
|---|---|---|
| `sites` | Reels, X, Shorts | Opened in turn, one per session. Any web address works, with its `https://` |
| `delaySeconds` | `10` | How long Claude has to be working first |
| `minShowSeconds` | `3` | Shortest time the window stays up |
| `maxMinutes` | `10` | Longest time the window stays up |
| `width` | `460` | Window width |
| `browser` | `"auto"` | `auto`, `brave`, `chrome`, `edge`, `vivaldi`, or a full path |
| `apps` | common terminals and editors | Programs you run Claude Code in, as named in Task Manager's Details tab without `.exe` |

## Privacy

No accounts, no tracking, and it makes no network requests of its own. It only asks your browser to open a page. To notice when you press stop, it checks new lines in that chat's transcript file on your PC. Nothing from it is saved or sent. `reels.log` holds the times the window opened and closed, and any errors.

## If something's off

- **Nothing opens.** Restart Claude Code, then check `.\reels.exe status` and `reels.log`. If you use an unusual terminal, add it to `apps`.
- **The first message is slow.** The background program takes about two seconds to start. After that it adds around half a second per message. It quits after four idle hours.
- **Mac or Linux?** Not supported. [claude-brainrot](https://github.com/unoptimal/claude-brainrot) does something similar on Mac.

## Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

Then delete the folder.

## Changing the code

Everything is in `reels.cs`. Run `build.ps1`, then `node test.mjs`. The tests use pretend windows, so nothing pops up.

## Credit

The idea comes from [doomscroller](https://github.com/Gurugokul05/doomscroller) by Gurugokul05 and [claude-brainrot](https://github.com/unoptimal/claude-brainrot) by unoptimal. This is a separate build, made with Claude Code.

Not affiliated with Anthropic, Meta, X or YouTube. [MIT licence](LICENSE).
