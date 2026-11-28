using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--desktop-mcp", "claude" or "codex"])
            return DesktopMcp.Run(args[1]);
        if (args.Length > 0)
            return AgentSetup.Run(args);

        var sessionId = Process.GetCurrentProcess().SessionId;
        var pipeName = $"AgentAwake-{sessionId}";
        using var mutex = new Mutex(true, $@"Local\{pipeName}", out bool firstInstance);
        if (!firstInstance)
            return 0;

        ApplicationConfiguration.Initialize();
        using var app = new AwakeTray(pipeName, TrayLanguage.ForWindowsDisplayLanguage());
        Application.Run(app);
        return 0;
    }
}

internal sealed class AwakeTray : ApplicationContext
{
    private readonly TrayLanguage text;
    private readonly string logPath = Path.Combine(AppContext.BaseDirectory, "activity.log");
    private readonly TimeSpan grace = ReadGrace();
    private readonly Dictionary<(string Agent, string Session), ActiveTurn> active = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Control dispatch = new();
    private readonly DisplayMonitor monitor;
    private readonly NotifyIcon tray;
    private readonly Icon idleIcon = CreateTrayIcon(Color.FromArgb(100, 113, 131));
    private readonly Icon workingIcon = CreateTrayIcon(Color.FromArgb(21, 146, 76));
    private readonly Icon waitingIcon = CreateTrayIcon(Color.FromArgb(211, 128, 13));
    private readonly Icon errorIcon = CreateTrayIcon(Color.FromArgb(193, 50, 55));
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem status = new() { Enabled = false };
    private readonly ToolStripMenuItem desktops = new() { Enabled = false, Visible = false };
    private readonly ToolStripMenuItem display;
    private readonly ToolStripMenuItem autoStart;
    private readonly ToolStripMenuItem allowSleep;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private long? finishedAt;
    private PowerRequest? request;
    private bool requestError;

    public AwakeTray(string pipeName, TrayLanguage text)
    {
        this.text = text;
        display = new ToolStripMenuItem(text.KeepDisplay) { CheckOnClick = true };
        autoStart = new ToolStripMenuItem(text.AutoStart);
        allowSleep = new ToolStripMenuItem(text.AllowSleep);
        _ = dispatch.Handle;
        menu.Items.AddRange([status, desktops, new ToolStripSeparator(), autoStart, display, allowSleep,
            new ToolStripMenuItem(text.Exit, null, (_, _) => ExitThread())]);
        tray = new NotifyIcon { ContextMenuStrip = menu, Icon = idleIcon, Visible = true };
        tray.BalloonTipShown += (_, _) => Log("Windows displayed a task-start notification");
        menu.Opening += (_, _) =>
        {
            RefreshAutoStart();
            int count = HiddenWorkspace.CountActiveDesktops();
            desktops.Visible = count > 0;
            desktops.Text = string.Format(text.HiddenDesktops, count);
        };
        autoStart.Click += (_, _) => ToggleAutoStart();
        display.CheckedChanged += (_, _) => RefreshState();
        allowSleep.Click += (_, _) =>
        {
            foreach (var turn in active.Values)
                turn.Owner?.Dispose();
            active.Clear();
            finishedAt = null;
            Log("Manual release");
            RefreshState();
        };
        timer.Tick += (_, _) => Tick();
        monitor = new DisplayMonitor(Log, ReapplyPowerRequest);
        Log($"Started (grace {grace.TotalSeconds:g} s)");
        RefreshState();
        timer.Start();
        _ = Task.Run(() => ListenAsync(pipeName, shutdown.Token));
    }

    private void RefreshAutoStart() => autoStart.Checked = AgentSetup.IsAutoStartEnabled();

