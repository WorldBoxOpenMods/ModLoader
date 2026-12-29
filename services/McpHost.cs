using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NeoModLoader.constants;
using Newtonsoft.Json;
using UnityEngine;

namespace NeoModLoader.services;

/// <summary>Lifecycle and local client discovery for NML's own opt-in MCP endpoint.</summary>
internal sealed class McpHost : IDisposable
{
    private sealed class Settings
    {
        [JsonProperty("enabled")] public bool Enabled { get; set; }
        [JsonProperty("port")] public int Port { get; set; } = 5050;
        [JsonProperty("gameWrites")] public bool GameWrites { get; set; }
        [JsonProperty("debugToolboxControl")] public bool DebugToolboxControl { get; set; }
    }

    private readonly MCPService service;
    private readonly string sessionFile;

    private McpHost(Settings settings)
    {
        var access = McpAccess.ReadOnly;
        if (settings.GameWrites) access |= McpAccess.GameWrites;
        if (settings.DebugToolboxControl) access |= McpAccess.DebugToolboxControl;

        using var process = Process.GetCurrentProcess();
        sessionFile = Path.Combine(Paths.PersistentDataPath, $"nml-mcp-{process.Id}.json");
        service = new MCPService(access, settings.Port);
        try
        {
            WriteSession(process.Id, access);
        }
        catch
        {
            service.Dispose();
            throw;
        }

        LogService.LogInfo($"MCP listening at {service.Url} ({access}). Session file: {sessionFile}");
    }

    public static McpHost StartIfEnabled()
    {
        var path = Path.Combine(Paths.ModsConfigPath, "NeoModLoader.MCP.json");
        try
        {
            Settings settings;
            if (File.Exists(path))
            {
                settings = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(path))
                    ?? throw new JsonException("Empty MCP configuration.");
            }
            else
            {
                settings = new Settings();
                File.WriteAllText(path, JsonConvert.SerializeObject(settings, Formatting.Indented));
            }

            bool debug = Environment.GetCommandLineArgs().Skip(1).Contains("--debug");
            if (!settings.Enabled && !debug) return null;
            return new McpHost(settings);
        }
        catch (Exception error)
        {
            LogService.LogError($"MCP startup failed ({path}): {error.Message}");
            return null;
        }
    }

    // On Unix restrict the open file before writing any part of the credential.
    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int RestrictFile(IntPtr descriptor, uint mode);

    private void WriteSession(int pid, McpAccess access)
    {
        var data = new { pid, url = service.Url, token = service.SessionToken, access = access.ToString() };
        var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data, Formatting.Indented));
        string temporaryPath = sessionFile + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (Application.platform != RuntimePlatform.WindowsPlayer &&
                    Application.platform != RuntimePlatform.WindowsEditor &&
                    RestrictFile(file.SafeFileHandle.DangerousGetHandle(), 0x180) != 0) // 0600
                    throw new IOException("Unable to restrict MCP session permissions.");
                file.Write(bytes, 0, bytes.Length);
            }

            // A previous process with the same PID may have exited without cleaning up.
            File.Delete(sessionFile);
            File.Move(temporaryPath, sessionFile);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public void Update() => service.Update();

    public void Dispose()
    {
        try { service.Dispose(); }
        catch (Exception error) { LogService.LogWarning($"MCP shutdown failed: {error.Message}"); }
        finally
        {
            try { File.Delete(sessionFile); }
            catch (Exception error) { LogService.LogWarning($"MCP session cleanup failed: {error.Message}"); }
        }
    }
}
