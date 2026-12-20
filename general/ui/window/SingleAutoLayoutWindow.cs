using NeoModLoader.services;

namespace NeoModLoader.General.UI.Window;

public abstract class SingleAutoLayoutWindow<T> : AutoLayoutWindow<T> where T : AutoLayoutWindow<T>
{
    public static T      Instance { get; private set; }
    public static string WindowId => Instance.WindowID;

    /// <summary>Create the single window with layout and the default icon.</summary>
    public new static T CreateWindow(string pWindowID, string pWindowTitleKey)
    {
        return CreateWindow(pWindowID, pWindowTitleKey, "neomodloader");
    }

    /// <summary>Create the single window with layout and a custom icon.</summary>
    /// <param name="pWindowID">It should be unique, suggest start with your own mod's UUID</param>
    /// <param name="pWindowTitleKey">It should be unique, suggest start with your own mod's UUID</param>
    /// <param name="pWindowIcon">Path to window image after "ui/Icons", e.g. "mod_icon" means "ui/Icons/mod_icon.png"</param>
    public new static T CreateWindow(string pWindowID, string pWindowTitleKey, string pWindowIcon)
    {
        if (Instance != null)
        {
            LogService.LogError("Cannot create more than one instance of this window.");
            return Instance;
        }

        Instance = AutoLayoutWindow<T>.CreateWindow(pWindowID, pWindowTitleKey, pWindowIcon);

        return Instance;
    }
}