    private void ToggleAutoStart()
    {
        try
        {
            AgentSetup.SetAutoStart(!autoStart.Checked);
            RefreshAutoStart();
            Log($"Autostart {(autoStart.Checked ? "enabled" : "disabled")}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Log("Autostart change failed");
            MessageBox.Show(text.AutoStartError, "AgentAwake",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static Icon CreateTrayIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var background = new SolidBrush(color);
        using var glyph = new Pen(Color.White, 2.7f)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        };
        graphics.FillEllipse(background, 1, 1, 30, 30);
        graphics.DrawArc(glyph, 8, 9, 16, 16, -50, 280);
        graphics.DrawLine(glyph, 16, 6, 16, 15);
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private static TimeSpan ReadGrace()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "settings.json");
        if (File.Exists(path))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                if (json.RootElement.TryGetProperty("graceSeconds", out var value)
                    && value.TryGetInt32(out var seconds) && seconds is >= 1 and <= 86400)
                    return TimeSpan.FromSeconds(seconds);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
            }
        }
        return TimeSpan.FromMinutes(15);
    }

    private async Task ListenAsync(string pipeName, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stopping);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var reader = new StreamReader(server, leaveOpen: true);
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null || line.Length > 1024)
                    continue;
                var signal = JsonSerializer.Deserialize<HookSignal>(line);
                if (signal is null || !signal.IsValid)
                    continue;

                Process? owner = signal.Event == "UserPromptSubmit"
                    ? ProcessAncestry.FindAgent(server, signal.Agent) : null;
                try
                {
                    await dispatch.InvokeAsync(() => ApplySignal(signal, owner));
                }
                catch (OperationCanceledException)
                {
                    owner?.Dispose();
                    throw;
                }
                await server.WriteAsync("1"u8.ToArray(), timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
            {
                if (stopping.IsCancellationRequested)
                    return;
            }
        }
    }

    private void ApplySignal(HookSignal signal, Process? owner)
    {
        var key = (signal.Agent, signal.Session);
        bool notifyStart = false;
        if (signal.Event == "UserPromptSubmit")
        {
            notifyStart = !active.TryGetValue(key, out var previous) || previous.Id != signal.Turn;
            previous?.Owner?.Dispose();
            active[key] = new ActiveTurn(signal.Turn, owner);
            finishedAt = null;
        }
        else if (active.TryGetValue(key, out var current)
            && (signal.Event == "SessionEnd" || signal.Turn == current.Id))
        {
            RemoveTurn(key);
        }

        Log($"{signal.Agent} {signal.Event}, active={active.Count}");
        RefreshState();

        if (notifyStart)
        {
            string message = string.Format(text.TaskStarted, AgentName(signal.Agent));
            tray.ShowBalloonTip(0, "AgentAwake", message, ToolTipIcon.Info);
            Log($"{signal.Agent} task-start notification requested");
        }
    }

    private void RemoveTurn((string Agent, string Session) key)
    {
        active.Remove(key, out var turn);
        turn?.Owner?.Dispose();
        if (active.Count == 0)
            finishedAt = Stopwatch.GetTimestamp();
    }

    private void Tick()
    {
        foreach (var (key, turn) in active.ToArray())
        {
            if (turn.Owner?.HasExited == true)
            {
                RemoveTurn(key);
                Log($"{key.Agent} process exited, active={active.Count}");
            }
        }
        RefreshState();
    }

    private void ReapplyPowerRequest()
    {
        request?.Dispose();
        request = null;
        RefreshState();
    }

    private void RefreshState()
    {
        bool working = active.Count > 0;
        TimeSpan remaining = finishedAt is long start ? grace - Stopwatch.GetElapsedTime(start) : TimeSpan.Zero;
        bool waiting = remaining > TimeSpan.Zero;
        bool wanted = working || waiting;
        if (wanted && (request is null || request.KeepDisplay != display.Checked))
        {
            try
            {
                var next = new PowerRequest(display.Checked);
                request?.Dispose();
                request = next;
                requestError = false;
                Log($"Power request held ({(display.Checked ? "system + display" : "system")})");
            }
            catch (Win32Exception ex)
            {
                if (!requestError)
                    Log($"Power request failed (Win32 {ex.NativeErrorCode})");
                requestError = true;
            }
        }
        else if (!wanted && (request is not null || requestError))
        {
            request?.Dispose();
            request = null;
            requestError = false;
            Log("Power request released");
        }

        string state = working ? WorkingStatus()
            : waiting ? $"{text.Cooldown} ({remaining:mm\\:ss})"
            : text.SleepAllowed;
        if (requestError)
            state = working ? $"{state} | {text.PowerRequestError}" : text.PowerRequestError;
        status.Text = state;
        tray.Text = $"AgentAwake — {state}";
        tray.Icon = requestError ? errorIcon : working ? workingIcon : waiting ? waitingIcon : idleIcon;
        allowSleep.Enabled = wanted;
    }

    private string WorkingStatus()
    {
        var agents = active.Keys.GroupBy(key => key.Agent)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                string name = AgentName(group.Key);
                int count = group.Count();
                return count == 1 ? name : $"{name} ({count})";
            });
        return $"{text.Working} — {string.Join(" + ", agents)}";
    }

    private static string AgentName(string agent) => agent == "claude" ? "Claude Code" : "Codex";

    private void Log(string message)
    {
        try
        {
            File.AppendAllText(logPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shutdown.Cancel();
            timer.Dispose();
            monitor.Dispose();
            request?.Dispose();
            foreach (var turn in active.Values)
                turn.Owner?.Dispose();
            tray.Dispose();
            idleIcon.Dispose();
            workingIcon.Dispose();
            waitingIcon.Dispose();
            errorIcon.Dispose();
            menu.Dispose();
            dispatch.Dispose();
            Log("Exited");
        }
        base.Dispose(disposing);
    }

    private sealed record ActiveTurn(string? Id, Process? Owner);
}

