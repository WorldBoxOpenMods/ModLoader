using System.Collections;
using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NeoModLoader.api;
using NeoModLoader.constants;
using NeoModLoader.Mcp;
using UnityEngine;
using UnityEngine.SceneManagement;
using static NeoModLoader.utils.HttpUtils;

namespace NeoModLoader.services;
/// <summary>Capabilities that a mod explicitly enables for its authenticated MCP clients.</summary>
[Flags]
public enum McpAccess
{
    /// <summary>Game inspection and read-only debugging operations.</summary>
    ReadOnly = 0,
    /// <summary>Game changes and explicitly registered custom methods.</summary>
    GameWrites = 1,
    /// <summary>Script execution, object changes and trace control.</summary>
    DebugToolboxControl = 2,
    /// <summary>Only the host's registered custom tools, including writes. Use this mode on its own.</summary>
    CustomOnly = 4
}

/// <summary>Hosts an authenticated Streamable HTTP MCP endpoint on loopback.</summary>
/// <remarks>
/// Configure the client with <see cref="Url"/> and the <c>Authorization: Bearer</c> header containing
/// <see cref="SessionToken"/>. Call <see cref="Update"/> on the Unity main thread and dispose the service
/// when the owner stops. The debugger is built into NML.
/// </remarks>
public class MCPService : IDisposable
{
    private const int MaxDispatchesPerFrame = 8;
    private readonly DebugRuntime runtime;
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly LinkedList<Action> requests = new();
    private readonly McpServerPrimitiveCollection<McpServerTool> tools = new();
    private readonly MethodInfo[] customMethods;
    private readonly ModDeclare Declare;
    private readonly ILoggerFactory Logger;
    private readonly Task listening;
    private int disposed;

    /// <summary>Loopback URL to configure in the MCP client.</summary>
    public string Url { get; }
    /// <summary>Per-instance secret. Supply as a Bearer token in the client's Authorization header and keep it out of logs.</summary>
    public string SessionToken { get; }

    /// <summary>Starts the inspection-only service on the given loopback port and path.</summary>
    public MCPService(ModDeclare Active, IEnumerable<Type> CustomTools = null, ILoggerFactory Logger = null,
        int port = 5050, string path = "nml") : this(Active, McpAccess.ReadOnly, CustomTools, Logger, port, path)
    {
    }

    /// <summary>Starts the service with the requested permissions.</summary>
    /// <remarks>
    /// Custom tool methods must be public, static and have a <see cref="DescriptionAttribute"/>.
    /// <see cref="McpAccess.CustomOnly"/> exposes those methods alone and skips debugger initialization.
    /// Use <see cref="McpServerToolAttribute.ReadOnly"/> only for tools that have no side effects.
    /// Enable <see cref="McpAccess.GameWrites"/> or <see cref="McpAccess.DebugToolboxControl"/> only for a trusted client.
    /// </remarks>
    public MCPService(ModDeclare Active, McpAccess access, IEnumerable<Type> CustomTools = null,
        ILoggerFactory Logger = null, int port = 5050, string path = "nml")
        : this(access, port, path, Active ?? throw new ArgumentNullException(nameof(Active)), CustomTools, Logger)
    {
    }

