using NeoModLoader.api;
using NeoModLoader.constants;
using NeoModLoader.General;
using NeoModLoader.utils;

namespace NeoModLoader.services;

/// <summary>
/// Coordinates mod hot-reload workflows.
/// </summary>
public static class ModReloadService
{
    private static int reloadInProgress;
    /// <summary>
    /// Checks whether a loaded mod supports hot-reload.
    /// </summary>
    public static bool CanReload(ModDeclare pModDeclare)
    {
        return WorldBoxMod.TryGetLoadedMod(pModDeclare, out var mod) && mod is IReloadable;
    }

    /// <summary>
    /// Recompiles and patches a reloadable mod.
    /// </summary>
    public static bool HotfixMethods(IReloadable pMod, ModDeclare pModDeclare) =>
        TryReload(pMod, pModDeclare, null);

    /// <summary>
    /// Recompiles, patches and invokes the reload callback of a mod.
    /// </summary>
    public static bool ReloadMod(ModDeclare pModDeclare)
    {
        return WorldBoxMod.TryGetLoadedMod(pModDeclare, out var mod) &&
               mod is IReloadable reloadable &&
               ReloadMod(reloadable, pModDeclare);
    }

    /// <summary>
    /// Recompiles, patches and invokes the reload callback of a mod.
    /// </summary>
    public static bool ReloadMod(IReloadable pMod, ModDeclare pModDeclare) =>
        TryReload(pMod, pModDeclare, () =>
        {
            if (pMod is IMod mod)
            {
                if (!ReloadResources(mod)) return false;
                ReloadLocales(mod);
            }
            return ModReloadUtils.Reload();
        });

    private static bool TryReload(IReloadable mod, ModDeclare declaration, Func<bool> finish)
    {
        if (Interlocked.CompareExchange(ref reloadInProgress, 1, 0) != 0)
        {
            LogService.LogWarning("A mod reload is already in progress.");
            return false;
        }

        try
        {
            return ModReloadUtils.Prepare(mod, declaration) && ModReloadUtils.CompileNew()
                && ModReloadUtils.PatchHotfixMethodsNT(finish);
        }
        catch (Exception error)
        {
            LogService.LogError($"Failed to reload {declaration.UID}: {error}");
            return false;
        }
        finally
        {
            try { ModReloadUtils.Finish(); }
            finally { Interlocked.Exchange(ref reloadInProgress, 0); }
        }
    }

    /// <summary>
    /// Rebuilds mod resources from disk.
    /// </summary>
    public static bool ReloadResources(IMod pMod)
    {
        AssetLinker linker = new();
        ResourcesPatch.LoadResourceFromFolder(Path.Combine(pMod.GetDeclaration().FolderPath,
            Paths.ModResourceFolderName), linker);
        ResourcesPatch.LoadResourceFromFolder(Path.Combine(pMod.GetDeclaration().FolderPath,
            Paths.NCMSAdditionModResourceFolderName), linker);
    
        linker.AddAssets();
        return true;
    }

    /// <summary>
    /// Reloads locale files from disk and applies them.
    /// </summary>
    public static void ReloadLocales(IMod pMod)
    {
        ModCompileLoadService.LoadLocales(pMod, pMod.GetDeclaration(), true, true);
    }
}
