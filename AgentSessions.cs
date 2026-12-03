using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

/// <summary>What the hooks told the tray about one agent conversation.</summary>
internal sealed class SessionNote(string agent, string session)
{
    public string Agent { get; } = agent;
    public string Session { get; } = session;
    public int? OwnerPid { get; set; }
    public DateTime? OwnerStarted { get; set; }
    public string? Prompt { get; set; }
    public string? Transcript { get; set; }
    public DateTime LastSeen { get; set; } = DateTime.Now;
}

internal sealed record AgentCommand(int Pid, DateTime Started, string Text);

internal sealed record AgentTask(string Session, string? Title, string? Prompt, DateTime? WorkingSince);

internal sealed record AgentProcess(
    string Agent, int Pid, DateTime Started, string Host, string? Folder,
    IReadOnlyList<AgentTask> Tasks, IReadOnlyList<AgentCommand> Commands)
{
    public bool Working => Tasks.Any(task => task.WorkingSince is not null);
}

/// <summary>Finds running Claude Code and Codex processes and what each one is doing.</summary>
internal static partial class AgentScanner
{
    private static readonly string ClaudeHome = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    private static readonly string CodexHome = Environment.GetEnvironmentVariable("CODEX_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    private static readonly Dictionary<string, (long Length, string? Title)> TitleCache = new(StringComparer.OrdinalIgnoreCase);
    private static (long Length, Dictionary<string, string> Names) codexNames = (-1, new());

    /// <param name="workingSince">When each session's current turn started, if it is working.</param>
    public static List<AgentProcess> Scan(IEnumerable<SessionNote> notes, Func<string, string, DateTime?> workingSince)
    {
        var table = ProcessTable.Snapshot();
        var children = table.ToLookup(entry => entry.Value.Parent, entry => entry.Key);
        var noteList = notes.ToList();
        var result = new List<AgentProcess>();

        foreach (var (pid, entry) in table)
        {
            string? agent = entry.Executable.ToLowerInvariant() switch
            {
                "claude.exe" => "claude",
                "codex.exe" => "codex",
                _ => null
            };
            if (agent is null || ProcessTable.StartTime(pid) is not DateTime started)
                continue;
            string commandLine = ProcessTable.CommandLine(pid) ?? "";
            // Codex runs one app-server per window; its other codex.exe processes are helpers.
            if (agent == "codex" && !commandLine.Contains(" app-server", StringComparison.Ordinal))
                continue;
            // A claude.exe started by another claude.exe is a helper of that session.
            if (agent == "claude" && table.TryGetValue(entry.Parent, out var parent)
                && parent.Executable.Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
                continue;

            var mine = noteList
                .Where(note => note.Agent == agent && note.OwnerPid == pid
                    && (note.OwnerStarted is null || Math.Abs((note.OwnerStarted.Value - started).TotalSeconds) < 2))
                .OrderByDescending(note => note.LastSeen)
                .ToList();
            var tasks = new List<AgentTask>();
            string? folder = null;
            if (agent == "claude")
            {
                // One Claude Code process holds one conversation at a time. Claude Code keeps
                // a per-process record of it, which also covers work no hook reported.
                var record = ClaudeSessionRecord(pid, started);
                folder = record?.Folder;
                var note = record is null ? mine.FirstOrDefault()
                    : noteList.Where(item => item.Agent == agent && item.Session == record.Session)
                        .OrderByDescending(item => item.LastSeen).FirstOrDefault();
                if ((record?.Session ?? note?.Session ?? ResumedSession(commandLine)) is { } session)
                {
                    var since = workingSince(agent, session) ?? (record?.Busy == true ? record.StatusSince : null);
                    tasks.Add(new AgentTask(session, ClaudeTitle(note?.Transcript, session), note?.Prompt, since));
                }
            }
            else
            {
                foreach (var note in mine)
                    tasks.Add(new AgentTask(note.Session, CodexTitle(note.Session), note.Prompt,
                        workingSince(agent, note.Session)));
            }

            var commands = agent == "claude"
                ? children[pid].Select(child => ShellCommand(child, table[child].Executable)).OfType<AgentCommand>().ToList()
                : [];
            result.Add(new AgentProcess(agent, pid, started, HostOf(agent, commandLine), folder, tasks, commands));
        }

        return result
            .OrderByDescending(process => process.Working)
            .ThenBy(process => process.Agent, StringComparer.Ordinal)
            .ThenBy(process => process.Started)
            .ToList();
    }

    /// <summary>Ends a process and everything it started, if it is still the same process.</summary>
    public static bool Kill(int pid, DateTime started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (Math.Abs((process.StartTime - started).TotalSeconds) >= 2)
                return false;
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Removes markup and blank runs so a prompt reads as one short line.</summary>
    public static string? CleanPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;
        string text = Whitespace().Replace(Tags().Replace(prompt, " "), " ").Trim();
        return text.Length == 0 ? null : text;
    }

    public static string Shorten(string text, int length)
    {
        text = Whitespace().Replace(text, " ").Trim();
        if (text.Length <= length)
            return text;
        int cut = length - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut] + "…";
    }

    private static string HostOf(string agent, string commandLine)
    {
        if (agent == "codex")
            return commandLine.Contains(@"\.vscode", StringComparison.OrdinalIgnoreCase) ? "VS Code"
                : commandLine.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase) ? "Codex app"
                : "CLI";
        return commandLine.Contains("--output-format stream-json", StringComparison.Ordinal)
            ? commandLine.Contains(@"\.vscode", StringComparison.OrdinalIgnoreCase) ? "VS Code" : "IDE"
            : "CLI";
    }

