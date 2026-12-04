using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

internal static class AgentSetup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "AgentAwake";
    private const string CreatedFile = "$file";
    private const string CreatedHookObject = "$hooks";
    private static readonly string[] CodexEvents = ["UserPromptSubmit", "Stop", "Interrupt", "SessionEnd"];
    private static readonly string[] ClaudeEvents =
        ["UserPromptSubmit", "Stop", "StopFailure", "SessionEnd", "Notification", "SubagentStart", "SubagentStop", "PostToolUse"];
    private const string KeepDisplayPreference = "keepDisplayOn";
    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static string RunCommand => $"\"{Application.ExecutablePath}\"";

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerOptions.Default)
    {
        WriteIndented = true
    };

    public static int Run(string[] args)
    {
        string errorLog = Path.Combine(AppContext.BaseDirectory, "setup-error.log");
        try
        {
            switch (args[0])
            {
                case "--configure":
                    if (args.Skip(1).Any(option => option is not ("--codex" or "--claude" or "--autostart")))
                        return 2;
                    Configure(args.Contains("--codex"), args.Contains("--claude"), args.Contains("--autostart"));
                    break;
                case "--unconfigure":
                    Configure(codex: false, claude: false, autoStart: false);
                    break;
                case "--stop":
                    StopInstalledProcess();
                    break;
                default:
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException or Win32Exception or System.Security.SecurityException
            or AggregateException)
        {
            try
            {
                File.WriteAllText(errorLog, ex.ToString());
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
            {
            }
            return 1;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetAutoStart(bool enabled)
    {
        if (!enabled && !IsAutoStartEnabled())
            return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(RunName, RunCommand, RegistryValueKind.String);
        else if (string.Equals(key.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase))
            key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    public static bool ReadKeepDisplay()
    {
        string path = SettingsPath;
        var settings = ParseConfig(ReadBytes(path), path);
        return settings[KeepDisplayPreference] is JsonValue value && value.TryGetValue<bool>(out bool enabled) && enabled;
    }

    public static void SaveKeepDisplay(bool enabled)
    {
        string path = SettingsPath;
        byte[]? before = ReadBytes(path);
        var settings = ParseConfig(before, path);
        settings[KeepDisplayPreference] = enabled;
        byte[] after = Encoding.UTF8.GetBytes(settings.ToJsonString(WriteOptions) + Environment.NewLine);
        if (!SameBytes(before, after))
            ReplaceConfig(path, before, after);
    }

    private static void Configure(bool codex, bool claude, bool autoStart)
    {
        // Remember which containers were created by this install so uninstall can keep
        // pre-existing empty groups and remove files that contain only our additions.
        string statePath = Path.Combine(AppContext.BaseDirectory, "registered-hooks.json");
        byte[]? stateBefore = ReadBytes(statePath);
        var ownership = stateBefore is null ? new Dictionary<string, HashSet<string>>()
            : JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(stateBefore)
                ?? throw new JsonException("Expected hook ownership data.");
        var codexChange = PrepareAgentChange(HookConfigPath("codex"), "codex", codex, CodexEvents, ownership);
        var claudeChange = PrepareAgentChange(HookConfigPath("claude"), "claude", claude, ClaudeEvents, ownership);
        byte[]? stateAfter = ownership.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(ownership, WriteOptions);
        ConfigChange? stateChange = SameBytes(stateBefore, stateAfter) ? null : new(statePath, stateBefore, stateAfter);
        var pending = new[] { codexChange, claudeChange, stateChange };

        var applied = new Stack<ConfigChange>();
        try
        {
            foreach (var change in pending)
            {
                if (change is null)
                    continue;
                ReplaceConfig(change.Path, change.Before, change.After);
                applied.Push(change);
            }
            SetAutoStart(autoStart);
        }
        catch (Exception error)
        {
            var rollbackErrors = new List<Exception>();
            foreach (var change in applied)
            {
                try
                {
                    ReplaceConfig(change.Path, change.After, change.Before);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    rollbackErrors.Add(rollbackError);
                }
            }
            if (rollbackErrors.Count > 0)
            {
                rollbackErrors.Insert(0, error);
                throw new AggregateException("AgentAwake could not restore all configuration files.", rollbackErrors);
            }
            throw;
        }
    }

    public static string[] MissingHooks(string agent)
    {
        string path = HookConfigPath(agent);
        var hooks = ReadHookGroups(ReadBytes(path), path);
        string command = HookCommand(agent);
        string[] events = agent == "codex" ? CodexEvents : ClaudeEvents;
        return events.Where(name =>
        {
            if (hooks[name] is null)
                return true;
            if (hooks[name] is not JsonArray groups)
                throw new JsonException($"Expected an array for {name} in {path}.");
            return !groups.OfType<JsonObject>()
                .SelectMany(group => (group["hooks"] as JsonArray)?.OfType<JsonObject>() ?? [])
                .Any(handler => IsOurCommand(handler, command)
                    && (agent != "codex" || handler["commandWindows"] is null
                        || JsonNode.DeepEquals(handler["commandWindows"], handler["command"])));
        }).ToArray();
    }

    public static bool HookScriptExists() => File.Exists(HookScriptPath);

    private static string HookConfigPath(string agent)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return agent == "codex"
            ? Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(profile, ".codex"), "hooks.json")
            : Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(profile, ".claude"), "settings.json");
    }

    private static string HookScriptPath => Path.Combine(AppContext.BaseDirectory, "Hook.ps1");

    private static string HookCommand(string agent) =>
        $"powershell.exe -NoProfile -NonInteractive -File \"{HookScriptPath.Replace('\\', '/')}\" {agent}";

    private static JsonObject ParseConfig(byte[]? content, string path) => content is null ? new JsonObject()
        : JsonNode.Parse(Encoding.UTF8.GetString(content).TrimStart('\uFEFF'),
            documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            }) as JsonObject ?? throw new JsonException($"Expected a JSON object in {path}.");

    private static JsonObject ReadHookGroups(byte[]? content, string path)
    {
        var root = ParseConfig(content, path);
        return !root.ContainsKey("hooks") ? new JsonObject()
            : root["hooks"] as JsonObject ?? throw new JsonException($"Expected an object in the hooks property of {path}.");
    }

    private static ConfigChange? PrepareAgentChange(string path, string agent, bool enabled, string[] events,
        Dictionary<string, HashSet<string>> ownership)
    {
        path = Path.GetFullPath(path);
        if (!ownership.TryGetValue(path, out var created))
            created = new HashSet<string>();
        var change = PrepareChange(path, agent, enabled, events, created);
        if (enabled && created.Count > 0)
            ownership[path] = created;
        else
            ownership.Remove(path);
        return change;
    }

    private static ConfigChange? PrepareChange(string path, string agent, bool enabled, string[] events,
        HashSet<string> created)
    {
        byte[]? before = ReadBytes(path);
        var root = ParseConfig(before, path);

        bool hadHooks = root.ContainsKey("hooks");
        var hooks = root["hooks"] as JsonObject;
        if (hadHooks && hooks is null)
            throw new JsonException($"Expected an object in the hooks property of {path}.");
        if (!enabled && hooks is null)
            return null;
        hooks ??= new JsonObject();

        string command = HookCommand(agent);
        bool changed = false;
        foreach (string name in events)
        {
            var groups = hooks[name] as JsonArray;
            if (hooks.ContainsKey(name) && groups is null)
                throw new JsonException($"Expected an array for {name} in {path}.");

            bool exists = false;
            bool removedFromEvent = false;
            if (groups is not null)
            {
                for (int groupIndex = groups.Count - 1; groupIndex >= 0; groupIndex--)
                {
                    if (groups[groupIndex] is not JsonObject group || group["hooks"] is not JsonArray handlers)
                        continue;
                    bool removedFromGroup = false;
                    for (int i = handlers.Count - 1; i >= 0; i--)
                    {
                        if (handlers[i] is not JsonObject handler || !IsOurCommand(handler, command))
                            continue;
                        exists = true;
                        if (!enabled)
                        {
                            handlers.RemoveAt(i);
                            removedFromGroup = true;
                            removedFromEvent = true;
                        }
                    }
                    if (removedFromGroup && handlers.Count == 0)
                        groups.RemoveAt(groupIndex);
                }
            }
            if (enabled && !exists)
            {
                var handler = new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command,
                    ["timeout"] = name is "Interrupt" or "SessionEnd" ? 3 : 5
                };
                if (agent == "codex")
                    handler["commandWindows"] = command;
                var group = new JsonObject { ["hooks"] = new JsonArray(handler) };
                if (name == "Notification")
                    group["matcher"] = "idle_prompt";
                if (name == "PostToolUse")
                    group["matcher"] = "CronDelete|TaskStop";

                if (groups is null)
                {
                    groups = new JsonArray();
                    hooks[name] = groups;
                    created.Add(name);
                }
                groups.Add(group);
                changed = true;
            }
            if (removedFromEvent)
            {
                if (created.Contains(name) && groups?.Count == 0)
                    hooks.Remove(name);
                changed = true;
            }
        }

        if (!changed)
            return null;
        if (enabled)
        {
            if (before is null)
                created.Add(CreatedFile);
            if (!hadHooks)
            {
                root["hooks"] = hooks;
                created.Add(CreatedHookObject);
            }
        }
        else if (hooks.Count == 0 && created.Contains(CreatedHookObject))
        {
            root.Remove("hooks");
        }

        byte[]? after = !enabled && root.Count == 0 && created.Contains(CreatedFile)
            ? null : Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions) + Environment.NewLine);
        return new ConfigChange(path, before, after);
    }

    private static bool IsOurCommand(JsonObject handler, string command)
    {
        return handler["type"] is JsonValue type && type.TryGetValue<string>(out string? kind) && kind == "command"
            && handler["command"] is JsonValue value && value.TryGetValue<string>(out string? registered)
            && string.Equals(registered, command, StringComparison.Ordinal);
    }

    private static byte[]? ReadBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool SameBytes(byte[]? first, byte[]? second) => first is null
        ? second is null : second is not null && first.AsSpan().SequenceEqual(second);

    private static void ReplaceConfig(string path, byte[]? expected, byte[]? replacement)
    {
        byte[]? current = ReadBytes(path);
        if (!SameBytes(current, expected))
            throw new IOException($"The configuration changed during setup: {path}");

        if (replacement is null)
        {
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, replacement);
            if (current is not null)
                File.Replace(stage, path, null);
            else
                File.Move(stage, path);
        }
        finally
        {
            if (File.Exists(stage))
                File.Delete(stage);
        }
    }

    private static void StopInstalledProcess()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                if (process.Id == current.Id || process.SessionId != current.SessionId)
                    continue;
                try
                {
                    if (!string.Equals(process.MainModule?.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill();
                    if (!process.WaitForExit(5000))
                        throw new IOException("The installed AgentAwake process did not exit.");
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
            }
        }
    }

    private sealed record ConfigChange(string Path, byte[]? Before, byte[]? After);
}
