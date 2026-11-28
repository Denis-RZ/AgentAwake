# AgentAwake — Background Windows GUI testing for Codex and Claude Code

[![Installer downloads](https://img.shields.io/github/downloads/Denis-RZ/AgentAwake/total?label=Installer%20downloads)](https://github.com/Denis-RZ/AgentAwake/releases)

AgentAwake is a free, open-source Windows 11 tray app that lets Codex and Claude Code test local desktop apps while you keep working. An agent can launch a Windows executable on a hidden desktop, change a setting, click **Save**, and capture the result. For long builds and tests, AgentAwake can also prevent idle sleep until your agents finish.

**[Download AgentAwake for Windows 11 x64](https://github.com/Denis-RZ/AgentAwake/releases/latest)** · [Connect Codex or Claude Code](#run-desktop-ui-tests-in-the-background)

![Export Settings test app after Codex saved the default export folder on a hidden Windows desktop](docs/screenshots/windows-gui-test.png)

*A WinForms smoke test through the Codex MCP connection. The test verified the saved export folder and captured the result.*

## What AgentAwake does

- **Tests local Windows apps in the background.** The local MCP server can launch an executable, inspect accessible controls, interact with them, and capture a PNG of the test window.
- **Lets Codex and Claude Code work in parallel.** Each MCP connection gets its own hidden desktop. Use either agent on its own or connect both.
- **Shows who is working.** Task-start notifications name the agent. The tray shows active agents, counts for multiple sessions, and open hidden desktops.
- **Keeps Windows awake during tracked tasks.** AgentAwake uses Windows power requests and lets your power plan take over 15 minutes after the last tracked task ends.

## Install on Windows 11

1. Download `AgentAwake-Setup-…-x64.exe` from [GitHub Releases](https://github.com/Denis-RZ/AgentAwake/releases/latest). The installer includes the .NET Desktop runtime and installs for the current Windows user.
2. Select **Claude Code**, **Codex**, or both. Choose whether AgentAwake should start when you sign in to Windows.
3. For Codex, open `/hooks` in a local Codex CLI and review the AgentAwake commands if prompted. Start a new agent session to load the hooks. [Codex hooks documentation](https://learn.chatgpt.com/docs/hooks)
4. Look for AgentAwake near the Windows clock. If Windows hides the icon, open the **^** tray overflow menu.

AgentAwake and its installer follow the Windows display language. English, Russian, Simplified Chinese, and Traditional Chinese are supported, with English as the fallback.

## Tray controls

![AgentAwake tray menu showing Claude Code and Codex active and two hidden desktops open](docs/screenshots/tray-parallel-agents.png)

*Tray preview during a two-workspace test, with both agent activity states enabled for the demo.*

| Icon | Meaning |
| --- | --- |
| Green | At least one tracked agent is working |
| Amber | The cooldown is in progress |
| Gray | Windows can sleep according to its power plan |
| Red | Windows reported a power request error |

Right-click the tray icon to change sign-in startup, keep the display on, allow sleep immediately, or exit. To change the default 15-minute delay, edit `graceSeconds` in the installation directory's `settings.json` and restart AgentAwake.

## Run desktop UI tests in the background

AgentAwake also provides a local MCP server for Windows GUI testing. Codex and Claude Code can open a test executable on separate hidden Windows desktops while you keep your own desktop active. The AgentAwake tray menu shows how many hidden workspaces are open.

Register the server with each client you use. The path below is the default installer location.

```powershell
$exe = "$env:LOCALAPPDATA\Programs\AgentAwake\AgentAwake.exe"
codex mcp add agentawake-desktop -- $exe --desktop-mcp codex
claude mcp add --scope user agentawake-desktop -- $exe --desktop-mcp claude
```

### Make the testing skill available in future sessions

Copy the [AgentAwake desktop skill](skills/agentawake-desktop/SKILL.md) into your agent's personal skills directory. From a clone or extracted copy of this repository, run the lines for the client you use. The example uses the default profile paths.

~~~powershell
# Codex
$codexSkillDir = New-Item -ItemType Directory -Force "$env:USERPROFILE\.codex\skills\agentawake-desktop"
Copy-Item .\skills\agentawake-desktop\SKILL.md $codexSkillDir.FullName

# Claude Code
$claudeSkillDir = New-Item -ItemType Directory -Force "$env:USERPROFILE\.claude\skills\agentawake-desktop"
Copy-Item .\skills\agentawake-desktop\SKILL.md $claudeSkillDir.FullName
~~~

### Run a smoke test

Open a fresh agent session and try a prompt like this.

> Use AgentAwake to test saving settings in C:\path\to\MyApp.exe on a hidden desktop.

For the underlying workflow, use `desktop_launch` with the absolute path to your test `.exe`, then `desktop_windows`, `desktop_inspect`, and `desktop_act`. It can take a PNG of a selected test window with `desktop_screenshot`. Use `desktop_click` for a coordinate click in that PNG and check the resulting screen or controls. Ask it to call `desktop_reset` after the test to stop its apps. Closing the MCP connection also stops the processes it launched.

Each connection owns a Win32 desktop and a Windows job object for its app processes. Actions and captures require a window owned by that connection. The workspace runs under your Windows account, so its app processes have normal access to your files. It provides desktop separation for trusted local applications. Apps that require elevated privileges, physical keyboard or mouse input, or reuse an existing process on another desktop need a different test environment.

Window capture depends on the application renderer. The tested WinForms window returned its full contents. In the tested WPF window, accessibility controls worked and the PNG contained a blank client area. Use control inspection to check the outcome in that case.

## Common questions

### Do I need both Claude Code and Codex?

One is enough. For example, if you use Claude Code on Windows, select only **Claude Code** during setup.

### Will AgentAwake keep my monitor on?

By default, the display follows your Windows power plan. Choose **Keep the display on** in the tray menu when you need it. Windows limits system power requests on battery in Modern Standby. Closing the lid or manually selecting Sleep can still suspend the PC. [Microsoft power request documentation](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-powersetrequest)

### What does AgentAwake log?

The app receives lifecycle events through a local, same-user named pipe. Its `activity.log` records timestamps, event names, active session counts, and notification activity. A start notification includes the agent name. Prompts and assistant replies are excluded.

### How do I uninstall it?

If you registered the desktop server, run `codex mcp remove agentawake-desktop` or `claude mcp remove --scope user agentawake-desktop` in the clients you configured. Open **Settings → Apps → Installed apps** in Windows and uninstall AgentAwake. If you copied the skill into a personal skills directory, delete that AgentAwake skill folder as well. The uninstaller removes its hook entries and startup entry while preserving other agent settings, along with the local AgentAwake settings and activity log.

## Build from source

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Inno Setup 6](https://jrsoftware.org/isinfo.php). Run the build script in PowerShell.

```powershell
.\installer\Build-Installer.ps1 -ISCC 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
```

The build writes the Windows installer to `artifacts/`. AgentAwake is licensed under [MIT](LICENSE).
