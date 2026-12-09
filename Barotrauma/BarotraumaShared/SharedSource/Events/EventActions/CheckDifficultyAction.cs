#nullable enable
namespace Barotrauma;

/// <summary>
/// Check whether the difficulty of the current level (or the start/end location of the mission executing the action) is within some specific range.
/// </summary>
class CheckDifficultyAction : BinaryOptionAction
{
    [Serialize(CheckLocationAction.Target.Default, IsPropertySaveable.Yes, description: "Whose difficulty to check. By default, the difficulty of the currently loaded level. MissionStartLocation and MissionEndLocation can only be used in actions executed by a mission, and check the difficulty of the level at the start location or the destination of the mission.")]
    public CheckLocationAction.Target TargetLocation { get; set; }

    [Serialize(0.0f, IsPropertySaveable.Yes, description: "Minimum difficulty for the check to succeed.")]
    public float MinDifficulty { get; set; }

    [Serialize(100.0f, IsPropertySaveable.Yes, description: "Maximum difficulty for the check to succeed.")]
    public float MaxDifficulty { get; set; }

    public CheckDifficultyAction(ScriptedEvent parentEvent, ContentXElement element) : base(parentEvent, element)         
    {
        if (MaxDifficulty <= MinDifficulty)
        {
            DebugConsole.LogError($"Potential error in event {GetEventDebugName()}: maximum difficulty ({MaxDifficulty}) is not larger than minimum difficulty ({MinDifficulty}) in {nameof(CheckDifficultyAction)}.",
                contentPackage: parentEvent.Prefab.ContentPackage);
        }
    }

    protected override bool? DetermineSuccess()
    {
        float? difficulty = TargetLocation switch
        {
            CheckLocationAction.Target.MissionStartLocation => (ParentMission?.Locations[0] ?? Level.Loaded?.StartLocation)?.LevelData?.Difficulty,
            //Destination is the final destination of multi-level missions (the same as Locations[1] on the last leg)
            CheckLocationAction.Target.MissionEndLocation => (ParentMission?.Destination ?? Level.Loaded?.EndLocation)?.LevelData?.Difficulty,
            _ => Level.Loaded?.Difficulty
        };
        if (difficulty == null) { return false; }
        return difficulty >= MinDifficulty && difficulty <= MaxDifficulty;
    }

    public override string ToDebugString()
    {
        return $"{ToolBox.GetDebugSymbol(DetermineFinished())} {nameof(CheckDifficultyAction)} -> (min: {MinDifficulty}, max: {MaxDifficulty}" +
               $" Succeeded: {(succeeded.HasValue ? succeeded.Value.ToString() : "not determined").ColorizeObject()})";
    }
}