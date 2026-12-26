using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NeoModLoader.api;
using NeoModLoader.constants;
using UnityEngine;
using UnityEngine.SceneManagement;
using static NeoModLoader.utils.HttpUtils;

namespace NeoModLoader.services;
/// <summary>
/// NeoModLoaders MCP service for AI-Assisted mods. allows your mod to host a MCP server for your agent to interact with worldbox during runtime.
/// </summary>
public class MCPService : IDisposable
{
    public HttpListener Listener;
    private CancellationTokenSource cts;
    public McpServerOptions Options;
    private ModDeclare Declare;
    private ILoggerFactory Logger;
    /// <summary>
    /// creates a new MCPService. Hosts a server at http://127.0.0.1/<paramref name="port"/>/<paramref name="path"/>
    /// </summary>
    /// <param name="Active">Your mod declare.</param>
    /// <param name="CustomTools">any classes containg MCP tool methods you add. these methods must be public, static and have a <see cref="DescriptionAttribute"/> attribute</param>
    /// <param name="Logger">a logger for the MCP server</param>
    /// <param name="port">the port number of the server. by default it is 5050</param>
    /// <param name="path">the path of the server. by default it is nml</param>
    public MCPService(ModDeclare Active, IEnumerable<Type> CustomTools = null, ILoggerFactory Logger = null, int port = 5050, string path = "nml")
    {
        this.Logger = Logger;
        Declare = Active;
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        ForTools(typeof(MCPService), m => tools.Add(McpServerTool.Create(m, m.IsStatic ? null :this)));
        if (CustomTools != null)
        {
            foreach (var type in CustomTools)
            {
                ForTools(type, m => tools.Add(McpServerTool.Create(m)));
            }
        }
        Options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "NeoModLoader MCP Service",
                Version = "1.0.0"
            },
            Capabilities = new ServerCapabilities
            {
                Tools = new ToolsCapability()
            },
            ToolCollection = tools
        };
        Options.Filters.Request.CallToolFilters.Add(next => (request, cancellationToken) =>
            new ValueTask<CallToolResult>(
                RunAsync(async () => await next(request, cancellationToken).ConfigureAwait(false))));
        string URL = string.IsNullOrEmpty(path)
            ? $"http://{LocalHost}:{port}/"
            : $"http://{LocalHost}:{port}/{path}/";
        cts = new CancellationTokenSource();
        Listener = new HttpListener();
        Listener.Prefixes.Add(URL);
        Listener.Start();
        Task.Run(() => ListenLoopAsync(cts.Token, Listener, ReadMessage), cts.Token);
    }

    private async Task ReadMessage(string body, HttpListenerResponse response)
    {
        var message = JsonSerializer.Deserialize<JsonRpcMessage>(body, McpJsonUtilities.DefaultOptions);
        if (message == null)
        {
            throw new JsonException("Empty or null JSON-RPC message.");
        }

        var transport = new StreamableHttpServerTransport { Stateless = true };
        var server = McpServer.Create(transport, Options, Logger);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

        try
        { 
            _= server.RunAsync(reqCts.Token);

            response.StatusCode = message is JsonRpcRequest
                ? (int)HttpStatusCode.OK
                : (int)HttpStatusCode.Accepted;

            if (message is JsonRpcRequest)
            {
                response.ContentType = "text/event-stream";
                response.SendChunked = true;
                response.Headers["Cache-Control"] = "no-cache";
            }

            await transport.HandlePostRequestAsync(message, response.OutputStream, reqCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            reqCts.Cancel();
            await transport.DisposeAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }
    Task<T> RunAsync<T>(Func<Task<T>> asyncFunc)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Requests.Enqueue(async void () =>
        {
            try
            {
                T result = await asyncFunc().ConfigureAwait(false);
                tcs.SetResult(result);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }
    /// <summary>
    /// Processes all MCP Requests.
    /// </summary>
    public void Update()
    {
        while (Requests.TryDequeue(out var request))
        {
            request();
        }
    }
    readonly ConcurrentQueue<Action> Requests = new();
    /// <summary>
    /// Ends the MCP Session
    /// </summary>
    public void Dispose()
    {
        try
        {
            cts.Cancel();
            Listener.Stop();
            Listener.Close();
        }
        catch (Exception ex)
        {
            LogService.LogError($"MCP Stop error: {ex.Message}");
        }
        finally
        {
            cts.Dispose();
        }
    }

    static void ForTools(Type Class, Action<MethodInfo> action)
    {
        foreach (var method in Class.GetMethods().Where(m => m.GetCustomAttribute(typeof(DescriptionAttribute)) != null))
        {
            action(method);
        }
    }
    [Description("Checks if NeoModLoader MCP Service is active. (No response = not active)")]
    public static string GETMCPStatus() => "NeoModLoader MCP is running. Refer to the documentation https://markamibox.github.io/worldbox-modding-box/#/index to learn more about Worldbox modding";

    [Description("Gets the active mod declare (the mod that is using this service)")]
    public string GetDeclare() => Declare.Name;
    [Description("Reloads your IReloadable Mod and returns its status. also recompiles hotfixable methods")]
    public string ReloadMod()
    {
        if (!ModReloadService.CanReload(Declare))
        {
            return "Mod class is not IReloadable!";
        }
        return ModReloadService.ReloadMod(Declare) ? "Successfully reloaded" : "Failed to reload!";
    }
    
    [Description(@"Calls a static method in your mod, where MethodSignature is ""NameSpace.Class:Method"" arguments will always arrive as System.Text.Json.JsonElement. the returning object will be serialized as a JSON with only its public properties.")]
    public object CallModMethod(string MethodSignature, object[] arguments)
    {
         string[] Sig = MethodSignature.Split(':');
         if (!WorldBoxMod.TryGetLoadedMod(Declare, out var mod))
         {
             throw new McpException("failed to find main mod class. this shouldnt happen");
         }
         var method = mod.GetType().Assembly.GetType(Sig[0])
             ?.GetMethod(Sig[1], BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
         if (method == null)
         {
             throw new McpException($"failed to find Mod Method with signature {MethodSignature}");
         }
         if (method.GetParameters().Length != arguments.Length)
         {
             throw new McpException($"methods argument count mismatch! expected {method.GetParameters().Length}, got {arguments.Length}");
         }
         return method.Invoke(null, arguments);
    }
    private const int MaxLogLines = 300;
    private static readonly Queue<string> RecentLogs = new();
    static MCPService()
    {
        Application.logMessageReceivedThreaded += OnLog;
    }
    private static void OnLog(string condition, string stackTrace, LogType type)
    {
        if (!tracklogs)
        {
            return;
        }
        string line = $"[{type}] {condition}";
        lock (RecentLogs)
        {
            RecentLogs.Enqueue(line.Length > 2000 ? line.Substring(0, 2000) + "..." : line);
            while (RecentLogs.Count > MaxLogLines) RecentLogs.Dequeue();
        }
    }

    // ------------------------------------------------------------------ NeoModLoader

    [Description("Lists every mod NeoModLoader recognizes, with its uid, version, load state and whether it is enabled.")]
    public static string ListMods()
    {
        var sb = new StringBuilder();
        foreach (var pair in WorldBoxMod.AllRecognizedMods)
        {
            ModDeclare d = pair.Key;
            sb.AppendLine($"{d.Name} | uid={d.UID} | version={d.Version} | state={pair.Value}");
        }

        return sb.Length == 0 ? "No mods recognized." : sb.ToString();
    }

    [Description("Gets detailed information about one mod by its uid (author, version, dependencies, folder, type).")]
    public static string GetModInfo(string uid)
    {
        if (!utils.ModInfoUtils.TryGetRecognizedMod(uid, out ModDeclare d))
            return $"No recognized mod with uid '{uid}'. Use list_mods to see valid uids.";
        return $"Name: {d.Name}\nUID: {d.UID}\nAuthor: {d.Author}\nVersion: {d.Version}\n" +
               $"Description: {d.Description}\nType: {d.ModType}\nFolder: {d.FolderPath}\n" +
               $"Dependencies: {string.Join(", ", d.Dependencies ?? Array.Empty<string>())}\n" +
               $"OptionalDependencies: {string.Join(", ", d.OptionalDependencies ?? Array.Empty<string>())}\n" +
               $"IncompatibleWith: {string.Join(", ", d.IncompatibleWith ?? Array.Empty<string>())}\n" +
               $"TargetGameBuild: {d.TargetGameBuild}\nState: {WorldBoxMod.AllRecognizedMods[d]}\n" +
               $"FailReason: {d.FailReason}";
    }

    [Description("Lists the mods that are loaded and running right now.")]
    public static string ListLoadedMods()
    {
        var sb = new StringBuilder();
        foreach (IMod mod in WorldBoxMod.LoadedMods)
        {
            ModDeclare d = mod.GetDeclaration();
            sb.AppendLine($"{d.Name} | uid={d.UID} | version={d.Version} | reloadable={mod is IReloadable}");
        }

        return sb.Length == 0 ? "No mods loaded." : sb.ToString();
    }

    [Description("Gets the folders NeoModLoader uses (mods, compiled mods, config, NML).")]
    public static string GetNmlPaths() =>
        $"ModsPath: {Paths.ModsPath}\nNativeModsPath: {Paths.NativeModsPath}\nNMLPath: {Paths.NMLPath}\n" +
        $"CompiledModsPath: {Paths.CompiledModsPath}\nModsConfigPath: {Paths.ModsConfigPath}\n" +
        $"PersistentDataPath: {Paths.PersistentDataPath}";

    [Description("Writes an info message to the NeoModLoader log and Unity console.")]
    public static string LogInfo(string message)
    {
        LogService.LogInfo(message);
        return "logged";
    }

    [Description("Writes a warning message to the NeoModLoader log and Unity console.")]
    public static string LogWarning(string message)
    {
        LogService.LogWarning(message);
        return "logged";
    }

    [Description("Writes an error message to the NeoModLoader log and Unity console.")]
    public static string LogError(string message)
    {
        LogService.LogError(message);
        return "logged";
    }

    private static bool tracklogs = false;
    [Description("defines weather to track logs or not for GetRecentLogs")]
    public static string TrackLogs(bool Track)
    {
        tracklogs = Track;
        return Track ? "Tracking Logs" : "Stopped Tracking Logs!";
    }
    [Description("Gets the most recent Unity log lines (newest last). Optionally keep only lines containing a filter text. TrackLogs must be enabled first.")]
    public static string GetRecentLogs(int count = 50, string filter = null)
    {
        if (count < 1) count = 1;
        if (count > MaxLogLines) count = MaxLogLines;
        string[] lines;
        lines = RecentLogs.ToArray();
        IEnumerable<string> query = lines;

        if (!string.IsNullOrEmpty(filter))
            query = query.Where(l => l.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        string[] all = query.ToArray();
        string[] picked = all.Skip(Math.Max(0, all.Length - count)).ToArray();
        return picked.Length == 0 ? "No matching log lines." : string.Join("\n", picked);
    }
    // ------------------------------------------------------------------ Unity

    [Description("Gets Unity and application info: product, versions, platform, frame rate, time scale, screen size and memory use.")]
    public static string GetUnityInfo() =>
        $"Version: {Application.version}\nUnity: {Application.unityVersion}\n" +
        $"Platform: {Application.platform}\nFrame: {Time.frameCount}\nFPS (smoothed): {1f / Mathf.Max(Time.smoothDeltaTime, 0.0001f):F1}\n" +
        $"TimeScale: {Time.timeScale}\nRealtimeSinceStartup: {Time.realtimeSinceStartup:F1}s\n" +
        $"Screen: {Screen.width}x{Screen.height}\nManagedMemoryMB: {GC.GetTotalMemory(false) / 1048576.0:F1}";

    [Description("Lists the root GameObjects of the active scene with their active state and child counts.")]
    public static string ListRootGameObjects()
    {
        var sb = new StringBuilder();
        foreach (GameObject go in SceneManager.GetActiveScene().GetRootGameObjects())
            sb.AppendLine($"{go.name} | active={go.activeSelf} | children={go.transform.childCount}");
        return sb.ToString();
    }

    [Description("Lists the direct children of a GameObject given by its path, for example 'Root/Child'. Use list_root_game_objects to find roots.")]
    public static string GetGameObjectChildren(string path)
    {
        Transform t = FindByPath(path);
        if (t == null) return $"No GameObject at path '{path}'.";
        var sb = new StringBuilder();
        for (int i = 0; i < t.childCount; i++)
        {
            Transform c = t.GetChild(i);
            sb.AppendLine($"{c.name} | active={c.gameObject.activeSelf} | children={c.childCount}");
        }

        return sb.Length == 0 ? "No children." : sb.ToString();
    }

    [Description("Describes a GameObject given by its path: active state, tag, layer, position, rotation, scale and component types.")]
    public static string GetGameObject(string path)
    {
        Transform t = FindByPath(path);
        if (t == null) return $"No GameObject at path '{path}'.";
        GameObject go = t.gameObject;
        string components = string.Join(", ", go.GetComponents<UnityEngine.Component>().Where(c => c != null).Select(c => c.GetType().Name));
        return $"Name: {go.name}\nActiveSelf: {go.activeSelf}\nActiveInHierarchy: {go.activeInHierarchy}\n" +
               $"Tag: {go.tag}\nLayer: {go.layer}\nPosition: {t.position}\nLocalPosition: {t.localPosition}\n" +
               $"Rotation: {t.rotation.eulerAngles}\nScale: {t.localScale}\nChildren: {t.childCount}\nComponents: {components}";
    }

    [Description("Shows or hides a GameObject given by its path. Changes game state.")]
    public static string SetGameObjectActive(string path, bool active)
    {
        Transform t = FindByPath(path);
        if (t == null) return $"No GameObject at path '{path}'.";
        t.gameObject.SetActive(active);
        return $"'{path}' active = {t.gameObject.activeSelf}";
    }

    private static Transform FindByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string[] parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        Transform current = null;
        foreach (GameObject root in SceneManager.GetActiveScene().GetRootGameObjects())
        {
            if (root.name == parts[0])
            {
                current = root.transform;
                break;
            }
        }

        for (int i = 1; current != null && i < parts.Length; i++) current = current.Find(parts[i]);
        return current;
    }

    // ------------------------------------------------------------------ WorldBox

    [Description("Gets the state of the loaded WorldBox world: name, size, year, pause state and counts of units, cities, kingdoms and buildings.")]
    public static string GetWorldInfo()
    {
        MapBox world = MapBox.instance;
        if (world == null || world.map_stats == null) return "No world is loaded.";
        return $"WorldName: {world.map_stats.name}\nSize: {MapBox.width}x{MapBox.height}\n" +
               $"Year: {world.map_stats.history_current_year}\nWorldTime: {world.map_stats.world_time:F1}\n" +
               $"Paused: {world._is_paused}\nUnits: {world.units?.Count}\nCities: {world.cities?.list.Count}\n" +
               $"Kingdoms: {world.kingdoms?.list.Count}\nBuildings: {world.buildings?.Count}";
    }
}