    private sealed record SessionRecord(string Session, string? Folder, bool Busy, DateTime? StatusSince);

    /// <summary>Reads ~/.claude/sessions/&lt;pid&gt;.json, written by Claude Code for each running process.</summary>
    private static SessionRecord? ClaudeSessionRecord(int pid, DateTime started)
    {
        string path = Path.Combine(ClaudeHome, "sessions", $"{pid}.json");
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream);
            var root = json.RootElement;
            // A record left behind by an earlier process with the same PID has another start time.
            if (root.TryGetProperty("procStart", out var procStart) && long.TryParse(procStart.GetString(), out long fileTime)
                && Math.Abs(fileTime - started.ToFileTimeUtc()) >= TimeSpan.TicksPerSecond * 2)
                return null;
            if (!root.TryGetProperty("sessionId", out var id) || id.GetString() is not { Length: > 0 and <= 128 } session)
                return null;
            string? folder = root.TryGetProperty("cwd", out var cwd) ? cwd.GetString() : null;
            bool busy = root.TryGetProperty("status", out var status) && status.GetString() == "busy";
            DateTime? since = root.TryGetProperty("statusUpdatedAt", out var updated) && updated.TryGetInt64(out long ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : null;
            return new SessionRecord(session, folder, busy, since);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? ResumedSession(string commandLine)
    {
        var match = ResumeArgument().Match(commandLine);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>Recognizes the shells Claude Code starts for its Bash and PowerShell tools.</summary>
    private static AgentCommand? ShellCommand(int pid, string executable)
    {
        string name = executable.ToLowerInvariant();
        if (name is not ("bash.exe" or "cmd.exe" or "powershell.exe" or "pwsh.exe"))
            return null;
        string? commandLine = ProcessTable.CommandLine(pid);
        if (commandLine is null || ProcessTable.StartTime(pid) is not DateTime started)
            return null;

        string text;
        if (name == "bash.exe" && commandLine.Contains("shell-snapshots", StringComparison.Ordinal))
        {
            var match = BashEval().Match(commandLine);
            text = match.Success ? match.Groups[1].Value.Replace("'\"'\"'", "'").Replace("\\\"", "\"") : "bash";
        }
        else if (commandLine.Contains("CLAUDE_CODE_SHELL_LAUNCHER", StringComparison.Ordinal))
            text = "PowerShell";
        else
            return null;
        return new AgentCommand(pid, started, Shorten(text, 70));
    }

    private static string? ClaudeTitle(string? transcript, string session)
    {
        string? path = transcript is not null && transcript.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && File.Exists(transcript) ? transcript : null;
        if (path is null)
        {
            string projects = Path.Combine(ClaudeHome, "projects");
            if (!Directory.Exists(projects) || session.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
            try
            {
                path = Directory.EnumerateDirectories(projects)
                    .Select(dir => Path.Combine(dir, session + ".jsonl"))
                    .FirstOrDefault(File.Exists);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            if (path is null)
                return null;
        }

        try
        {
            long length = new FileInfo(path).Length;
            if (TitleCache.TryGetValue(path, out var cached) && cached.Length == length)
                return cached.Title;
            string? title = ReadClaudeTitle(path, length);
            TitleCache[path] = (length, title);
            return title;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Claude Code appends its title records again and again, so the tail of the file has the latest one.</summary>
    private static string? ReadClaudeTitle(string path, long length)
    {
        const int Window = 4 * 1024 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, length - Window);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length - start];
        stream.ReadExactly(buffer);
        string tail = Encoding.UTF8.GetString(buffer);

        string? aiTitle = null;
        foreach (var line in tail.Split('\n').Reverse())
        {
            bool custom = line.Contains("\"custom-title\"", StringComparison.Ordinal);
            if (!custom && (aiTitle is not null || !line.Contains("\"ai-title\"", StringComparison.Ordinal)))
                continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                string property = custom ? "customTitle" : "aiTitle";
                if (json.RootElement.TryGetProperty(property, out var value) && value.GetString() is { Length: > 0 } title)
                {
                    if (custom)
                        return title;
                    aiTitle = title;
                }
            }
            catch (JsonException)
            {
            }
        }
        return aiTitle;
    }

    private static string? CodexTitle(string session)
    {
        string path = Path.Combine(CodexHome, "session_index.jsonl");
        try
        {
            long length = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (length != codexNames.Length)
            {
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                if (length > 0)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    while (reader.ReadLine() is { } line)
                    {
                        try
                        {
                            using var json = JsonDocument.Parse(line);
                            if (json.RootElement.TryGetProperty("id", out var id) && id.GetString() is { } key
                                && json.RootElement.TryGetProperty("thread_name", out var name) && name.GetString() is { Length: > 0 } value)
                                names[key] = value;
                        }
                        catch (JsonException)
                        {
                        }
                    }
                }
                codexNames = (length, names);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return codexNames.Names.GetValueOrDefault(session);
    }

    [GeneratedRegex(@"<[^<>]{1,200}>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"--resume[= ]""?([0-9a-fA-F-]{8,64})")]
    private static partial Regex ResumeArgument();

    [GeneratedRegex(@"eval '(.*)'(?: < /dev/null)?; \}", RegexOptions.Singleline)]
    private static partial Regex BashEval();
}

/// <summary>Reads the process list and process details without WMI.</summary>
internal static class ProcessTable
{
    private const int QueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    public static Dictionary<int, (int Parent, string Executable)> Snapshot()
    {
        var entries = new Dictionary<int, (int Parent, string Executable)>();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            return entries;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (Process32First(snapshot, ref entry))
        {
            do
            {
                entries[(int)entry.Pid] = ((int)entry.Parent, entry.Executable);
            } while (Process32Next(snapshot, ref entry));
        }
        return entries;
    }

    public static DateTime? StartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public static string? CommandLine(int pid)
    {
        using var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle.IsInvalid)
            return null;
        _ = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out int needed);
        if (needed <= 0 || needed > 1 << 20)
            return null;
        IntPtr buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, needed, out _) != 0)
                return null;
            // The buffer starts with a UNICODE_STRING that points into the same buffer.
            int bytes = Marshal.ReadInt16(buffer) & 0xFFFF;
            IntPtr text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, bytes / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint Pid;
        public IntPtr DefaultHeap;
        public uint Module;
        public uint Threads;
        public uint Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass,
        IntPtr information, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