    internal MCPService(McpAccess access, int port, string path = "nml", ModDeclare active = null,
        IEnumerable<Type> customTools = null, ILoggerFactory logger = null)
    {
        Declare = active;
        Logger = logger;
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        string route = path?.Trim('/') ?? "";
        if (route.Split('/').Any(segment => segment is "." or ".." ||
                segment.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-' or '.'))))
            throw new ArgumentException("Invalid MCP route.", nameof(path));

        bool customOnly = access == McpAccess.CustomOnly;
        if (access.HasFlag(McpAccess.CustomOnly) && !customOnly)
            throw new ArgumentException("CustomOnly cannot be combined with other permissions.", nameof(access));

        customMethods = (customTools ?? Array.Empty<Type>())
            .SelectMany(type => ToolMethods(type, BindingFlags.Public | BindingFlags.Static)).Distinct().ToArray();
        if (customOnly)
        {
            foreach (var method in customMethods)
            {
                if (method.DeclaringType.Assembly == typeof(MCPService).Assembly)
                    throw new ArgumentException("CustomOnly cannot register NML tools.", nameof(customTools));
                tools.Add(McpServerTool.Create(method));
            }
        }
        else
        {
            runtime = new DebugRuntime();
            RegisterDebugTools(access);
        }

        var token = new byte[32];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(token);
        SessionToken = Convert.ToBase64String(token);
        Url = $"http://{LocalHost}:{port}/" + (route.Length == 0 ? "" : route + "/");
        try
        {
            listener.Prefixes.Add(Url);
            listener.Start();
            runtime?.Start();
        }
        catch
        {
            listener.Close();
            runtime?.Dispose();
            lifetime.Dispose();
            throw;
        }

        var stopping = lifetime.Token;
        listening = Task.Run(() => ListenLoopAsync(listener, IsAuthorized, ReadMessage, stopping));
    }

    private void RegisterDebugTools(McpAccess access)
    {
        bool gameWrites = access.HasFlag(McpAccess.GameWrites);
        bool debugControl = access.HasFlag(McpAccess.DebugToolboxControl);
        tools.Add(McpServerTool.Create((Func<string, string, string>)GetPatches));
        tools.Add(McpServerTool.Create((Func<int, string, int, string>)ReadLogFile));
        tools.Add(McpServerTool.Create((Func<string[], string>)GetGameInfo));
        if (gameWrites)
            tools.Add(McpServerTool.Create((Func<string, string>)ReloadModByUid));

        foreach (var method in customMethods)
        {
            if (gameWrites || method.GetCustomAttribute<McpServerToolAttribute>()?.ReadOnly == true)
                tools.Add(McpServerTool.Create(method));
        }

        if (gameWrites && Declare != null && customMethods.Length > 0)
            tools.Add(McpServerTool.Create(typeof(MCPService).GetMethod(nameof(CallModMethod)), this));

        var debugger = new McpTools(runtime, debugControl);
        foreach (var method in ToolMethods(typeof(McpTools), BindingFlags.Public | BindingFlags.Instance))
        {
            if (debugControl || McpTools.IsReadOnly(method.Name))
                tools.Add(McpServerTool.Create(method, debugger));
        }
    }

    private bool IsAuthorized(string header)
    {
        const string prefix = "Bearer ";
        if (header == null || header.Length != prefix.Length + SessionToken.Length ||
            !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        int difference = 0;
        for (int i = 0; i < SessionToken.Length; i++)
            difference |= header[prefix.Length + i] ^ SessionToken[i];
        return difference == 0;
    }

    private async Task ReadMessage(string body, HttpListenerResponse response, CancellationToken deadline)
    {
        var message = JsonSerializer.Deserialize<JsonRpcMessage>(body, McpJsonUtilities.DefaultOptions)
            ?? throw new JsonException("Empty or null JSON-RPC message.");

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "NeoModLoader MCP Service", Version = "1.0.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            ToolCollection = tools
        };
        options.Filters.Request.CallToolFilters.Add(next => async (request, cancellationToken) =>
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
            return await RunOnMainThreadAsync(() => next(request, call.Token), call.Token).ConfigureAwait(false);
        });

        await using var transport = new StreamableHttpServerTransport { Stateless = true };
        await using var server = McpServer.Create(transport, options, Logger);
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        var run = server.RunAsync(requestLifetime.Token);
        try
        {
            response.StatusCode = (int)(message is JsonRpcRequest ? HttpStatusCode.OK : HttpStatusCode.Accepted);
            if (message is JsonRpcRequest)
            {
                response.ContentType = "text/event-stream";
                response.SendChunked = true;
                response.Headers["Cache-Control"] = "no-cache";
            }

            await transport.HandlePostRequestAsync(message, response.OutputStream, requestLifetime.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            requestLifetime.Cancel();
            try { await run.ConfigureAwait(false); }
            catch (OperationCanceledException) when (requestLifetime.IsCancellationRequested) { }
        }
    }

    private async Task<T> RunOnMainThreadAsync<T>(Func<ValueTask<T>> action, CancellationToken token)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<Action> pending;
        lock (requests)
        {
            pending = requests.AddLast(() =>
            {
                if (!token.IsCancellationRequested)
                    _ = CompleteDispatchAsync(action, completion, token);
            });
        }
        using var registration = token.Register(() =>
        {
            lock (requests)
            {
                if (pending.List != null) requests.Remove(pending);
            }
            completion.TrySetCanceled(token);
        });
        return await completion.Task.ConfigureAwait(false);
    }

    private static async Task CompleteDispatchAsync<T>(Func<ValueTask<T>> action,
        TaskCompletionSource<T> completion, CancellationToken token)
    {
        try { completion.TrySetResult(await action().ConfigureAwait(false)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.TrySetCanceled(token); }
        catch (Exception ex) { completion.TrySetException(ex); }
    }

    /// <summary>Processes queued tool calls on Unity's main thread.</summary>
    public void Update()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        runtime?.Update();
        for (int i = 0; i < MaxDispatchesPerFrame; i++)
        {
            Action request;
            lock (requests)
            {
                if (requests.First == null) break;
                request = requests.First.Value;
                requests.RemoveFirst();
            }
            request();
        }
    }

    /// <summary>Stops listening and cancels queued or ongoing requests.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        listener.Close();
        _ = FinishListeningAsync();
        runtime?.Dispose();
    }

