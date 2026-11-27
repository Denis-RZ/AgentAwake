# AgentAwake

AgentAwake is a Windows tray app that prevents idle sleep while Claude Code or Codex is running a local turn. It listens to the agents’ lifecycle hooks and uses the Windows power request API. It releases the request 15 minutes after the last tracked turn finishes.

## Install

1. Download and run the [latest Windows installer](https://github.com/Denis-RZ/AgentAwake/releases/latest). The x64 installer bundles the .NET Desktop runtime.
2. Choose Claude Code, Codex, or both. The installer offers an optional sign-in startup entry.
3. For Codex, open `/hooks` in a local Codex CLI and review and trust the AgentAwake commands if prompted. Start a new agent session to pick up the hooks.

The installer targets Windows 11 and installs for your current Windows user. Uninstall AgentAwake from **Settings → Apps → Installed apps**. Uninstall removes its own hook entries and startup entry, and preserves the local settings and activity log.

## Tray controls

| Icon | State |
| --- | --- |
| Green | At least one tracked turn is active |
| Amber | Waiting for the cooldown to expire |
| Gray | Sleep is allowed |
| Red | Windows reported a power request error |

Right-click the icon to manage startup, keep the display on, release the request immediately, or quit. If Windows puts the icon in the overflow menu, look under **^** next to the clock. To change the default 900-second cooldown, edit `settings.json` in the installation directory and restart AgentAwake.

AgentAwake only watches local sessions with the installed hooks. It uses a same-user named pipe and stores event names, timestamps, and active-session counts in `activity.log`. Prompts and assistant responses are excluded from that log.

By default the display follows the Windows power plan. On a Modern Standby system, Windows limits system power requests on battery. A manual Sleep action or closing the lid can still put the computer to sleep. See [Microsoft’s power request documentation](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-powersetrequest).

## Build the installer

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Inno Setup 6](https://jrsoftware.org/isinfo.php). From PowerShell, run:

```powershell
.\installer\Build-Installer.ps1 -ISCC 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
```

The installer is written to `artifacts/`.

## License

[MIT](LICENSE)
