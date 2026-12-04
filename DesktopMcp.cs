using System.IO;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Runtime.InteropServices;

internal static class DesktopMcp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Tool[] Tools =
    [
        new("desktop_launch", "Launch a local Windows application on this hidden workspace. Requires an absolute path to an existing .exe.", """
            {"type":"object","properties":{"executable":{"type":"string"},"args":{"type":"array","items":{"type":"string"}}},"required":["executable"],"additionalProperties":false}
            """),
        new("desktop_windows", "List visible windows in this workspace, including untitled dialogs. ownerId links a dialog to its visible owner in the workspace.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """),
        new("desktop_inspect", "Read a page of accessible controls in one owned window. Pass nextOffset to continue until it is null. Use element IDs from the current page only. Start again without an offset after an action.", """
            {"type":"object","properties":{"window":{"type":"string"},"offset":{"type":"integer","minimum":0}},"required":["window"],"additionalProperties":false}
            """),
        new("desktop_act", "Act on a control from the latest desktop_inspect result. Select an item with canSelect, or expand/collapse a control with expandState. Inspect again to verify the outcome.", """
            {"type":"object","properties":{"window":{"type":"string"},"element":{"type":"integer","minimum":0},"action":{"enum":["invoke","toggle","set_value","select","expand","collapse"]},"text":{"type":"string"}},"required":["window","element","action"],"additionalProperties":false}
            """),
        new("desktop_screenshot", "Capture one owned window as PNG. If the app returns a blank client area, use desktop_inspect to verify its state.", """
            {"type":"object","properties":{"window":{"type":"string"}},"required":["window"],"additionalProperties":false}
            """),
        new("desktop_click", "Post a left click to coordinates in a PNG of an owned window. x and y are relative to the screenshot. Inspect again to verify the result.", """
            {"type":"object","properties":{"window":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0}},"required":["window","x","y"],"additionalProperties":false}
            """),
        new("desktop_drag", "Post a left-button drag from one screenshot-relative point to another in the same owned window. Inspect or capture the result afterwards.", """
            {"type":"object","properties":{"window":{"type":"string"},"fromX":{"type":"integer","minimum":0},"fromY":{"type":"integer","minimum":0},"toX":{"type":"integer","minimum":0},"toY":{"type":"integer","minimum":0}},"required":["window","fromX","fromY","toX","toY"],"additionalProperties":false}
            """),
        new("desktop_scroll", "Post vertical mouse wheel input to a point relative to the screenshot. Positive notches scroll up, negative notches scroll down. Verify the resulting scroll position.", """
            {"type":"object","properties":{"window":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"notches":{"type":"integer","minimum":-10,"maximum":10,"not":{"const":0}}},"required":["window","x","y","notches"],"additionalProperties":false}
            """),
        new("desktop_key", "Post one navigation key to the focused control in an owned window. This uses window messages. Verify the result with inspection or a screenshot.", """
            {"type":"object","properties":{"window":{"type":"string"},"key":{"enum":["Tab","Enter","Escape","Space","PageUp","PageDown","End","Home","Left","Up","Right","Down"]}},"required":["window","key"],"additionalProperties":false}
            """),
        new("desktop_reset", "Stop the applications launched in this workspace. Other workspaces and the user's desktop are unaffected.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """)
    ];

    public static int Run(string agent)
    {
        int exitCode = 1;
        var worker = new Thread(() => exitCode = Serve(agent));
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return exitCode;
    }

    private static int Serve(string agent)
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            HiddenWorkspace? workspace = null;
            try
            {
                while (input.ReadLine() is { } line)
                {
                    try
                    {
                        using var request = JsonDocument.Parse(line);
                        var message = request.RootElement;
                        if (message.ValueKind != JsonValueKind.Object)
                        {
                            WriteError(output, null, -32600, "Invalid request");
                            continue;
                        }
                        if (!message.TryGetProperty("id", out var id))
                            continue;
                        if (!message.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                        {
                            WriteError(output, id, -32600, "Invalid request");
                            continue;
                        }
                        message.TryGetProperty("params", out var parameters);
                        switch (method.GetString())
                        {
                            case "initialize":
                                var requested = parameters.ValueKind == JsonValueKind.Object
                                    && parameters.TryGetProperty("protocolVersion", out var version)
                                    && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
                                WriteResult(output, id, new
                                {
                                    protocolVersion = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"
                                        ? requested : "2025-11-25",
                                    capabilities = new { tools = new { } },
                                    serverInfo = new { name = "agentawake-desktop", version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) }
                                });
                                break;
                            case "ping":
                                WriteResult(output, id, new { });
                                break;
                            case "tools/list":
                                WriteResult(output, id, new
                                {
                                    tools = Tools.Select(tool => new { tool.Name, tool.Description, inputSchema = Schema(tool.Schema) })
                                });
                                break;
                            case "tools/call":
                                try
                                {
                                    string name = ReadString(parameters, "name");
                                    parameters.TryGetProperty("arguments", out var arguments);
                                    workspace ??= new HiddenWorkspace(agent);
                                    WriteResult(output, id, Call(workspace, name, arguments));
                                }
                                catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException
                                    or Win32Exception or COMException or IOException or UnauthorizedAccessException or NotSupportedException
                                    or ElementNotAvailableException or ElementNotEnabledException or FormatException)
                                {
                                    WriteResult(output, id, new { isError = true, content = new[] { Text(error.Message) } });
                                }
                                break;
                            default:
                                WriteError(output, id, -32601, "Method not found");
                                break;
                        }
                    }
                    catch (JsonException)
                    {
                        WriteError(output, null, -32700, "Parse error");
                    }
                }
            }
            finally
            {
                workspace?.Dispose();
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            using var diagnostics = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false));
            diagnostics.WriteLine(error.Message);
            return 1;
        }
    }

    private static object Call(HiddenWorkspace workspace, string name, JsonElement arguments)
    {
        switch (name)
        {
            case "desktop_launch":
                string executable = ReadString(arguments, "executable");
                string[] args = arguments.TryGetProperty("args", out var argsValue)
                    ? argsValue.EnumerateArray().Select(arg => arg.GetString() ?? throw new ArgumentException("Expected string arguments.")).ToArray()
                    : [];
                return Describe(new { processId = workspace.Launch(executable, args) });
            case "desktop_windows":
                return Describe(new { windows = workspace.Windows() });
            case "desktop_inspect":
                return Describe(workspace.Inspect(ReadString(arguments, "window"),
                    arguments.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0));
            case "desktop_act":
                string? text = arguments.TryGetProperty("text", out var value) ? value.GetString() : null;
                workspace.Act(ReadString(arguments, "window"), arguments.GetProperty("element").GetInt32(),
                    ReadString(arguments, "action"), text);
                return Describe(new { sent = true });
            case "desktop_screenshot":
                byte[] image = workspace.Screenshot(ReadString(arguments, "window"));
                return new { content = new[] { new { type = "image", data = Convert.ToBase64String(image), mimeType = "image/png" } } };
            case "desktop_click":
                workspace.Click(ReadString(arguments, "window"), arguments.GetProperty("x").GetInt32(),
                    arguments.GetProperty("y").GetInt32());
                return Describe(new { sent = true });
            case "desktop_drag":
                workspace.Drag(ReadString(arguments, "window"), arguments.GetProperty("fromX").GetInt32(),
                    arguments.GetProperty("fromY").GetInt32(), arguments.GetProperty("toX").GetInt32(),
                    arguments.GetProperty("toY").GetInt32());
                return Describe(new { sent = true });
            case "desktop_scroll":
                workspace.Scroll(ReadString(arguments, "window"), arguments.GetProperty("x").GetInt32(),
                    arguments.GetProperty("y").GetInt32(), arguments.GetProperty("notches").GetInt32());
                return Describe(new { sent = true });
            case "desktop_key":
                workspace.PressKey(ReadString(arguments, "window"), ReadString(arguments, "key"));
                return Describe(new { sent = true });
            case "desktop_reset":
                workspace.Reset();
                return Describe(new { reset = true });
            default:
                throw new ArgumentException("Unknown desktop tool.");
        }
    }

    private static string ReadString(JsonElement item, string name) => item.GetProperty(name).GetString()
        ?? throw new ArgumentException($"A string is required for {name}.");

    private static JsonElement Schema(string value)
    {
        using var schema = JsonDocument.Parse(value);
        return schema.RootElement.Clone();
    }

    private static object Describe(object value) => new { content = new[] { Text(JsonSerializer.Serialize(value, Json)) } };
    private static object Text(string text) => new { type = "text", text };

    private static void WriteResult(TextWriter writer, JsonElement id, object result)
        => writer.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, Json));
    private static void WriteError(TextWriter writer, JsonElement? id, int code, string message)
        => writer.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, Json));

    private sealed record Tool(string Name, string Description, string Schema);
}