    private async Task FinishListeningAsync()
    {
        try { await listening.ConfigureAwait(false); }
        catch (Exception ex) { LogService.LogErrorConcurrent($"MCP listener stopped: {ex.Message}"); }
        finally
        {
            lifetime.Dispose();
        }
    }

    private static IEnumerable<MethodInfo> ToolMethods(Type type, BindingFlags flags) =>
        type.GetMethods(flags).Where(method => !method.ContainsGenericParameters &&
            method.GetCustomAttribute<DescriptionAttribute>() != null);

    [Description("Checks if NeoModLoader MCP Service is active. (No response = not active)")]
    public static string GETMCPStatus() => "NeoModLoader MCP is running.";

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

    [Description("Calls a public static method explicitly registered by the host mod. MethodSignature is TypeName:Method.")]
    public object CallModMethod(string MethodSignature, JsonElement[] arguments)
    {
        if (!WorldBoxMod.TryGetLoadedMod(Declare, out var mod))
            throw new McpException("The host mod is not loaded.");

        var methods = customMethods.Where(method => method.DeclaringType.Assembly == mod.GetType().Assembly &&
            $"{method.DeclaringType.FullName}:{method.Name}" == MethodSignature).ToArray();
        if (methods.Length != 1)
            throw new McpException("The method must be uniquely registered by this host mod.");

        var method = methods[0];
        var parameters = method.GetParameters();
        if (arguments == null || parameters.Length != arguments.Length)
            throw new McpException($"Expected {parameters.Length} method arguments.");

        var bound = new object[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            try
            {
                bound[i] = parameters[i].ParameterType == typeof(JsonElement)
                    ? arguments[i]
                    : JsonSerializer.Deserialize(arguments[i].GetRawText(), parameters[i].ParameterType);
            }
            catch (Exception error) when (error is JsonException or NotSupportedException)
            {
                throw new McpException($"Argument '{parameters[i].Name}' must be {parameters[i].ParameterType.Name}.");
            }
        }

        return method.Invoke(null, bound);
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
    // ------------------------------------------------------------------ Unity

    // Only the selected getters run on the Unity thread.
    private static readonly Dictionary<string, Func<object>> GameInfoFields = new()
    {
        ["pid"] = () =>
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return process.Id;
        },
        ["gamePath"] = () => Paths.GamePath,
        ["persistentDataPath"] = () => Paths.PersistentDataPath,
        ["version"] = () => Application.version,
        ["build"] = () => Config.versionCodeText,
        ["unityVersion"] = () => Application.unityVersion,
        ["platform"] = () => Application.platform.ToString(),
        ["loadedMods"] = () => WorldBoxMod.LoadedMods.Count,
        ["frame"] = () => Time.frameCount,
        ["fps"] = () => FPS.fps,
        ["smoothedFps"] = () => 1f / Mathf.Max(Time.smoothDeltaTime, 0.0001f),
        ["timeScale"] = () => Time.timeScale,
        ["uptimeSeconds"] = () => Time.realtimeSinceStartup,
        ["screen.width"] = () => Screen.width,
        ["screen.height"] = () => Screen.height,
        ["managedMemoryBytes"] = () => GC.GetTotalMemory(false),
        ["gameLoaded"] = () => Config.game_loaded,
        ["worldLoading"] = () => Config.worldLoading,
        ["world.width"] = () => MapBox.width,
        ["world.height"] = () => MapBox.height,
        ["world.units"] = () => World.world.units.Count,
        ["world.buildings"] = () => World.world.buildings.Count,
        ["world.cities"] = () => World.world.cities.Count,
        ["world.kingdoms"] = () => World.world.kingdoms.Count,
        ["world.year"] = () => Date.getCurrentYear(),
        ["world.speed"] = () => Config.time_scale_asset?.id,
        ["world.paused"] = () => Config.paused,
        ["world.speedIds"] = () => AssetManager.time_scales.list.Select(asset => asset.id).ToArray()
    };

