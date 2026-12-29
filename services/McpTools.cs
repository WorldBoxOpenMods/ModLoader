using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using NeoModLoader.Mcp;
using NeoModLoader.Mcp.Inspection;
using NeoModLoader.Mcp.Tracing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoModLoader.services;

/// <summary>The built-in debugger shares the hosting endpoint's lifetime and permissions.</summary>
internal sealed class McpTools(DebugRuntime runtime, bool allowControl)
{
    private const int MaxDepth = 3;

    internal static bool IsReadOnly(string name) => name is nameof(ListMods) or nameof(EventsRead)
        or nameof(ObjectsInspect) or nameof(ObjectsGetField)
        or nameof(TraceRead) or nameof(RuntimeStats);

    [Description("Runs trusted C# statements on the Unity main thread. Return a value or use await Game.NextFrame(). Timeout is cooperative.")]
    public async Task<string> ScriptRun(string source, CancellationToken cancellationToken, int timeoutMs = 10000)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new McpException("A script is required.");
        var result = await runtime.Scripts.RunAsync(source, UnityEngine.Mathf.Clamp(timeoutMs, 1, 25000), cancellationToken);
        return Encode(result);
    }

    [Description("Reads runtime events after a sequence number.")]
    public string EventsRead(long since = 0, int limit = 100) =>
        Encode(runtime.Events.ReadSince(since, UnityEngine.Mathf.Clamp(limit, 1, 512)));

    [Description("Inspects an object by handle. Read-only sessions see public instance fields. Traversal and property getters require control.")]
    public string ObjectsInspect(string handle, int depth = 1, bool includeProperties = false)
    {
        if (includeProperties && !allowControl) throw new McpException("Reading properties requires the control or full profile.");
        var objects = runtime.Objects;
        var value = objects.Resolve(handle);
        if (!allowControl)
        {
            var snapshot = objects.Reference(value);
            snapshot["fields"] = new JArray(value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Take(128).Select(field => ReadOnlyField(objects, value, field)));
            return Encode(snapshot);
        }
        return Encode(runtime.Inspector.Inspect(value, Depth(depth), includeProperties));
    }

    [Description("Reads an object field by handle. Read-only sessions can read public instance fields.")]
    public string ObjectsGetField(string handle, string field, int depth = 0)
    {
        if (allowControl) return Encode(runtime.ObjectOperations.GetField(handle, field, Depth(depth)));

        var objects = runtime.Objects;
        var value = objects.Resolve(handle);
        var member = value.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new McpException("This session can only read public instance fields.");
        return Encode(ReadOnlyField(objects, value, member));
    }

    // The full inspector can enumerate user code even with property getters disabled.
    private static JObject ReadOnlyField(ObjectRegistry objects, object target, FieldInfo field)
    {
        var value = field.GetValue(target);
        JToken snapshot = value switch
        {
            null => JValue.CreateNull(),
            Enum enumeration => new JValue(enumeration.ToString()),
            string or char or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal or DateTime or Guid => JToken.FromObject(value),
            _ => objects.Reference(value)
        };
        return new JObject { ["name"] = field.Name, ["field"] = field.Name,
            ["fieldType"] = field.FieldType.FullName, ["value"] = snapshot };
    }

    [Description("Sets a field on an object handle.")]
    public string ObjectsSetField(string handle, string field, JsonElement value, int depth = 0) =>
        Encode(runtime.ObjectOperations.SetField(handle, field, JToken.Parse(value.GetRawText()), Depth(depth)));

    [Description("Invokes a method on an object handle.")]
    public string ObjectsInvoke(string handle, string method, JsonElement[] arguments = null,
        string[] parameterTypes = null, int depth = 0)
    {
        var values = new JArray((arguments ?? Array.Empty<JsonElement>()).Select(argument => JToken.Parse(argument.GetRawText())));
        return Encode(runtime.ObjectOperations.Invoke(handle, method, values, parameterTypes, Depth(depth)));
    }

    [Description("Releases an object handle.")]
    public bool ObjectsRelease(string handle) =>
        runtime.Objects.Release(handle);

    [Description("Starts a method trace.")]
    public string TraceStart(string type, string method, string[] parameterTypes = null,
        bool includeArguments = true, bool includeResult = true, bool includeStackTrace = false, int maxEvents = 512)
    {
        return Encode(runtime.TraceSessions.Start(type, method, parameterTypes, new MethodTraceOptions
        {
            IncludeArguments = includeArguments,
            IncludeResult = includeResult,
            IncludeStackTrace = includeStackTrace,
            MaxEvents = UnityEngine.Mathf.Clamp(maxEvents, 1, 4096)
        }));
    }

    [Description("Reads a method trace.")]
    public string TraceRead(string traceId) =>
        Encode(runtime.TraceSessions.Read(traceId));

    [Description("Stops a method trace.")]
    public string TraceStop(string traceId) =>
        Encode(runtime.TraceSessions.Stop(traceId));

    [Description("Reads Unity, FPS, WorldBox simulation, memory, script and tracing statistics.")]
    public string RuntimeStats()
    {
        var stats = runtime.GetStats();
        stats["unity"] = MCPService.GetUnityInfo();
        stats["world"] = MCPService.GetSimState();
        return Encode(stats);
    }

    [Description("Lists mods with UID, load state and object handle for inspection. Supply uid for details.")]
    public string ListMods(string uid = null, bool loadedOnly = false)
    {
        var mods = new JArray();
        foreach (var entryPair in WorldBoxMod.AllRecognizedMods)
        {
            var mod = entryPair.Key;
            if (uid != null && mod.UID != uid) continue;
            bool loaded = WorldBoxMod.TryGetLoadedMod(mod, out var instance);
            if (loadedOnly && !loaded) continue;
            var entry = new JObject
            {
                ["uid"] = mod.UID, ["name"] = mod.Name, ["version"] = mod.Version,
                ["state"] = entryPair.Value.ToString(), ["loaded"] = loaded, ["reloadable"] = instance is api.IReloadable,
                ["handle"] = loaded ? runtime.Objects.Register(instance) : null
            };
            if (uid != null) entry["details"] = MCPService.GetModInfo(uid);
            mods.Add(entry);
        }
        return Encode(mods);
    }

    private static int Depth(int depth) => UnityEngine.Mathf.Clamp(depth, 0, MaxDepth);
    private static string Encode(object value) => JsonConvert.SerializeObject(value, Formatting.None);
}
