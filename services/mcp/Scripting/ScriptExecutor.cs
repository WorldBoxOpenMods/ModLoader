// Adapted from DebugToolbox, Copyright (c) 2023 WorldBoxOpenMods (MIT, see LICENSE).
using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NeoModLoader.Mcp.Events;
using Newtonsoft.Json.Linq;

namespace NeoModLoader.Mcp.Scripting;

internal sealed class ScriptExecutor
{
    public sealed class ExecutorStats
    {
        public long CompilationAttempts { get; set; }
        public long CompilationFailures { get; set; }
        public long CompiledScripts { get; set; }
        public long LoadedScriptAssemblies { get; set; }
        public long CompletedScripts { get; set; }
        public long FailedScripts { get; set; }
        public long ActiveScripts { get; set; }
        public long EmittedAssemblyAndPdbBytes { get; set; }
    }

    private readonly DebugRuntime _runtime;
    private readonly ScriptCompiler _compiler = new();
    private readonly ScriptResultFormatter _formatter;
    private long _compilationAttempts;
    private long _compilationFailures;
    private long _compiledScripts;
    private long _loadedScriptAssemblies;
    private long _completedScripts;
    private long _failedScripts;
    private long _activeScripts;
    private long _emittedBytes;

    public ScriptExecutor(DebugRuntime runtime)
    {
        _runtime = runtime;
        _formatter = new ScriptResultFormatter(runtime.Objects);
    }

    public async Task<ScriptRunResult> RunAsync(string source, int timeoutMs, CancellationToken request)
    {
        Interlocked.Increment(ref _compilationAttempts);
        var scriptId = Guid.NewGuid().ToString("N");
        // Resume on Unity's synchronization context before touching the game or running user code.
        var compilation = await Task.Run(() => _compiler.Compile(source, scriptId), request);
        request.ThrowIfCancellationRequested();
        if (!compilation.Success)
        {
            Interlocked.Increment(ref _compilationFailures);
            return new ScriptRunResult
            {
                ScriptId = scriptId,
                Diagnostics = compilation.Diagnostics,
                Events = Array.Empty<DebugEventRecord>()
            };
        }

        var compiled = compilation.Script;
        Interlocked.Increment(ref _compiledScripts);
        Interlocked.Add(ref _emittedBytes, compiled.Assembly.LongLength + compiled.Pdb.LongLength);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(request);
        cancellation.CancelAfter(timeoutMs);
        var cursor = _runtime.Events.CurrentSequence;
        using var context = new ScriptContext(_runtime, scriptId, cursor, cancellation.Token);
        var stopwatch = Stopwatch.StartNew();
        var result = new ScriptRunResult { ScriptId = scriptId, Diagnostics = compiled.Diagnostics };
        Interlocked.Increment(ref _activeScripts);
        ScriptExecutionContext.CurrentScriptId = scriptId;
        try
        {
            var assembly = Assembly.Load(compiled.Assembly);
            Interlocked.Increment(ref _loadedScriptAssemblies);
            _runtime.Sources.Register(assembly, compiled);
            var script = (IDebugScript)Activator.CreateInstance(assembly.GetType(compiled.EntryType, true));
            cancellation.Token.ThrowIfCancellationRequested();
            var value = await script.Run(context);
            cancellation.Token.ThrowIfCancellationRequested();
            result.Result = _formatter.Format(value);
            result.Success = true;
            Interlocked.Increment(ref _completedScripts);
            _runtime.Events.Publish("script", "info", $"Script {scriptId} completed");
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref _failedScripts);
            result.Error = _runtime.Sources.Report(error);
            _runtime.Events.Publish("script", "error", result.Error.Message, JObject.FromObject(result.Error));
        }
        finally
        {
            ScriptExecutionContext.CurrentScriptId = null;
            Interlocked.Decrement(ref _activeScripts);
        }

        result.DurationMs = stopwatch.Elapsed.TotalMilliseconds;
        result.Events = _runtime.Events.ReadSince(cursor, 512);
        return result;
    }

    public ExecutorStats GetStats()
    {
        return new ExecutorStats
        {
            CompilationAttempts = Interlocked.Read(ref _compilationAttempts),
            CompilationFailures = Interlocked.Read(ref _compilationFailures),
            CompiledScripts = Interlocked.Read(ref _compiledScripts),
            LoadedScriptAssemblies = Interlocked.Read(ref _loadedScriptAssemblies),
            CompletedScripts = Interlocked.Read(ref _completedScripts),
            FailedScripts = Interlocked.Read(ref _failedScripts),
            ActiveScripts = Interlocked.Read(ref _activeScripts),
            EmittedAssemblyAndPdbBytes = Interlocked.Read(ref _emittedBytes)
        };
    }
}