    /// <summary>Returns the full game snapshot.</summary>
    public static string GetGameInfo() => GetGameInfo(null);

    [Description("Gets WorldBox and Unity versions, process and game paths, FPS, display, memory, loading state and simulation statistics. The world is null while loading.")]
    public static string GetGameInfo(
        [Description("Optional case-sensitive field paths, e.g. [\"fps\", \"screen.width\", \"world.units\", \"world.year\"]. Use screen or world for a whole group. Omit for all fields. An empty array returns {}.")]
        string[] fields = null)
    {
        HashSet<string> selected = null;
        if (fields != null)
        {
            selected = new HashSet<string>(fields, StringComparer.Ordinal);
            foreach (string field in selected)
            {
                if (string.IsNullOrWhiteSpace(field))
                    throw new McpException("Field names must be non-empty strings.");
                if (field is not ("screen" or "world") && !GameInfoFields.ContainsKey(field))
                    throw new McpException($"Unknown game field '{field}'. Available fields: screen, world, {string.Join(", ", GameInfoFields.Keys)}.");
            }
        }

        var result = new Dictionary<string, object>();
        foreach (var entry in GameInfoFields)
        {
            string path = entry.Key;
            int dot = path.IndexOf('.');
            if (dot < 0)
            {
                if (selected == null || selected.Contains(path)) result[path] = entry.Value();
                continue;
            }

            string group = path.Substring(0, dot);
            if (selected != null && !selected.Contains(group) && !selected.Contains(path)) continue;
            if (!result.TryGetValue(group, out var nested))
            {
                nested = group == "world" && NoWorld ? null : new Dictionary<string, object>();
                result[group] = nested;
            }
            if (nested is Dictionary<string, object> values)
                values[path.Substring(dot + 1)] = entry.Value();
        }

        return JsonSerializer.Serialize(result);
    }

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

    [Description("uses a GodPower. if it requires a worldtile, provide X and Y. otherwise keep them 0")]
    public static string UsePower(string ID, int X, int Y)
    {
        GodPower power = AssetManager.powers.get(ID);
        if (power == null)
        {
            return $"GodPower {ID} not found!";
        }
        return power.click_power_action(World.world.GetTile(X, Y), power)
            ? "Power returned true"
            : "Power returned false";
    }
    // for: testing a change in another reloadable mod. can go wrong: only [Hotfixable] methods change, a compile error leaves the old code running
    [Description("Recompile and hot-reload a loaded mod by uid from list_mods. On failure the last successful patch stays active.")]
    public static string ReloadModByUid(string uid)
    {
        foreach (IMod mod in WorldBoxMod.LoadedMods)
        {
            if (mod.GetDeclaration().UID != uid) continue;
            if (mod is not IReloadable) return uid + " is not IReloadable";
            return ModReloadService.ReloadMod(mod.GetDeclaration()) ? "reloaded " + uid : "failed to reload " + uid + ", see events_read";
        }
        return "no loaded mod with uid " + uid;
    }

