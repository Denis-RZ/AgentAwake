using System.IO;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

internal sealed class HiddenWorkspace : IDisposable
{
    internal const string DesktopPrefix = "AgentAwake-UI-";
    private const uint DesktopAccess = 0x00C3; // Read, create, enumerate and write desktop objects.
    private const uint CreateSuspendedWithoutConsole = 0x08000004;
    private SafeFileHandle job;
    private readonly IntPtr originalDesktop;
    private readonly IntPtr desktop;
    private readonly string name;
    private IntPtr inspectedWindow;
    private AutomationElement[] inspection = [];
    private int pageOffset;
    private AutomationElement[] inspectedElements = [];

    public HiddenWorkspace(string agent)
    {
        name = $"{DesktopPrefix}{agent}-{Guid.NewGuid():N}";
        originalDesktop = Native.GetThreadDesktop(Native.GetCurrentThreadId());
        job = CreateJob();
        try
        {
            desktop = Native.CreateDesktop(name, null, IntPtr.Zero, 0, DesktopAccess, IntPtr.Zero);
            if (desktop == IntPtr.Zero)
                throw Error();
            if (!Native.SetThreadDesktop(desktop))
            {
                var error = Error();
                Native.CloseDesktop(desktop);
                throw error;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static SafeFileHandle CreateJob()
    {
        // Closing the last job handle stops the apps and any child processes they launched.
        var handle = Native.CreateJobObject(IntPtr.Zero, null);
        var limits = new Native.JobLimits { Basic = new Native.BasicLimits { Flags = 0x2000 } };
        if (!handle.IsInvalid
            && Native.SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<Native.JobLimits>()))
            return handle;
        var error = Error();
        handle.Dispose();
        throw error;
    }

    public uint Launch(string executable, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)
            || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use the absolute path to an existing Windows .exe.");
        if (arguments.Any(argument => argument.Contains('\0')))
            throw new ArgumentException("Executable arguments cannot contain null characters.");
        executable = Path.GetFullPath(executable);
        var startup = new Native.StartupInfo
        {
            Size = Marshal.SizeOf<Native.StartupInfo>(),
            Desktop = $@"WinSta0\{name}"
        };
        var commandLine = new StringBuilder(string.Join(' ', arguments.Prepend(executable).Select(QuoteArgument)));
        if (!Native.CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateSuspendedWithoutConsole, IntPtr.Zero, Path.GetDirectoryName(executable), ref startup, out var process))
            throw Error();

        using var handle = new SafeFileHandle(process.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
        if (!Native.AssignProcessToJobObject(job, handle) || Native.ResumeThread(thread) == uint.MaxValue)
        {
            var error = Error();
            Native.TerminateProcess(handle, 1);
            throw error;
        }
        return process.Id;
    }

    private static string QuoteArgument(string argument)
    {
        var escaped = Regex.Replace(argument, @"(\\*)""", match =>
            new string('\\', match.Groups[1].Length * 2 + 1) + '"');
        return '"' + Regex.Replace(escaped, @"\\+$", match => match.Value + match.Value) + '"';
    }

    public IReadOnlyList<WorkspaceWindow> Windows()
    {
        var result = new List<WorkspaceWindow>();
        Native.EnumDesktopWindows(desktop, (handle, _) =>
        {
            if (!Native.IsWindowVisible(handle) || !OwnsWindow(handle))
                return true;
            var title = new StringBuilder(512);
            Native.GetWindowText(handle, title, title.Capacity);
            if (title.Length > 0)
                result.Add(new WorkspaceWindow(handle.ToString("X"), title.ToString()));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public object Inspect(string windowId, int offset)
    {
        const int pageSize = 150;
        var window = ResolveWindow(windowId);
        if (offset < 0 || (offset > 0 && (inspectedWindow != window || offset >= inspection.Length)))
            throw new ArgumentException("Start at offset 0 and use nextOffset from desktop_inspect.");
        inspectedElements = [];
        if (offset == 0)
        {
            ClearInspection();
            var root = AutomationElement.FromHandle(window);
            inspection = root.FindAll(TreeScope.Descendants, Condition.TrueCondition)
                .Cast<AutomationElement>().ToArray();
            inspectedWindow = window;
        }
        pageOffset = offset;
        var elements = new List<AutomationElement>();
        var result = new List<object>();
        int index = offset;
        for (; index < inspection.Length && elements.Count < pageSize; index++)
        {
            var element = inspection[index];
            try
            {
                var properties = element.Current;
                if (!OwnsProcess((uint)properties.ProcessId))
                    continue;
                string type = properties.ControlType.ProgrammaticName.Replace("ControlType.", "");
                bool canInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                bool canToggle = element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle);
                bool canSetValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
                    && !((ValuePattern)value).Current.IsReadOnly && !properties.IsPassword;
                string? currentValue = value is ValuePattern pattern && !properties.IsPassword
                    ? pattern.Current.Value : null;
                result.Add(new
                {
                    element = offset + elements.Count,
                    name = properties.Name,
                    type,
                    value = currentValue,
                    toggleState = canToggle ? ((TogglePattern)toggle).Current.ToggleState.ToString() : null,
                    canInvoke,
                    canToggle,
                    canSetValue
                });
                elements.Add(element);
            }
            catch (ElementNotAvailableException)
            {
                // A control may disappear while the app updates its window.
            }
        }
        inspectedElements = elements.ToArray();
        return new { window = windowId, elements = result, nextOffset = index < inspection.Length ? (int?)index : null };
    }

    public void Act(string windowId, int index, string action, string? text)
    {
        var window = ResolveWindow(windowId);
        if (inspectedWindow != window || index < pageOffset || index - pageOffset >= inspectedElements.Length)
            throw new ArgumentException("Inspect this window first to get current control IDs.");
        var element = inspectedElements[index - pageOffset];
        if (!OwnsProcess((uint)element.Current.ProcessId))
            throw new InvalidOperationException("The control no longer belongs to this workspace.");

        switch (action)
        {
            case "invoke" when element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke):
                ((InvokePattern)invoke).Invoke();
                break;
            case "toggle" when element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle):
                ((TogglePattern)toggle).Toggle();
                break;
            case "set_value" when text is not null && !element.Current.IsPassword
                && element.TryGetCurrentPattern(ValuePattern.Pattern, out var value):
                ((ValuePattern)value).SetValue(text);
                break;
            default:
                throw new ArgumentException("This action is unavailable for the selected control.");
        }
        ClearInspection();
    }

    public void Click(string windowId, int x, int y)
    {
        var target = ResolveWindow(windowId);
        using var dpi = new WindowDpiScope(target);
        if (!Native.GetWindowRect(target, out var frame))
            throw Error();
        if (x < 0 || y < 0 || x >= frame.Right - frame.Left || y >= frame.Bottom - frame.Top)
            throw new ArgumentException("The coordinates must be inside the captured window.");

        var screen = new Native.NativePoint { X = frame.Left + x, Y = frame.Top + y };
        var client = screen;
        while (true)
        {
            client = screen;
            if (!Native.ScreenToClient(target, ref client) || !Native.GetClientRect(target, out var bounds)
                || client.X < 0 || client.Y < 0 || client.X >= bounds.Right || client.Y >= bounds.Bottom)
                throw new ArgumentException("Click within the window's client area.");
            var child = Native.ChildWindowFromPointEx(target, client, 7);
            if (child == IntPtr.Zero || child == target)
                break;
            if (!OwnsWindow(child))
                throw new InvalidOperationException("The selected control is outside this workspace.");
            target = child;
        }

        var position = new IntPtr((client.Y << 16) | (client.X & 0xffff));
        if (!OwnsWindow(target))
            throw new InvalidOperationException("The selected control no longer belongs to this workspace.");
        if (!Native.PostMessage(target, 0x0201, new UIntPtr(1), position)
            || !Native.PostMessage(target, 0x0202, UIntPtr.Zero, position))
            throw Error();
        ClearInspection();
    }

    public byte[] Screenshot(string windowId)
    {
        var window = ResolveWindow(windowId);
        using var dpi = new WindowDpiScope(window);
        if (!Native.GetWindowRect(window, out var rect))
            throw Error();
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0 || (long)width * height > 12_000_000)
            throw new InvalidOperationException("The window has no usable bounds for capture.");

        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            IntPtr dc = graphics.GetHdc();
            try
            {
                if (Native.SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 3, 3000, out _) == IntPtr.Zero)
                    throw new InvalidOperationException("The application did not respond to window capture.");
                if (!OwnsWindow(window) || !Native.PrintWindow(window, dc, 0) || !OwnsWindow(window))
                    throw new InvalidOperationException("The workspace window could not be captured.");
            }
            finally
            {
                graphics.ReleaseHdc(dc);
            }
        }
        using var image = new MemoryStream();
        bitmap.Save(image, ImageFormat.Png);
        return image.ToArray();
    }

    public void Reset()
    {
        var replacement = CreateJob();
        if (!Native.TerminateJobObject(job, 0))
        {
            var error = Error();
            replacement.Dispose();
            throw error;
        }
        job.Dispose();
        job = replacement;
        ClearInspection();
    }

    private void ClearInspection()
    {
        inspectedWindow = IntPtr.Zero;
        inspection = [];
        inspectedElements = [];
    }

    private IntPtr ResolveWindow(string id)
    {
        if (!Windows().Any(window => window.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            || !nint.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out var handle)
            || !OwnsWindow(handle))
            throw new ArgumentException("Choose a window ID returned by desktop_windows in this workspace.");
        return handle;
    }

    private bool OwnsWindow(IntPtr handle)
    {
        Native.GetWindowThreadProcessId(handle, out uint pid);
        return OwnsProcess(pid);
    }

    private bool OwnsProcess(uint pid)
    {
        using var process = Native.OpenProcess(0x1000, false, pid);
        return !process.IsInvalid && Native.IsProcessInJob(process, job, out bool belongs) && belongs;
    }

    public static int CountActiveDesktops()
    {
        int count = 0;
        Native.EnumDesktops(Native.GetProcessWindowStation(), (name, _) =>
        {
            if (name.StartsWith(DesktopPrefix, StringComparison.Ordinal))
                count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    public void Dispose()
    {
        job.Dispose();
        Native.SetThreadDesktop(originalDesktop);
        Native.CloseDesktop(desktop);
    }

    private static Win32Exception Error() => new(Marshal.GetLastWin32Error());

    public sealed record WorkspaceWindow(string Id, string Title);

    private readonly struct WindowDpiScope(IntPtr window) : IDisposable
    {
        private readonly IntPtr previous = Native.SetThreadDpiAwarenessContext(
            Native.GetWindowDpiAwarenessContext(window));

        public void Dispose()
        {
            if (previous != IntPtr.Zero)
                Native.SetThreadDpiAwarenessContext(previous);
        }
    }

    private static class Native
    {
        public delegate bool WindowCallback(IntPtr window, IntPtr parameter);
        public delegate bool DesktopCallback([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct StartupInfo
        {
            public int Size;
            public string? Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public ushort ShowWindow, Reserved2Size;
            public IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public uint Id, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BasicLimits
        {
            public long ProcessUserTime, JobUserTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JobLimits
        {
            public BasicLimits Basic;
            public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateDesktop(string name, string? device, IntPtr devmode, uint flags, uint access, IntPtr security);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        public static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport("user32.dll")]
        public static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        public static extern IntPtr GetProcessWindowStation();
        [DllImport("user32.dll", EntryPoint = "EnumDesktopsW")]
        public static extern bool EnumDesktops(IntPtr station, DesktopCallback callback, IntPtr parameter);
        [DllImport("user32.dll")]
        public static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr window, out Rect rectangle);
        [DllImport("user32.dll")]
        public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr window, out Rect rectangle);
        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        public static extern IntPtr ChildWindowFromPointEx(IntPtr parent, NativePoint point, uint flags);
        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        public static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr window, IntPtr destination, uint flags);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        public static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint milliseconds, out UIntPtr result);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory,
            ref StartupInfo startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32.dll")]
        public static extern bool TerminateProcess(SafeFileHandle process, uint code);
        [DllImport("kernel32.dll")]
        public static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint process);
        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits info, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
        [DllImport("kernel32.dll")]
        public static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    }
}
