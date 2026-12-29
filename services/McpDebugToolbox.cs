using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoModLoader.services;

/// <summary>Exposes the installed DebugToolbox runtime without creating a second debugger or opening its RPC session file.</summary>
internal sealed class McpDebugToolbox(bool allowControl)
{
    private const string RuntimeType = "DebugToolbox.Runtime.DebugRuntime";
    private const string ModType = "DebugToolbox.ModClass";
    private const int MaxDepth = 3;

    internal static bool IsReadOnly(string name) => name is nameof(DebugToolboxEventsRead)
        or nameof(DebugToolboxObjectsInspect) or nameof(DebugToolboxObjectsGetField)
        or nameof(DebugToolboxTraceRead) or nameof(DebugToolboxRuntimeStats);

    [Description("Compiles and runs a DebugToolbox script in the game. Available with DebugToolbox control enabled.")]
    public async Task<string> DebugToolboxScriptRun(string source, CancellationToken cancellationToken, int timeoutMs = 10000)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new McpException("A script is required.");
        var scripts = Component(Runtime(), "Scripts");
        int timeout = UnityEngine.Mathf.Clamp(timeoutMs, 1, 25000);
        var job = Task.Run(async () =>
        {
            var task = (Task)Invoke(scripts, "RunAsync", source, timeout);
            await task.ConfigureAwait(false);
            return Encode(task.GetType().GetProperty("Result").GetValue(task));
        }, cancellationToken);

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelled.TrySetResult(true));
        if (await Task.WhenAny(job, cancelled.Task).ConfigureAwait(false) != job)
        {
            _ = ObserveFailureAsync(job);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return await job.ConfigureAwait(false);
    }

    private static async Task ObserveFailureAsync(Task job)
    {
        try { await job.ConfigureAwait(false); }
        catch (Exception error) { LogService.LogWarningConcurrent($"DebugToolbox script ended after cancellation: {error.Message}"); }
    }

    [Description("Reads DebugToolbox events after a sequence number.")]
    public string DebugToolboxEventsRead(long since = 0, int limit = 100) =>
        Encode(Invoke(Component(Runtime(), "Events"), "ReadSince", since, UnityEngine.Mathf.Clamp(limit, 1, 512)));

    [Description("Inspects a DebugToolbox handle. Read-only sessions see public instance fields. Traversal and property getters require control.")]
    public string DebugToolboxObjectsInspect(string handle, int depth = 1, bool includeProperties = false)
    {
        if (includeProperties && !allowControl) throw new McpException("Reading properties requires DebugToolbox control.");
        var runtime = Runtime();
        var objects = Component(runtime, "Objects");
        var value = Invoke(objects, "Resolve", handle);
        if (!allowControl)
        {
            var snapshot = (JObject)Invoke(objects, "Reference", value);
            snapshot["fields"] = new JArray(value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Take(128).Select(field => ReadOnlyField(objects, value, field)));
            return Encode(snapshot);
        }
        return Encode(Invoke(Component(runtime, "Inspector"), "Inspect", value, Depth(depth), includeProperties));
    }

    [Description("Reads a field on a DebugToolbox handle. Read-only sessions can read public instance fields.")]
    public string DebugToolboxObjectsGetField(string handle, string field, int depth = 0)
    {
        var runtime = Runtime();
        if (allowControl) return Encode(Invoke(Component(runtime, "ObjectOperations"), "GetField", handle, field, Depth(depth)));

        var objects = Component(runtime, "Objects");
        var value = Invoke(objects, "Resolve", handle);
        var member = value.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new McpException("This session can only read public instance fields.");
        return Encode(ReadOnlyField(objects, value, member));
    }

    // DebugToolbox's full inspector can enumerate user code even with property getters disabled.
    private static JObject ReadOnlyField(object objects, object target, FieldInfo field)
    {
        var value = field.GetValue(target);
        JToken snapshot = value switch
        {
            null => JValue.CreateNull(),
            Enum enumeration => new JValue(enumeration.ToString()),
            string or char or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal or DateTime or Guid => JToken.FromObject(value),
            _ => (JToken)Invoke(objects, "Reference", value)
        };
        return new JObject { ["name"] = field.Name, ["field"] = field.Name,
            ["fieldType"] = field.FieldType.FullName, ["value"] = snapshot };
    }

    [Description("Sets a field on a DebugToolbox object handle.")]
    public string DebugToolboxObjectsSetField(string handle, string field, JsonElement value, int depth = 0) =>
        Encode(Invoke(Component(Runtime(), "ObjectOperations"), "SetField", handle, field, JToken.Parse(value.GetRawText()), Depth(depth)));

    [Description("Invokes a method on a DebugToolbox object handle.")]
    public string DebugToolboxObjectsInvoke(string handle, string method, JsonElement[] arguments = null,
        string[] parameterTypes = null, int depth = 0)
    {
        var values = new JArray((arguments ?? Array.Empty<JsonElement>()).Select(argument => JToken.Parse(argument.GetRawText())));
        return Encode(Invoke(Component(Runtime(), "ObjectOperations"), "Invoke", handle, method, values, parameterTypes, Depth(depth)));
    }

    [Description("Releases a DebugToolbox object handle.")]
    public bool DebugToolboxObjectsRelease(string handle) =>
        (bool)Invoke(Component(Runtime(), "Objects"), "Release", handle);

    [Description("Starts a DebugToolbox method trace.")]
    public string DebugToolboxTraceStart(string type, string method, string[] parameterTypes = null,
        bool includeArguments = true, bool includeResult = true, bool includeStackTrace = false, int maxEvents = 512)
    {
        var traces = Component(Runtime(), "TraceSessions");
        var start = traces.GetType().GetMethod("Start") ?? throw Incompatible();
        var options = Activator.CreateInstance(start.GetParameters()[3].ParameterType);
        Set(options, "IncludeArguments", includeArguments);
        Set(options, "IncludeResult", includeResult);
        Set(options, "IncludeStackTrace", includeStackTrace);
        Set(options, "MaxEvents", UnityEngine.Mathf.Clamp(maxEvents, 1, 4096));
        return Encode(Invoke(traces, "Start", type, method, parameterTypes, options));
    }

    [Description("Reads a DebugToolbox method trace.")]
    public string DebugToolboxTraceRead(string traceId) =>
        Encode(Invoke(Component(Runtime(), "TraceSessions"), "Read", traceId));

    [Description("Stops a DebugToolbox method trace.")]
    public string DebugToolboxTraceStop(string traceId) =>
        Encode(Invoke(Component(Runtime(), "TraceSessions"), "Stop", traceId));

    [Description("Reads the active DebugToolbox runtime statistics.")]
    public string DebugToolboxRuntimeStats() => Encode(Invoke(Runtime(), "GetStats"));

    private static int Depth(int depth) => UnityEngine.Mathf.Clamp(depth, 0, MaxDepth);
    private static string Encode(object value) => JsonConvert.SerializeObject(value, Formatting.None);

    private static object Runtime()
    {
        var mod = WorldBoxMod.LoadedMods.FirstOrDefault(item => item.GetType().FullName == ModType);
        var instance = mod?.GetType().Assembly.GetType(RuntimeType)?.GetProperty("Instance")?.GetValue(null);
        return instance ?? throw new McpException("These tools require a running DebugToolbox mod.");
    }

    private static McpException Incompatible() => new("The installed DebugToolbox does not expose the expected runtime API.");

    private static object Component(object target, string property) =>
        target.GetType().GetProperty(property)?.GetValue(target) ?? throw Incompatible();

    private static void Set(object target, string property, object value) =>
        (target.GetType().GetProperty(property) ?? throw Incompatible()).SetValue(target, value);

    private static object Invoke(object target, string method, params object[] args)
    {
        try
        {
            return (target.GetType().GetMethod(method) ?? throw Incompatible()).Invoke(target, args);
        }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            throw new McpException(error.InnerException.Message);
        }
    }
}