    // for: errors with their stack trace, also the ones from before the server started. can go wrong: a log that is being written can end in half a line
    [Description("Reads the end of Unity's Player.log. filter keeps lines containing it, after adds that many lines behind each match (stack traces). Try filter=Exception after=15.")]
    public static string ReadLogFile(int lines = 80, string filter = null, int after = 0)
    {
        using var file = new FileStream(Application.consoleLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Seek(-Math.Min(file.Length, 2_000_000), SeekOrigin.End);
        string[] all = new StreamReader(file).ReadToEnd().Split('\n');
        List<string> picked = new();
        int left = 0;
        foreach (string line in all)
        {
            if (string.IsNullOrEmpty(filter) || line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) left = after + 1;
            if (left-- > 0) picked.Add(line.TrimEnd());
        }
        return string.Join("\n", picked.Skip(Math.Max(0, picked.Count - Math.Min(Math.Max(lines, 1), 500))));
    }
    static bool NoWorld => !Config.game_loaded || Config.worldLoading || World.world == null;
    // for: is the world ready, how big, how fast. can go wrong: nothing
    [Description("World facts: map size, units, buildings, cities, kingdoms, year, speed, paused, loading, and the speed ids SetSpeed takes.")]
    public static string GetSimState() => NoWorld
        ? $"no world ready (game_loaded={Config.game_loaded}, loading={Config.worldLoading})"
        : $"map {MapBox.width}x{MapBox.height}\nunits {World.world.units.Count}\nbuildings {World.world.buildings.Count}\ncities {World.world.cities.Count}\n" +
          $"kingdoms {World.world.kingdoms.Count}\nyear {Date.getCurrentYear()}\nspeed {Config.time_scale_asset.id}\npaused {Config.paused}\n" +
          $"speed ids: {string.Join(", ", AssetManager.time_scales.list.Select(a => a.id))}";

    // for: the same test at another speed. can go wrong: changes the player's game, the fastest speeds make big worlds crawl
    [Description("Sets the world speed by id (see GetSimState). Changes game state.")]
    public static string SetSpeed(string id)
    {
        if (!AssetManager.time_scales.has(id)) return "unknown speed id, see GetSimState";
        Config.setWorldSpeed(id, true);
        return "speed " + Config.time_scale_asset.id;
    }

    // for: stopping the world to look at it. can go wrong: the pause button of the UI may show the old state
    [Description("Pauses or unpauses the world. Changes game state.")]
    public static string SetPaused(bool paused)
    {
        Config.paused = paused;
        return "paused " + Config.paused;
    }

    // for: the same start for every test. can go wrong: EVERYTHING UNSAVED IN THE OPEN WORLD IS LOST. loading takes seconds, wait with GetSimState
    [Description("Loads the save in a slot. The open world is NOT saved first. Returns at once, poll GetSimState until the world is ready.")]
    public static string LoadSaveSlot(int slot)
    {
        if (!SaveManager.doesSaveExist(SaveManager.getSlotSavePath(slot))) return "no save in slot " + slot;
        SaveManager.setCurrentSlot(slot);
        World.world.save_manager.startLoadSlot();
        return "loading slot " + slot;
    }

    // for: getting ids for GetObject. can go wrong: the order is the game's, not sorted
    [Description("Lists ids and names of living things. kind: unit, city, kingdom or building.")]
    public static string ListObjects(string kind, int count = 20, int skip = 0)
    {
        if (NoWorld) return "no world ready";
        IEnumerable<NanoObject> list = kind switch
        {
            "unit" => World.world.units.getSimpleList(),
            "city" => World.world.cities.list,
            "kingdom" => World.world.kingdoms.list,
            "building" => World.world.buildings.getSimpleList(),
            _ => null
        };
        if (list == null) return "kind is unit, city, kingdom or building";
        return string.Join("\n", list.Where(o => o.isAlive()).Skip(skip).Take(Math.Min(count, 200)).Select(Describe));
    }

    // for: what one unit / city / building is right now. can go wrong: a dead object may already be reused for a new one
    [Description("Summary of one unit, city, kingdom or building by id. For more fields use ReadPath.")]
    public static string GetObject(string kind, long id)
    {
        if (NoWorld) return "no world ready";
        NanoObject found = Find(kind, id);
        return found == null ? $"no {kind} with id {id}" : Describe(found);
    }

    static NanoObject Find(string kind, long id) => kind switch
    {
        "unit" => World.world.units.get(id),
        "city" => World.world.cities.get(id),
        "kingdom" => World.world.kingdoms.get(id),
        "building" => World.world.buildings.get(id),
        _ => null
    };

    static string Describe(NanoObject thing) => thing switch
    {
        Actor a => $"unit {a.getID()} | {a.getName()} | {a.asset.id} | age {a.getAge()} | health {a.getHealth()} | tile {a.current_tile?.x},{a.current_tile?.y} | kingdom {a.kingdom?.name} | city {a.city?.name} | alive {a.isAlive()}",
        City c => $"city {c.getID()} | {c.name} | people {c.getPopulationPeople()} | buildings {c.countBuildings()} | zones {c.countZones()} | alive {c.isAlive()}",
        Kingdom k => $"kingdom {k.getID()} | {k.name} | people {k.getPopulationPeople()} | alive {k.isAlive()}",
        Building b => $"building {b.getID()} | {b.asset.id} | tile {b.current_tile?.x},{b.current_tile?.y} | kingdom {b.kingdom?.name} | usable {b.isUsable()} | alive {b.isAlive()}",
        _ => thing.ToString()
    };

    // for: looking at any value without writing a tool for it. can go wrong: fields only (a property could change something), big lists show the first 20
    [Description("Reads fields by path, read only. Start: world, unit:ID, city:ID, kingdom:ID, building:ID or type:ClassName (static fields). Then .field, .index or .key. Example: unit:12.data.health")]
    public static string ReadPath(string path)
    {
        string[] parts = path.Split('.');
        string[] root = parts[0].Split(':');
        object value = null;
        Type type = null; // only set for a type: root
        if (root[0] == "type") type = AccessTools.TypeByName(root[1]);
        else if (NoWorld) return "no world ready";
        else value = root[0] == "world" ? World.world : Find(root[0], long.Parse(root[1]));
        if (value == null && type == null) return "nothing at " + parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string part = parts[i];
            if (value is IList list && int.TryParse(part, out int index)) value = list[index];
            else if (value is IDictionary dict) value = dict[Convert.ChangeType(part, dict.GetType().GetGenericArguments()[0])];
            else if (value is ICollection collection && part == "Count") value = collection.Count;
            else
            {
                FieldInfo field = AccessTools.Field(value?.GetType() ?? type, part);
                if (field == null) return $"no field '{part}'";
                value = field.GetValue(field.IsStatic ? null : value);
            }
            if (value == null) return $"'{part}' is null";
        }
        return value == null ? Dump(type, null) : Dump(value.GetType(), value);
    }

