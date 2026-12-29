// Adapted from DebugToolbox, Copyright (c) 2023 WorldBoxOpenMods (MIT, see LICENSE).
using System.Collections.Generic;
using NeoModLoader.Mcp.Diagnostics;
using NeoModLoader.Mcp.Events;
using Newtonsoft.Json.Linq;

namespace NeoModLoader.Mcp.Scripting;

internal sealed class ScriptDiagnostic
{
    public string Id { get; set; }
    public string Severity { get; set; }
    public string Message { get; set; }
    public string File { get; set; }
    public int? Line { get; set; }
    public int? Column { get; set; }
    public string Context { get; set; }
}

internal sealed class ScriptRunResult
{
    public string ScriptId { get; set; }
    public bool Success { get; set; }
    public double DurationMs { get; set; }
    public JToken Result { get; set; }
    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; set; }
    public ExceptionReport Error { get; set; }
    public IReadOnlyList<DebugEventRecord> Events { get; set; }
}

internal sealed class CompiledScript
{
    public string EntryType { get; set; }
    public string DocumentName { get; set; }
    public string Source { get; set; }
    public byte[] Assembly { get; set; }
    public byte[] Pdb { get; set; }
    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; set; }
}

internal sealed class ScriptCompilation
{
    public CompiledScript Script { get; set; }
    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; set; }
    public bool Success { get; set; }
}