internal sealed record HookSignal(string Agent, string Event, string Session, string? Turn)
{
    public bool IsValid => Agent is "codex" or "claude"
        && Event is "UserPromptSubmit" or "Stop" or "StopFailure" or "Interrupt" or "SessionEnd"
        && Session?.Length is > 0 and <= 128
        && (Turn is null || Turn.Length <= 128);
}

internal sealed class PowerRequest : IDisposable
{
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;
    private readonly SafeFileHandle handle;
    public bool KeepDisplay { get; }

    public PowerRequest(bool keepDisplay)
    {
        var reason = Marshal.StringToHGlobalUni("AgentAwake: active agent work or cooldown");
        try
        {
            var context = new ReasonContext { Flags = 1, Reason = reason };
            handle = PowerCreateRequest(ref context);
            if (handle.IsInvalid || !PowerSetRequest(handle, SystemRequired)
                || (keepDisplay && !PowerSetRequest(handle, DisplayRequired)))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            KeepDisplay = keepDisplay;
        }
        finally
        {
            Marshal.FreeHGlobal(reason);
        }
    }

    public void Dispose()
    {
        if (KeepDisplay)
            PowerClearRequest(handle, DisplayRequired);
        PowerClearRequest(handle, SystemRequired);
        handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr Reason;
        // The union also holds the larger detailed-reason variant.
        private uint reasonId;
        private uint stringCount;
        private IntPtr reasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int requestType);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int requestType);
}

internal sealed class DisplayMonitor : NativeWindow, IDisposable
{
    private static readonly Guid DisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private readonly Action<string> log;
    private readonly Action resume;
    private readonly IntPtr registration;

    public DisplayMonitor(Action<string> log, Action resume)
    {
        this.log = log;
        this.resume = resume;
        CreateHandle(new CreateParams());
        var guid = DisplayState;
        registration = RegisterPowerSettingNotification(Handle, ref guid, 0);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0218)
        {
            if (message.WParam == 0x8013 && message.LParam != IntPtr.Zero
                && Marshal.PtrToStructure<Guid>(message.LParam) == DisplayState
                && Marshal.ReadInt32(message.LParam, 16) == 4)
            {
                int state = Marshal.ReadInt32(message.LParam, 20);
                log($"Display {(state == 0 ? "off" : state == 1 ? "on" : "dimmed")}");
            }
            else if (message.WParam == 4)
                log("System suspend");
            else if (message.WParam == 18)
            {
                log("System resume");
                resume();
            }
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (registration != IntPtr.Zero)
            UnregisterPowerSettingNotification(registration);
        DestroyHandle();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr receiver, ref Guid setting, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr registration);
}

internal static class ProcessAncestry
{
    public static Process? FindAgent(NamedPipeServerStream pipe, string agent)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
            return null;
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            return null;

        var entries = new Dictionary<uint, (uint Parent, string Executable)>();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (Process32First(snapshot, ref entry))
        {
            do
            {
                entries[entry.Pid] = (entry.Parent, entry.Executable);
            } while (Process32Next(snapshot, ref entry));
        }

        for (int depth = 0; depth < 12 && entries.TryGetValue(pid, out var process); depth++)
        {
            if (process.Executable.Equals($"{agent}.exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var owner = Process.GetProcessById((int)pid);
                    // Open the process while the shell is still reporting the hook.
                    try
                    {
                        _ = owner.Handle;
                        return owner;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        owner.Dispose();
                        return null;
                    }
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
            pid = process.Parent;
        }
        return null;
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

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
