// Adapted from DebugToolbox, Copyright (c) 2023 WorldBoxOpenMods (MIT, see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using NeoModLoader.Mcp.Scripting;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace NeoModLoader.Mcp.Diagnostics;

internal sealed class SourceFrame
{
    public string Method { get; set; }
    public string Assembly { get; set; }
    public string File { get; set; }
    public int? Line { get; set; }
    public int IlOffset { get; set; }
    public string Context { get; set; }
}

internal sealed class ExceptionReport
{
    public string Type { get; set; }
    public string Message { get; set; }
    public string StackTrace { get; set; }
    public IReadOnlyList<SourceFrame> Frames { get; set; }
    public ExceptionReport Cause { get; set; }
}

internal sealed class SourceResolver
{
    // Retain a bounded set of script symbols in memory, never write client source to disk.
    private const int MaxRetainedScriptSymbols = 32;
    private readonly Dictionary<Guid, (byte[] Pdb, string Source, string DocumentName)> _sources = new();
    private readonly Queue<Guid> _scriptOrder = new();

    public int RetainedScriptSymbols => _sources.Count;

    public void Register(Assembly assembly, CompiledScript script)
    {
        var id = assembly.ManifestModule.ModuleVersionId;
        _sources[id] = (script.Pdb, script.Source, script.DocumentName);
        _scriptOrder.Enqueue(id);
        if (_scriptOrder.Count > MaxRetainedScriptSymbols) _sources.Remove(_scriptOrder.Dequeue());
    }

    public ExceptionReport Report(Exception exception)
    {
        exception = Unwrap(exception);
        return new ExceptionReport
        {
            Type = exception.GetType().FullName,
            Message = exception.Message,
            StackTrace = exception.ToString(),
            Frames = ResolveFrames(exception),
            Cause = exception.InnerException == null ? null : Report(exception.InnerException)
        };
    }

    private IReadOnlyList<SourceFrame> ResolveFrames(Exception exception)
    {
        var frames = new List<SourceFrame>();
        foreach (var frame in new StackTrace(exception, true).GetFrames() ?? Array.Empty<StackFrame>())
        {
            var method = frame.GetMethod();
            if (method == null) continue;

            var sourceFrame = new SourceFrame
            {
                Method = FormatMethod(method),
                Assembly = method.Module.Assembly.GetName().Name,
                IlOffset = frame.GetILOffset()
            };

            if (!TryResolve(method, frame.GetILOffset(), out var file, out var line, out var source))
            {
                file = frame.GetFileName();
                line = frame.GetFileLineNumber();
            }

            if (line > 0)
            {
                sourceFrame.File = file;
                sourceFrame.Line = line;
                sourceFrame.Context = BuildContext(source, line);
            }
            frames.Add(sourceFrame);
        }
        return frames;
    }

    private bool TryResolve(MethodBase method, int ilOffset, out string file, out int line, out string source)
    {
        file = null;
        line = 0;
        source = null;
        if (ilOffset < 0 || !_sources.TryGetValue(method.Module.ModuleVersionId, out var symbols)) return false;

        try
        {
            using var stream = new MemoryStream(symbols.Pdb, writable: false);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
            var reader = provider.GetMetadataReader();
            var token = method.MetadataToken;
            if ((token & unchecked((int)0xff000000)) != 0x06000000) return false;

            var handle = MetadataTokens.MethodDefinitionHandle(token & 0x00ffffff);
            var debugInfo = reader.GetMethodDebugInformation(handle);
            SequencePoint? selected = null;
            foreach (var point in debugInfo.GetSequencePoints())
            {
                if (point.IsHidden || point.Offset > ilOffset) continue;
                if (selected == null || point.Offset >= selected.Value.Offset)
                {
                    selected = point;
                }
            }
            if (selected == null) return false;

            var documentHandle = selected.Value.Document.IsNil ? debugInfo.Document : selected.Value.Document;
            file = documentHandle.IsNil ? symbols.DocumentName : reader.GetString(reader.GetDocument(documentHandle).Name);
            line = selected.Value.StartLine;
            source = symbols.Source;
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static string BuildContext(string source, int line)
    {
        if (string.IsNullOrEmpty(source)) return null;
        var lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (line < 1 || line > lines.Length) return null;

        var start = Math.Max(1, line - 4);
        var end = Math.Min(lines.Length, line + 4);
        var width = end.ToString().Length;
        var output = new List<string>();
        for (var current = start; current <= end; current++)
        {
            output.Add($"{(current == line ? '>' : ' ')} {current.ToString().PadLeft(width)} | {lines[current - 1]}");
        }
        return string.Join(Environment.NewLine, output);
    }

    private static string FormatMethod(MethodBase method)
    {
        var parameters = string.Join(", ", method.GetParameters().Select(item => item.ParameterType.Name));
        return $"{method.DeclaringType?.FullName}.{method.Name}({parameters})";
    }

    private static Exception Unwrap(Exception exception)
    {
        while (exception is TargetInvocationException && exception.InnerException != null)
        {
            exception = exception.InnerException;
        }

        if (exception is AggregateException aggregate)
        {
            exception = aggregate.Flatten().InnerExceptions.FirstOrDefault() ?? exception;
        }
        return exception;
    }
}
