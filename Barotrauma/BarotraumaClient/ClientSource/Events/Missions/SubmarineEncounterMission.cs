using Barotrauma.Networking;

namespace Barotrauma
{
    public partial class SubmarineEncounterMission : Mission
    {
        public override bool DisplayAsCompleted => State > 1;
        public override bool DisplayAsFailed => false;

        public override void ClientReadInitial(IReadMessage msg)
        {
            base.ClientReadInitial(msg);
            // duplicate code from escortmission, should possibly be combined, though additional loot items might be added so maybe not
            byte characterCount = msg.ReadByte();

            for (int i = 0; i < characterCount; i++)
            {
                characters.Add(Character.ReadSpawnData(msg));
                ushort itemCount = msg.ReadUInt16();
                for (int j = 0; j < itemCount; j++)
                {
                    Item.ReadSpawnData(msg);
                }
            }
            if (characters.Contains(null))
            {
                throw new System.Exception($"Error in {nameof(SubmarineEncounterMission)}.{nameof(ClientReadInitial)}: character list contains null (mission: " + Prefab.Identifier + ")");
            }

            if (characters.Count != characterCount)
            {
                throw new System.Exception($"Error in {nameof(SubmarineEncounterMission)}.{nameof(ClientReadInitial)}: character count does not match the server count (" + characterCount + " != " + characters.Count + "mission: " + Prefab.Identifier + ")");
            }

            //not synced, determined by the mission config (keeps client-side hostility checks consistent with the server)
            foreach (Character character in characters)
            {
                ApplyFactionHostilitySetting(character);
            }
        }
    }
}
