---
name: agentawake-desktop
description: Test a local Windows GUI app on a hidden desktop with AgentAwake when the user asks for background testing, parallel GUI work, or to keep their own screen and input free.
---

# Test Windows apps in the background

Use the local MCP server `agentawake-desktop`. The client may display its tools as `mcp__agentawake_desktop__desktop_*`.

1. Build or locate the intended test `.exe`. Call `desktop_launch` with its absolute path and an optional array of command-line arguments.
2. Call `desktop_windows` to get an owned window ID. Call `desktop_inspect` for current control IDs. If it returns a `nextOffset`, pass it as `offset` to read the next page. Use `desktop_act` with IDs from the current page to invoke, toggle, or set a value. Start again from the first page after an action.
3. Use `desktop_screenshot` for a PNG of that window. If you have a usable PNG, `desktop_click` can post a left click at its window-relative coordinates. Re-inspect the control state or capture the result before reporting success.
4. Call `desktop_reset` when finished with the workspace, unless the user asked to leave its apps running.

Each MCP connection has its own hidden Windows desktop. Use window IDs returned by that connection. Some WPF windows produce a blank PNG client area; use accessibility state to verify those tests. The workspace runs under the Windows user account, so use trusted executables.

If the server is unavailable, report that before doing any foreground GUI work when the user asked to keep their desktop free.
