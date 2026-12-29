using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
        [JsonProperty("port")] public int Port { get; set; }
        [JsonProperty("access")] public string Access { get; set; }

        // Read the original two flags when no profile was selected.
        [JsonProperty("gameWrites", DefaultValueHandling = DefaultValueHandling.Ignore)]
        private bool GameWrites { get; set; }

        [JsonProperty("debugToolboxControl", DefaultValueHandling = DefaultValueHandling.Ignore)]
        private bool DebugToolboxControl { get; set; }

        public string Profile() => Access?.ToLowerInvariant() ?? (GameWrites, DebugToolboxControl) switch
        {
            (true, true) => "full",
            (true, false) => "reload",
            (false, true) => "control",
            _ => "readonly"
        };

        public void ApplyArguments(IEnumerable<string> arguments)
        {
            foreach (string argument in arguments)
            {
                if (argument == "--debug")
                    Enabled = true;
                else if (argument.StartsWith("--debug=", StringComparison.Ordinal))
                {
                    Access = argument.Substring("--debug=".Length);
                    Enabled = !string.Equals(Access, "off", StringComparison.OrdinalIgnoreCase);
                }
                else if (argument.StartsWith("--mcp-port=", StringComparison.Ordinal))
                {
                    if (!ushort.TryParse(argument.Substring("--mcp-port=".Length), out var port))
                        throw new ArgumentException("Expected --mcp-port=0 through 65535.");
                    Port = port;
                }
            }
        }
    }

    private readonly MCPService service;
    private readonly string sessionFile;

    private McpHost(Settings settings)
    {
        string profile = settings.Profile();
        var access = profile switch
        {
            "readonly" => McpAccess.ReadOnly,
            "reload" => McpAccess.GameWrites,
            "control" => McpAccess.DebugToolboxControl,
            "full" => McpAccess.GameWrites | McpAccess.DebugToolboxControl,
            _ => throw new ArgumentException("Expected MCP access readonly, reload, control or full.")
        };

        using var process = Process.GetCurrentProcess();
        sessionFile = Path.Combine(Paths.PersistentDataPath, $"nml-mcp-{process.Id}.json");
        service = StartService(access, settings.Port);
        try
        {
            WriteSession(process.Id, profile, access);
        }
        catch
        {
            service.Dispose();
            throw;
        }

        LogService.LogInfo($"MCP listening at {service.Url} ({access}). Session file: {sessionFile}");
    }

    private static MCPService StartService(McpAccess access, int preferredPort)
    {
        // HttpListener cannot bind port zero. Retry if a concurrent start claims the
        // OS-selected port between releasing the probe and opening the HTTP listener.
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            int port = preferredPort == 0 ? FindAvailablePort() : preferredPort;
            try
            {
                return new MCPService(access, port);
            }
            catch (Exception error) when (attempt < maxAttempts && AddressInUse(error))
            {
                if (preferredPort != 0)
                    LogService.LogWarning($"MCP port {preferredPort} is busy. Selecting a free port.");
                preferredPort = 0;
            }
        }
    }

    private static bool AddressInUse(Exception error) => error switch
    {
        SocketException socket => socket.SocketErrorCode == SocketError.AddressAlreadyInUse,
        // Windows HTTP.sys reports sharing violations or an already-registered prefix.
        HttpListenerException http => http.ErrorCode is 32 or 183 or (int)SocketError.AddressAlreadyInUse,
        _ => false
    };

    private static int FindAvailablePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint).Port;
    }

    private static Settings LoadSettings(string path)
    {
        if (!File.Exists(path))
        {
            // Two copies can share a profile and start for the first time together.
            string temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var defaults = new Settings { Access = "readonly" };
                File.WriteAllText(temporary, JsonConvert.SerializeObject(defaults, Formatting.Indented));
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path)) { }
            finally { File.Delete(temporary); }
        }

        return JsonConvert.DeserializeObject<Settings>(File.ReadAllText(path))
            ?? throw new JsonException("Empty MCP configuration.");
    }

    public static McpHost StartIfEnabled()
    {
        var path = Path.Combine(Paths.ModsConfigPath, "NeoModLoader.MCP.json");
        try
        {
            var settings = LoadSettings(path);
            settings.ApplyArguments(Environment.GetCommandLineArgs().Skip(1));
            return settings.Enabled ? new McpHost(settings) : null;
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

    private void WriteSession(int pid, string profile, McpAccess access)
    {
        var data = new
        {
            pid,
            gamePath = Paths.GamePath,
            profile,
            url = service.Url,
            token = service.SessionToken,
            access = access.ToString()
        };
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