    static string Dump(Type type, object value)
    {
        if (value is string || type.IsPrimitive || type.IsEnum || value is decimal) return value.ToString();
        StringBuilder text = new(type.Name + "\n");
        if (value is IEnumerable items)
        {
            if (value is ICollection collection) text.AppendLine("Count " + collection.Count);
            foreach (object item in items.Cast<object>().Take(20)) text.AppendLine(Short(item));
        }
        else
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
                foreach (FieldInfo field in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (value != null || field.IsStatic) text.AppendLine($"{field.FieldType.Name} {field.Name} = {Short(field.GetValue(value))}");
        return text.ToString();
    }
    static string Short(object value)
    {
        string text = value is ICollection c ? $"{value.GetType().Name} Count {c.Count}" : value?.ToString() ?? "null";
        return text.Length > 100 ? text.Substring(0, 100) + "..." : text;
    }

    // for: "is my patch even there, and who else patches this". can go wrong: a wrong name finds nothing
    [Description("Lists the Harmony patches on a method: ClassName and MethodName of the game or a mod.")]
    public static string GetPatches(string className, string methodName)
    {
        Type type = AccessTools.TypeByName(className);
        if (type == null) return "no class " + className;
        StringBuilder text = new();
        foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == methodName))
        {
            text.AppendLine(method.ToString());
            Patches patches = Harmony.GetPatchInfo(method);
            if (patches == null) { text.AppendLine("  not patched"); continue; }
            foreach (var (label, group) in new[] { ("prefix", patches.Prefixes), ("postfix", patches.Postfixes), ("transpiler", patches.Transpilers), ("finalizer", patches.Finalizers) })
                foreach (Patch patch in group)
                    text.AppendLine($"  {label} {patch.PatchMethod.DeclaringType?.FullName}.{patch.PatchMethod.Name} ({patch.owner})");
        }
        return text.Length == 0 ? "no method " + methodName : text.ToString();
    }

    // for: the game's own times. can go wrong: benchmarking itself costs a little and stays on until enable=false. a row that did not run keeps its old time
    [Description("The game's own benchmark rows of a group (game_total, actors, buildings, sim_zones ...), last frame in ms. The first call switches benchmarking on: call again.")]
    public static string GetBenchmarks(string group = "game_total", bool enable = true)
    {
        bool was = Bench.bench_enabled;
        Bench.bench_enabled = enable;
        if (!enable) return "benchmarking off";
        if (!was) return "benchmarking was off, now on. call again";
        var rows = Bench.getGroup(group).dict_data.Values.OrderByDescending(d => d.latest_result).ToList();
        return rows.Count == 0 ? "no rows in group " + group : string.Join("\n", rows.Select(d => $"{d.id} {d.latest_result * 1000:0.000}"));
    }

    // for: the agent seeing the screen. can go wrong: the file is there one frame later, not at once
    [Description("Saves a screenshot as png and returns the path.")]
    public static string Screenshot(string name = "mcp")
    {
        string folder = Path.Combine(Application.persistentDataPath, "mcp_screenshots");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Path.GetFileName(name) + ".png"); // GetFileName: a caller can not write anywhere else
        ScreenCapture.CaptureScreenshot(path);
        return path;
    }
    // for: before / after numbers. can go wrong: vsync or the fps limit hide the gain, a window in the background can be slowed down by the system
    [Description("Gets the current FPS")]
    public string GetFPS()
    {
        return $"FPS: {FPS.fps}";
    }
}
