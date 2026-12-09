using Barotrauma;

namespace HomeAndHarbor;

/// <summary>
/// Set whether the current location's outpost counts as conquered by the player. See <see cref="PersistentOutpostData.WasConquered"/>.
/// Can be used to clear the conquered state e.g. when the outpost is handed over to some faction.
/// </summary>
class SetOutpostConqueredAction : EventAction
{
    [Serialize(false, IsPropertySaveable.Yes, description: "Should the outpost count as conquered by the player?")]
    public bool Conquered { get; set; }

    private bool isFinished;

    public SetOutpostConqueredAction(ScriptedEvent parentEvent, ContentXElement element) : base(parentEvent, element)
    {
    }

    public override bool IsFinished(ref string goTo)
    {
        return isFinished;
    }

    public override void Reset(bool shouldEndConversations = true)
    {
        isFinished = false;
    }

    public override void Update(float deltaTime)
    {
        if (isFinished) { return; }

        if (GameMain.GameSession?.Campaign is not { } campaign)
        {
            DebugConsole.ThrowError($"Error in event {ParentEvent.Prefab.Identifier}: cannot use {nameof(SetOutpostConqueredAction)} when a campaign is not active.");
            isFinished = true;
            return;
        }
        if (campaign.CurrentLocation is { } location)
        {
            PersistentOutpostData.GetPersistentOutpostData(location).WasConquered = Conquered;
        }

        isFinished = true;
    }

    public override string ToDebugString()
    {
        return $"{ToolBox.GetDebugSymbol(isFinished)} {nameof(SetOutpostConqueredAction)} -> ({Conquered})";
    }
}
