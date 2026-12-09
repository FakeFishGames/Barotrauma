using Barotrauma;

namespace HomeAndHarbor;

/// <summary>
/// Check whether the current location's outpost has been conquered by the players (= population reduced low enough to trigger the "outpostconquered" event),
/// and hasn't been claimed or handed to another faction since. See <see cref="PersistentOutpostData.WasConquered"/>.
/// </summary>
class CheckOutpostConqueredAction : BinaryOptionAction
{
    public CheckOutpostConqueredAction(ScriptedEvent parentEvent, ContentXElement element) : base(parentEvent, element)
    {
    }

    protected override bool? DetermineSuccess()
    {
        if (GameMain.GameSession?.Campaign is not { } campaign)
        {
            DebugConsole.ThrowError($"Error in event {ParentEvent.Prefab.Identifier}: cannot use {nameof(CheckOutpostConqueredAction)} when a campaign is not active.");
            return false;
        }
        if (campaign.CurrentLocation is not { } location) { return false; }
        return PersistentOutpostData.GetPersistentOutpostData(location).WasConquered;
    }

    public override string ToDebugString()
    {
        return
            $"{ToolBox.GetDebugSymbol(succeeded.HasValue)} {nameof(CheckOutpostConqueredAction)} -> " +
            $"(Succeeded: {(succeeded.HasValue ? succeeded.Value.ToString() : "not determined").ColorizeObject()})";
    }
}
