using NeoModLoader.ui.prefabs;

namespace NeoModLoader.api;
/// <summary>
/// mods which can customize their own info window
/// </summary>
public interface ICustomizable
{
    /// <summary>
    /// called when the mod info window is opened. 
    /// </summary>
    /// <param name="Bar">the mod's custom bar. add your own buttons, etc. to it.</param>
    public void OnInfoOpen(ModHubToolbar Bar);
}