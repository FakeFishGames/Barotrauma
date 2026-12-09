using Barotrauma;
using System.Xml.Linq;

namespace HomeAndHarbor;

public sealed class OutpostSettingsFile : ContentFile
{
    public OutpostSettingsFile(ContentPackage contentPackage, ContentPath path) : base(contentPackage, path) { }

    public override void LoadFile()
    {
        XDocument? doc = XMLExtensions.TryLoadXml(Path);
        if (doc?.Root == null) { return; }
        var mainElement = doc.Root.FromPackage(ContentPackage);
        bool allowOverriding = mainElement.IsOverride();
        if (allowOverriding)
        {
            // An empty <override> has nothing to load
            if (mainElement.FirstElement() is not ContentXElement overriddenElement)
            {
                DebugConsole.ThrowError($"Failed to load outpost settings from {Path} ({ContentPackage.Name}): the override element is empty.");
                return;
            }
            mainElement = overriddenElement;
        }
        var prefab = new OutpostSettings(mainElement, this);
        OutpostSettings.Prefabs.Add(prefab, allowOverriding);
    }

    public override void UnloadFile()
    {
        OutpostSettings.Prefabs.RemoveByFile(this);
    }

    public override void Sort()
    {
        OutpostSettings.Prefabs.Sort();
    }
}
