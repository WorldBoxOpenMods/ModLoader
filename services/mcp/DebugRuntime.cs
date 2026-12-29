// Adapted from DebugToolbox, Copyright (c) 2023 WorldBoxOpenMods (MIT, see LICENSE).
using System;
using System.Diagnostics;
using System.Linq;
using NeoModLoader.Mcp.Diagnostics;
using NeoModLoader.Mcp.Events;
using NeoModLoader.Mcp.Inspection;
using NeoModLoader.Mcp.Scripting;
using NeoModLoader.Mcp.Tracing;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NeoModLoader.Mcp;

internal sealed class DebugRuntime : IDisposable
{
    private readonly long _initialWorkingSet;

    internal DebugRuntime()
    {
        Dispatcher = new MainThreadDispatcher();
        Events = new DebugEventHub();
        Objects = new ObjectRegistry();
        Inspector = new ObjectInspector(Objects);
        ObjectOperations = new ObjectOperations(Objects, Inspector);
        Sources = new SourceResolver();
        Traces = new MethodTraceService(Inspector, Objects, Events);
        TraceSessions = new TraceRegistry(Traces);
        Scripts = new ScriptExecutor(this);
        using var process = Process.GetCurrentProcess();
        _initialWorkingSet = process.WorkingSet64;
    }

    public static int CurrentFrame { get; private set; }

    public MainThreadDispatcher Dispatcher { get; }
    public DebugEventHub Events { get; }
    public ObjectRegistry Objects { get; }
    public ObjectInspector Inspector { get; }
    public ObjectOperations ObjectOperations { get; }
    public SourceResolver Sources { get; }
    public MethodTraceService Traces { get; }
    public TraceRegistry TraceSessions { get; }
    public ScriptExecutor Scripts { get; }

    public void Start()
    {
        Application.logMessageReceivedThreaded += CaptureLog;
        Events.Publish("runtime", "info", "NML debugger ready");
    }

    private void CaptureLog(string message, string stack, LogType type)
    {
        if (type is LogType.Error or LogType.Assert or LogType.Exception or LogType.Warning)
            Events.Publish("unity", type == LogType.Warning ? "warning" : "error", message,
                new JObject { ["logType"] = type.ToString(), ["stackTrace"] = stack });
    }

    public void Update()
    {
        CurrentFrame = Time.frameCount;
        Dispatcher.Update();
    }

    public JObject GetStats()
    {
        var removedHandles = Objects.Cleanup();
        var objectStats = Objects.GetStats();
        var scriptStats = Scripts.GetStats();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var generatedAssemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Count(item => item.GetName().Name.StartsWith("NeoModLoader.Mcp.Script.", StringComparison.Ordinal));

        return new JObject
        {
            ["frame"] = CurrentFrame,
            ["managedMemoryBytes"] = GC.GetTotalMemory(false),
            ["workingSetBytes"] = process.WorkingSet64,
            ["workingSetGrowthSinceRuntimeStartBytes"] = process.WorkingSet64 - _initialWorkingSet,
            ["loadedAssemblies"] = AppDomain.CurrentDomain.GetAssemblies().Length,
            ["loadedScriptAssemblies"] = generatedAssemblies,
            ["scriptExecution"] = JObject.FromObject(scriptStats),
            ["retainedScriptSymbols"] = Sources.RetainedScriptSymbols,
            ["objectHandles"] = JObject.FromObject(objectStats),
            ["handlesRemovedByThisCheck"] = removedHandles,
            ["activeMethodTraces"] = TraceSessions.ActiveCount,
            ["assembliesCanUnload"] = false,
            ["restartRecommended"] = generatedAssemblies >= 256,
            ["recommendedScriptAssemblyLimit"] = 256
        };
    }

    public void Dispose()
    {
        Application.logMessageReceivedThreaded -= CaptureLog;
        Dispatcher.Update();
        try { TraceSessions.Dispose(); }
        finally { Traces.Dispose(); }
    }
}
