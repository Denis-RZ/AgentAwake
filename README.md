# AgentAwake — Keep Windows awake while Claude Code or Codex runs

AgentAwake is a free, open-source Windows 11 tray app that prevents idle sleep during local **Claude Code** and **OpenAI Codex** tasks. Leave a long build, test run, or refactor running and step away. Once the last tracked agent finishes, AgentAwake waits 15 minutes, then lets Windows sleep according to your power plan.

**[Download AgentAwake for Windows 11 x64](https://github.com/Denis-RZ/AgentAwake/releases/latest)**

## Why use AgentAwake?

- **Keep a coding session running when you step away.** A local agent can continue its work through the usual Windows idle timeout.
- **Use Claude Code, Codex, or both.** The installer configures the agents you select and tracks their local sessions independently.
- **See which agents are working.** Windows notifies you when Claude Code or Codex starts a task. The tray menu and tooltip show their names, and display a count when an agent has multiple active sessions.
- **Keep your usual power settings.** AgentAwake listens to agent lifecycle hooks and uses a temporary Windows power request. It does not simulate keyboard or mouse input.

## Install on Windows 11

1. Download `AgentAwake-Setup-…-x64.exe` from [GitHub Releases](https://github.com/Denis-RZ/AgentAwake/releases/latest). The installer includes the .NET Desktop runtime and installs for the current Windows user.
2. Select **Claude Code**, **Codex**, or both. Choose whether AgentAwake should start when you sign in to Windows.
3. For Codex, open `/hooks` in a local Codex CLI and review the AgentAwake commands if prompted. Start a new agent session to load the hooks. [Codex hooks documentation](https://learn.chatgpt.com/docs/hooks)
4. Look for AgentAwake near the Windows clock. If Windows hides the icon, open the **^** tray overflow menu.

<img src="docs/screenshots/setup-english.png" width="650" alt="AgentAwake Setup with separate options for Codex, Claude Code, and sign-in startup" />

AgentAwake and its installer follow the Windows display language. English, Russian, Simplified Chinese, and Traditional Chinese are supported, with English as the fallback.

## Tray controls

![AgentAwake tray menu showing Sleep allowed and sign-in, display, and sleep controls](docs/screenshots/tray-menu-english.png)

| Icon | Meaning |
| --- | --- |
| Green | At least one tracked agent is working |
| Amber | The cooldown is in progress |
| Gray | Windows can sleep according to its power plan |
| Red | Windows reported a power request error |

Right-click the tray icon to change sign-in startup, keep the display on, allow sleep immediately, or exit. To change the default 15-minute delay, edit `graceSeconds` in the installation directory's `settings.json` and restart AgentAwake.

## Common questions

### Do I need both Claude Code and Codex?

One is enough. For example, if you use Claude Code on Windows, select only **Claude Code** during setup.

### Will AgentAwake keep my monitor on?

By default, the display follows your Windows power plan. Choose **Keep the display on** in the tray menu when you need it. Windows limits system power requests on battery in Modern Standby. Closing the lid or manually selecting Sleep can still suspend the PC. [Microsoft power request documentation](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-powersetrequest)

### What does AgentAwake log?

The app receives lifecycle events through a local, same-user named pipe. Its `activity.log` records timestamps, event names, active session counts, and notification activity. A start notification includes the agent name. Prompts and assistant replies are excluded.

### How do I uninstall it?

Open **Settings → Apps → Installed apps** in Windows and uninstall AgentAwake. The uninstaller removes its hook entries and startup entry while preserving other agent settings, along with the local AgentAwake settings and activity log.

## Build from source

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Inno Setup 6](https://jrsoftware.org/isinfo.php). Run the build script in PowerShell.

```powershell
.\installer\Build-Installer.ps1 -ISCC 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
```

The build writes the Windows installer to `artifacts/`. AgentAwake is licensed under [MIT](LICENSE).
