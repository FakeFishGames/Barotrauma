using Barotrauma.Extensions;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
#if DEBUG
using System.IO;
#else
using Barotrauma.IO;
#endif
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Barotrauma
{
    [Flags]
    public enum SubmarineTag
    {
        [Description("Shuttle")]
        Shuttle = 1,
        [Description("Hide in menus")]
        HideInMenus = 2
    }

    public enum SubmarineType 
    { 
        Player, Outpost, OutpostModule, Wreck, BeaconStation, AIControlled, Ruin
    }
    public enum SubmarineClass { Undefined, Scout, Attack, Transport }

    public partial class SubmarineInfo : IDisposable
    {
        public static HashSet<string> SubmarinePathsWithRemoteStorage { get; set; } = [];

        public bool SaveToRemoteStorage
        {
            get
            {
                if (FilePath == null) { return false; }

                return SubmarinePathsWithRemoteStorage.Contains(FilePath.CleanUpPathCrossPlatform(correctFilenameCase: false));
            }
            set
            {
                if (FilePath == null) { return; }

                if (value)
                {
                    SubmarinePathsWithRemoteStorage.Add(FilePath.CleanUpPathCrossPlatform(correctFilenameCase: false));
                }
                else
                {
                    SubmarinePathsWithRemoteStorage.Remove(FilePath.CleanUpPathCrossPlatform(correctFilenameCase: false));
                }
            }
        }

        private static List<SubmarineInfo> savedSubmarines = new List<SubmarineInfo>();
        public static IEnumerable<SubmarineInfo> SavedSubmarines => savedSubmarines;

        private Task hashTask;
        private Md5Hash hash;

        public readonly DateTime LastModifiedTime;

        public SubmarineTag Tags { get; private set; }

        public int RecommendedCrewSizeMin = 1, RecommendedCrewSizeMax = 2;
        
        public enum CrewExperienceLevel
        {
            Unknown,
            CrewExperienceLow,
            CrewExperienceMid,
            CrewExperienceHigh
        }
        public CrewExperienceLevel RecommendedCrewExperience;

        public int Tier
        {
            get;
            set;
        }

        /// <summary>
        /// A random int that gets assigned when saving the sub. Used in mp campaign to verify that sub files match
        /// </summary>
        public int EqualityCheckVal { get; private set; }

        public HashSet<string> RequiredContentPackages = new HashSet<string>();

        public const int MaxNameLength = 30;
        public const int MaxDescriptionLength = 500;

        public string Name
        {
            get;
            set;
        }

        public LocalizedString DisplayName
        {
            get;
            set;
        }

        public LocalizedString Description
        {
            get;
            set;
        }

        public int Price
        {
            get;
            set;
        }

        private ImmutableHashSet<Identifier> soldByFaction = ImmutableHashSet<Identifier>.Empty;
        /// <summary>
        /// Identifiers of the factions whose outposts this submarine can be sold in. If empty, can be sold in outposts belonging to any faction.
        /// </summary>
        public IEnumerable<Identifier> SoldByFaction
        {
            get => soldByFaction;
        }

        /// <summary>
        /// Minimum reputation required for the faction that's selling the sub to buy this submarine.
        /// </summary>
        public int MinReputationToBuy { get; set; }

        public bool InitialSuppliesSpawned
        {
            get;
            set;
        }

        public bool NoItems
        {
            get;
            set;
        }

        /// <summary>
        /// Note: Refreshed for loaded submarines when they are saved, when they are loaded, and on round end. If you need to refresh it, please use Submarine.CheckFuel() method!
        /// </summary>
        public bool LowFuel
        {
            get;
            set;
        }

        public Version GameVersion
        {
            get;
            set;
        }

        public SubmarineType Type { get; set; }

        public bool IsManuallyOutfitted { get; set; }

        public SubmarineClass SubmarineClass;

        public OutpostModuleInfo OutpostModuleInfo { get; set; }
        public BeaconStationInfo BeaconStationInfo { get; set; }
        public WreckInfo WreckInfo { get; set; }
        public AISubmarineInfo AISubmarineInfo { get; set; }

        public ExtraSubmarineInfo GetExtraSubmarineInfo => BeaconStationInfo ?? WreckInfo as ExtraSubmarineInfo;

        public ImmutableHashSet<Identifier> OutpostTags { get; set; } = ImmutableHashSet<Identifier>.Empty;

        public ImmutableHashSet<Identifier> TriggerOutpostMissionEvents { get; set; } = ImmutableHashSet<Identifier>.Empty;

        public bool IsOutpost => Type is SubmarineType.Outpost or SubmarineType.OutpostModule;

        public bool IsOutpostModule => Type == SubmarineType.OutpostModule;

        public bool IsWreck => Type == SubmarineType.Wreck;
        public bool IsBeacon => Type == SubmarineType.BeaconStation;
        public bool IsAIControlled => Type == SubmarineType.AIControlled;
        public bool IsPlayer => Type == SubmarineType.Player;

        public bool IsRuin => Type == SubmarineType.Ruin;

        /// <summary>
        /// Ruin modules are of type SubmarineType.OutpostModule, until the ruin generator (or the test game mode) sets them as ruins.
        /// This is a helper workaround check intended to be used only in the context of the sub editor and the test game mode, where ruins aren't generated.
        /// </summary>
        public bool ShouldBeRuin => 
            Type is SubmarineType.Ruin or SubmarineType.OutpostModule &&
            OutpostModuleInfo.ModuleFlags.Any(f => f.StartsWith("ruin"));

        public bool IsCampaignCompatible => IsPlayer && !HasTag(SubmarineTag.Shuttle) && !HasTag(SubmarineTag.HideInMenus) && SubmarineClass != SubmarineClass.Undefined;
        public bool IsCampaignCompatibleIgnoreClass => IsPlayer && !HasTag(SubmarineTag.Shuttle) && !HasTag(SubmarineTag.HideInMenus);

        public bool AllowPreviewImage => Type == SubmarineType.Player;

        public Md5Hash MD5Hash
        {
            get
            {
                if (hash == null)
                {
                    if (hashTask == null)
                    {
                        XDocument doc = OpenFile(FilePath);
                        StartHashDocTask(doc);
                    }
                    hashTask.Wait();
                    hashTask = null;
                }

                return hash;
            }
        }

        public bool CalculatingHash
        {
            get { return hashTask != null && !hashTask.IsCompleted; }
        }

        public Vector2 Dimensions
        {
            get;
            private set;
        }

        public int CargoCapacity
        {
            get;
            private set;
        }

        public string FilePath
        {
            get;
            set;
        }

        public bool IsFromRemoteStorage;

        /// <summary>
        /// When enabled, the <see cref="SubmarineElement">XML element is not loaded</see> until it is accessed.
        /// </summary>
        public readonly bool LazyLoad;

        private XElement submarineElement;

        public XElement SubmarineElement
        {
            get
            {
                if (LazyLoad && submarineElement == null)
                {
                    Reload();
                }
                return submarineElement;
            }
            private set
            {
                submarineElement = value;
            }
        }

        public override string ToString()
        {
            return "Barotrauma.SubmarineInfo (" + Name + ")";
        }

        public bool IsFileCorrupted
        {
            get;
            private set;
        }

        private bool? requiredContentPackagesInstalled;
        public bool RequiredContentPackagesInstalled
        {
            get
            {
                if (requiredContentPackagesInstalled.HasValue) { return requiredContentPackagesInstalled.Value; }
                return RequiredContentPackages.All(reqName => ContentPackageManager.EnabledPackages.All.Any(contentPackage => contentPackage.NameMatches(reqName)));
            }
            set
            {
                requiredContentPackagesInstalled = value;
            }
        }

        private bool? subsLeftBehind;
        public bool SubsLeftBehind
        {
            get
            {
                if (subsLeftBehind.HasValue) { return subsLeftBehind.Value; }
                CheckSubsLeftBehind(SubmarineElement);
                return subsLeftBehind.Value;
            }
        }
        
        public readonly List<ushort> LeftBehindDockingPortIDs = new List<ushort>();
        public readonly List<ushort> BlockedDockingPortIDs = new List<ushort>();

        public bool LeftBehindSubDockingPortOccupied
        {
            get; private set;
        }

        public OutpostGenerationParams OutpostGenerationParams { get; set; }

        /// <summary>
        /// Set when the outpost couldn't be generated from modules and a pre-built outpost was used as a fallback instead.
        /// Not saved: determined each time the outpost is generated.
        /// </summary>
        public bool IsFallbackOutpost { get; set; }

        /// <summary>
        /// NPCs present in the current outpost, grouped by their identifier or tag.
        /// </summary>
        public readonly Dictionary<Identifier, List<Character>> OutpostNPCs = new Dictionary<Identifier, List<Character>>();

        /// <summary>
        /// Names of layers that get automatically hidden when loading the sub
        /// </summary>
        public HashSet<Identifier> LayersHiddenByDefault { get; private set; } = new HashSet<Identifier>();

        //constructors & generation ----------------------------------------------------
        public SubmarineInfo()
        {
            FilePath = null;
            DisplayName = TextManager.Get("UnspecifiedSubFileName");
            Name = DisplayName.Value;
            IsFileCorrupted = false;
            RequiredContentPackages = new HashSet<string>();
        }

        /// <summary>
        /// Creates a new SubmarineInfo from a file.
        /// </summary>
        /// <param name="lazyLoad">When enabled, the <see cref="SubmarineElement">XML element is not loaded</see> until it is accessed.</param>
        public SubmarineInfo(string filePath, string hash = "", XElement element = null, bool tryLoad = true, bool lazyLoad = false)
        {
            FilePath = filePath;
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                LastModifiedTime = File.GetLastWriteTime(filePath);
            }
            try
            {
                DisplayName = Path.GetFileNameWithoutExtension(filePath);
                Name = DisplayName.Value;
            }
            catch (Exception e)
            {
                DebugConsole.ThrowError("Error loading submarine " + filePath + "!", e);
            }

            if (!string.IsNullOrWhiteSpace(hash))
            {
                this.hash = Md5Hash.StringAsHash(hash);
            }

            IsFileCorrupted = false;

            RequiredContentPackages = new HashSet<string>();

            if (element == null && tryLoad)
            {
                Reload();
            }
            else
            {
                SubmarineElement = element;
            }            

            Name = SubmarineElement.GetAttributeString("name", null) ?? Name;

            Init();

            if (lazyLoad)
            {
                LazyLoad = true;
                SubmarineElement = null;
            }
        }

        public SubmarineInfo(Submarine sub) : this(sub.Info)
        {
            GameVersion = GameMain.Version;
            SubmarineElement = new XElement("Submarine");
            sub.SaveToXElement(SubmarineElement);
            Init();
        }

        public SubmarineInfo(SubmarineInfo original)
        {
            Name = original.Name;
            DisplayName = original.DisplayName;
            Description = original.Description;
            Price = original.Price;
            InitialSuppliesSpawned = original.InitialSuppliesSpawned;
            MinReputationToBuy = original.MinReputationToBuy;
            soldByFaction = original.soldByFaction;
            NoItems = original.NoItems;
            LowFuel = original.LowFuel;
            GameVersion = original.GameVersion;
            Type = original.Type;
            SubmarineClass = original.SubmarineClass;
            hash = !string.IsNullOrEmpty(original.FilePath) && File.Exists(original.FilePath) ? original.MD5Hash : null;
            Dimensions = original.Dimensions;
            CargoCapacity = original.CargoCapacity;
            FilePath = original.FilePath;
            RequiredContentPackages = new HashSet<string>(original.RequiredContentPackages);
            IsFileCorrupted = original.IsFileCorrupted;
            SubmarineElement = original.SubmarineElement;
            EqualityCheckVal = original.EqualityCheckVal;
            RecommendedCrewExperience = original.RecommendedCrewExperience;
            RecommendedCrewSizeMin = original.RecommendedCrewSizeMin;
            RecommendedCrewSizeMax = original.RecommendedCrewSizeMax;
            Tier = original.Tier;
            IsManuallyOutfitted = original.IsManuallyOutfitted;
            Tags = original.Tags;
            OutpostGenerationParams = original.OutpostGenerationParams;
            IsFallbackOutpost = original.IsFallbackOutpost;
            LayersHiddenByDefault = original.LayersHiddenByDefault;
            OutpostTags = original.OutpostTags;
            TriggerOutpostMissionEvents = original.TriggerOutpostMissionEvents;
            if (original.OutpostModuleInfo != null)
            {
                OutpostModuleInfo = new OutpostModuleInfo(original.OutpostModuleInfo);
            }
            else if (original.BeaconStationInfo != null)
            {
                BeaconStationInfo = new BeaconStationInfo(original.BeaconStationInfo);
            }
            else if (original.AISubmarineInfo != null)
            {
                AISubmarineInfo = new AISubmarineInfo(original.AISubmarineInfo);
            }
            else if (original.WreckInfo != null)
            {
                WreckInfo = new WreckInfo(original.WreckInfo);
            }
#if CLIENT
            PreviewImage = original.PreviewImage != null ? new Sprite(original.PreviewImage) : null;
#endif
        }

        public void Reload()
        {
            XDocument doc = null;
            int maxLoadRetries = 4;
            for (int i = 0; i <= maxLoadRetries; i++)
            {
                doc = OpenFile(FilePath, out Exception e);
                if (e != null && !(e is System.IO.IOException)) { break; }
                if (doc != null || i == maxLoadRetries || !File.Exists(FilePath)) { break; }
                DebugConsole.NewMessage("Opening submarine file \"" + FilePath + "\" failed, retrying in 250 ms...");
                Thread.Sleep(250);
            }
            if (doc?.Root == null)
            {
                IsFileCorrupted = true;
                return;
            }
            if (hash == null)
            {
                StartHashDocTask(doc);
            }
            SubmarineElement = doc.Root;
        }

        private void Init()
        {
            DisplayName = TextManager.Get("Submarine.Name." + Name).Fallback(Name);

            Description = TextManager.Get("Submarine.Description." + Name).Fallback(SubmarineElement.GetAttributeString("description", ""));

            EqualityCheckVal = SubmarineElement.GetAttributeInt("checkval", 0);

            Price = SubmarineElement.GetAttributeInt("price", 1000);
            soldByFaction = submarineElement.GetAttributeIdentifierImmutableHashSet(nameof(soldByFaction), []);
            MinReputationToBuy = SubmarineElement.GetAttributeInt(nameof(MinReputationToBuy), 0);

            InitialSuppliesSpawned = SubmarineElement.GetAttributeBool("initialsuppliesspawned", false);
            NoItems = SubmarineElement.GetAttributeBool("noitems", false);
            LowFuel = SubmarineElement.GetAttributeBool("lowfuel", false);
            IsManuallyOutfitted = SubmarineElement.GetAttributeBool("ismanuallyoutfitted", false);

            GameVersion = new Version(SubmarineElement.GetAttributeString("gameversion", "0.0.0.0"));
            if (Enum.TryParse(SubmarineElement.GetAttributeString("tags", ""), out SubmarineTag tags))
            {
                Tags = tags;
            }
            Dimensions = SubmarineElement.GetAttributeVector2("dimensions", Vector2.Zero);
            CargoCapacity = SubmarineElement.GetAttributeInt("cargocapacity", -1);
            RecommendedCrewSizeMin = SubmarineElement.GetAttributeInt("recommendedcrewsizemin", 0);
            RecommendedCrewSizeMax = SubmarineElement.GetAttributeInt("recommendedcrewsizemax", 0);
            var recommendedCrewExperience = SubmarineElement.GetAttributeIdentifier("recommendedcrewexperience", CrewExperienceLevel.Unknown.ToIdentifier());

            foreach (Identifier hiddenLayer in SubmarineElement.GetAttributeIdentifierArray("layerhiddenbydefault", Array.Empty<Identifier>()))
            {
                LayersHiddenByDefault.Add(hiddenLayer);
            }

            // Backwards compatibility
            if (recommendedCrewExperience == "Beginner")
            {
                RecommendedCrewExperience = CrewExperienceLevel.CrewExperienceLow;
            }
            else if (recommendedCrewExperience == "Intermediate")
            {
                RecommendedCrewExperience = CrewExperienceLevel.CrewExperienceMid;
            }
            else if (recommendedCrewExperience == "Experienced")
            {
                RecommendedCrewExperience = CrewExperienceLevel.CrewExperienceHigh;
            }
            else
            {
                Enum.TryParse(recommendedCrewExperience.Value, ignoreCase: true, out RecommendedCrewExperience);
            }
            Tier = SubmarineElement.GetAttributeInt("tier", GetDefaultTier(Price));

            OutpostTags = SubmarineElement.GetAttributeIdentifierImmutableHashSet(nameof(OutpostTags), ImmutableHashSet<Identifier>.Empty);

            TriggerOutpostMissionEvents = SubmarineElement.GetAttributeIdentifierImmutableHashSet(nameof(TriggerOutpostMissionEvents), ImmutableHashSet<Identifier>.Empty);
            //backwards compatibility: previously the outpost deathmatch mission always triggered an event with the tag "deathmatchweapondrop"
            //now that's configured in the outpost itself, so let's make older outposts trigger it automatically
            if (GameVersion < new Version(1, 8, 0, 0) && OutpostTags.Contains("PvPOutpost"))
            {
                TriggerOutpostMissionEvents = TriggerOutpostMissionEvents.Add("deathmatchweapondrop".ToIdentifier());
            }

            if (SubmarineElement?.Attribute("type") != null)
            {
                string typeName = SubmarineElement.GetAttributeString("type", "");
                if (typeName.Equals("EnemySubmarine", StringComparison.OrdinalIgnoreCase))
                {
                    //backwards compatibility
                    Type = SubmarineType.AIControlled;
                }
                else if (Enum.TryParse(typeName, out SubmarineType type))
                {
                    Type = type;
                }
                switch (Type)
                {
                    case SubmarineType.OutpostModule:
                        OutpostModuleInfo = new OutpostModuleInfo(this, SubmarineElement);
                        break;
                    case SubmarineType.BeaconStation:
                        BeaconStationInfo = new BeaconStationInfo(this, SubmarineElement);
                        break;
                    case SubmarineType.AIControlled:
                        AISubmarineInfo = new AISubmarineInfo(this, SubmarineElement);
                        break;
                    case SubmarineType.Wreck:
                        WreckInfo = new WreckInfo(this, SubmarineElement);
                        break;
                }
            }

            if (Type == SubmarineType.Player)
            {
                if (SubmarineElement?.Attribute("class") != null)
                {
                    string classStr = SubmarineElement.GetAttributeString("class", "Undefined");
                    if (classStr == "DeepDiver")
                    {
                        //backwards compatibility
                        SubmarineClass = SubmarineClass.Scout;
                    }
                    else if (Enum.TryParse(classStr, out SubmarineClass submarineClass))
                    {
                        SubmarineClass = submarineClass;
                    }
                }
            }
            else
            {
                SubmarineClass = SubmarineClass.Undefined;
            }

            RequiredContentPackages.Clear();
            string[] contentPackageNames = SubmarineElement.GetAttributeStringArray("requiredcontentpackages", Array.Empty<string>());
            foreach (string contentPackageName in contentPackageNames)
            {
                RequiredContentPackages.Add(contentPackageName);
            }

            InitProjectSpecific();
        }

        partial void InitProjectSpecific();

        public void Dispose()
        {
#if CLIENT
            PreviewImage?.Remove();
            PreviewImage = null;
#endif
            if (savedSubmarines.Contains(this)) { savedSubmarines.Remove(this); }
        }

        public void UnloadSubmarineElement()
        {
            SubmarineElement = null;
        }

        public bool IsVanillaSubmarine()
        {
            if (FilePath == null) { return false; }
            var vanilla = GameMain.VanillaContent;
            if (vanilla != null)
            {
                var vanillaSubs = vanilla.GetFiles<BaseSubFile>();
                string pathToCompare = FilePath.CleanUpPath();
                if (vanillaSubs.Any(sub => sub.Path == pathToCompare))
                {
                    return true;
                }
            }
            return false;
        }

        public void StartHashDocTask(XDocument doc)
        {
            if (hash != null) { return; }
            if (hashTask != null) { return; }

            hashTask = new Task(() =>
            {
                hash = Md5Hash.CalculateForString(doc.ToString(), Md5Hash.StringHashOptions.IgnoreWhitespace);
            });
            hashTask.Start();
        }

        public void SetSoldByFaction(IEnumerable<Identifier> factionIdentifiers)
        {
            soldByFaction = factionIdentifiers.ToImmutableHashSet();
        }

        public bool SufficientReputationToBuyFrom(Location location)
        {
            if (MinReputationToBuy <= 0) { return true; }
            float locationFactionRep = location.Faction?.Reputation.Value ?? 0;
            return locationFactionRep >= MinReputationToBuy;
        }

        public bool HasTag(SubmarineTag tag)
        {
            return Tags.HasFlag(tag);
        }

        public void AddTag(SubmarineTag tag)
        {
            if (Tags.HasFlag(tag)) return;

            Tags |= tag;
        }

        public void RemoveTag(SubmarineTag tag)
        {
            if (!Tags.HasFlag(tag)) return;

            Tags &= ~tag;
        }

        public void CheckSubsLeftBehind(XElement element = null)
        {
            if (element == null) { element = SubmarineElement; }

            subsLeftBehind = false;
            LeftBehindSubDockingPortOccupied = false;
            LeftBehindDockingPortIDs.Clear();
            BlockedDockingPortIDs.Clear();
            foreach (var subElement in element.Elements())
            {
                if (!subElement.Name.ToString().Equals("linkedsubmarine", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (subElement.Attribute("location") == null) { continue; }

                subsLeftBehind = true;
                ushort targetDockingPortID = (ushort)subElement.GetAttributeInt("originallinkedto", 0);
                LeftBehindDockingPortIDs.Add(targetDockingPortID);
                XElement targetPortElement = targetDockingPortID == 0 ? null :
                    element.Elements().FirstOrDefault(e => e.GetAttributeInt("ID", 0) == targetDockingPortID);
                if (targetPortElement != null && targetPortElement.GetAttributeIntArray("linked", Array.Empty<int>()).Length > 0)
                {
                    BlockedDockingPortIDs.Add(targetDockingPortID);
                    LeftBehindSubDockingPortOccupied = true;
                }
            }
        }

        /// <summary>
        /// Calculated from <see cref="SubmarineElement"/>. Can be used when the sub hasn't been loaded and we can't access <see cref="Submarine.RealWorldCrushDepth"/>.
        /// </summary>
        public bool IsCrushDepthDefinedInStructures(out float realWorldCrushDepth)
        {
            if (SubmarineElement == null)
            {
                realWorldCrushDepth = Level.DefaultRealWorldCrushDepth;
                return false;
            }
            bool structureCrushDepthsDefined = false;
            realWorldCrushDepth = float.PositiveInfinity;
            foreach (var structureElement in SubmarineElement.GetChildElements("structure"))
            {
                string name = structureElement.Attribute("name")?.Value ?? "";
                Identifier identifier = structureElement.GetAttributeIdentifier("identifier", "");
                var structurePrefab = Structure.FindPrefab(name, identifier);
                if (structurePrefab == null || !structurePrefab.Body) { continue; }
                if (!structureCrushDepthsDefined && structureElement.Attribute("crushdepth") != null)
                {
                    structureCrushDepthsDefined = true;
                }
                float structureCrushDepth = structureElement.GetAttributeFloat("crushdepth", float.PositiveInfinity);
                realWorldCrushDepth = Math.Min(structureCrushDepth, realWorldCrushDepth);
            }
            if (!structureCrushDepthsDefined)
            {
                realWorldCrushDepth = Level.DefaultRealWorldCrushDepth;
            }
            return structureCrushDepthsDefined;
        }

        private void InvalidateEventTargetCache()
        {
            if (GameMain.GameSession?.EventManager != null)
            {
                GameMain.GameSession.EventManager.ActiveEvents
                    .OfType<ScriptedEvent>()
                    .ForEach(static scriptedEvent => scriptedEvent.InvalidateTargetCache());
            }
        }

        /// <summary>
        /// Adds the NPC to the <see cref="OutpostNPCs"/> dictionary, using the NPC's prefab identifiers and tags and the "outpostnpc" tag as keys.
        /// </summary>
        public void AddOutpostNPC(Character npc)
        {
            AddOutpostNPCIdentifierOrTag(npc, "outpostnpc".ToIdentifier());
            if (npc.HumanPrefab != null)
            {
                AddOutpostNPCIdentifierOrTag(npc, npc.HumanPrefab.Identifier);
                foreach (Identifier tag in npc.HumanPrefab.GetTags())
                {
                    AddOutpostNPCIdentifierOrTag(npc, tag);
                }
            }

            OnNPCsChanged();
        }

        public void AddOutpostNPCIdentifierOrTag(Character npc, Identifier idOrTag)
        {
            List<Character> npcList = null;
            if (!OutpostNPCs.TryGetValue(idOrTag, out npcList))
            {
                npcList = new List<Character>();
                OutpostNPCs.Add(idOrTag, npcList);
            }
            if (!npcList.Contains(npc))
            {
                npcList.Add(npc);
            }

            OnNPCsChanged();
        }

        public IEnumerable<Character> GetOutpostNPCs()
        {
            return OutpostNPCs.Values.SelectMany(list => list).Distinct();
        }

        public void ClearOutpostNPCIdentifierOrTag(Identifier idOrTag)
        {
            if (OutpostNPCs.TryGetValue(idOrTag, out List<Character> npcList))
            {
                OutpostNPCs[idOrTag].Clear();
            }

            OnNPCsChanged();
        }

        public void RemoveOutpostNPCIdentifierOrTag(Character npc, Identifier idOrTag)
        {
            if (OutpostNPCs.TryGetValue(idOrTag, out List<Character> npcList))
            {
                OutpostNPCs[idOrTag].Remove(npc);
            }
            OnNPCsChanged();
        }

        public void OnNPCsChanged()
        {
            InvalidateEventTargetCache();

            if (Level.Loaded?.StartLocation is { } location &&
                Level.Loaded?.StartOutpost is { } outpost)
            {
                foreach (var hook in PluginData.GetHooks<PluginCampaignOnOutpostNPCsChangedDelegate>())
                {
                    hook(GameMain.GameSession?.Campaign, location, outpost);
                }
            }
        }

        //saving/loading ----------------------------------------------------
        public void SaveAs(string filePath, System.IO.MemoryStream previewImage = null)
        {
            var newElement = new XElement(
                SubmarineElement.Name, 
                SubmarineElement.Attributes()
                    .Where(a => 
                        !string.Equals(a.Name.LocalName, "previewimage", StringComparison.InvariantCultureIgnoreCase) &&
                        !string.Equals(a.Name.LocalName, "name", StringComparison.InvariantCultureIgnoreCase)), 
                SubmarineElement.Elements());

            switch (Type)
            {
                case SubmarineType.OutpostModule:
                    OutpostModuleInfo.Save(newElement);
                    OutpostModuleInfo = new OutpostModuleInfo(this, newElement);
                    break;
                case SubmarineType.BeaconStation:
                    BeaconStationInfo.Save(newElement);
                    BeaconStationInfo = new BeaconStationInfo(this, newElement);
                    break;
                case SubmarineType.AIControlled:
                    AISubmarineInfo.Save(newElement);
                    AISubmarineInfo = new AISubmarineInfo(this, newElement);
                    break;
                case SubmarineType.Wreck:
                    WreckInfo.Save(newElement);
                    WreckInfo = new WreckInfo(this, newElement);
                    break;
            }
            XDocument doc = new XDocument(newElement);

            doc.Root.Add(new XAttribute("name", Name));
            if (previewImage != null && AllowPreviewImage)
            {
                doc.Root.Add(new XAttribute("previewimage", Convert.ToBase64String(previewImage.ToArray())));
            }

            doc.StripInvalidCharacters();

            SaveUtil.CompressStringToFile(filePath, doc.ToString());
        }

        public static void AddToSavedSubs(SubmarineInfo subInfo)
        {
            savedSubmarines.Add(subInfo);
        }

        public static void RemoveSavedSub(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            for (int i = savedSubmarines.Count - 1; i >= 0; i--)
            {
                if (Path.GetFullPath(savedSubmarines[i].FilePath) == fullPath)
                {
                    savedSubmarines[i].Dispose();
                }
            }
        }

        public static void RefreshSavedSub(string filePath)
        {
            RemoveSavedSub(filePath);
            if (File.Exists(filePath))
            {
                var subInfo = new SubmarineInfo(filePath, lazyLoad: true);
                if (!subInfo.IsFileCorrupted)
                {
                    savedSubmarines.Add(subInfo);
                }
                savedSubmarines = savedSubmarines.OrderBy(s => s.FilePath ?? "").ToList();
            }
        }

        public static void RefreshSavedSubs()
        {
            var contentPackageSubs = ContentPackageManager.EnabledPackages.All.SelectMany(c => c.GetFiles<BaseSubFile>());

            for (int i = savedSubmarines.Count - 1; i >= 0; i--)
            {
                if (File.Exists(savedSubmarines[i].FilePath))
                {
                    bool isDownloadedSub = Path.GetFullPath(Path.GetDirectoryName(savedSubmarines[i].FilePath)) == Path.GetFullPath(SaveUtil.SubmarineDownloadFolder);
                    bool isInContentPackage = contentPackageSubs.Any(f => f.Path == savedSubmarines[i].FilePath);
                    if (isDownloadedSub) { continue; }
                    if (savedSubmarines[i].LastModifiedTime == File.GetLastWriteTime(savedSubmarines[i].FilePath) && isInContentPackage) { continue; }
                }
                savedSubmarines[i].Dispose();
            }

            List<string> filePaths = new List<string>();
            foreach (BaseSubFile subFile in contentPackageSubs)
            {
                if (!File.Exists(subFile.Path.Value)) { continue; }
                if (!filePaths.Any(fp => fp == subFile.Path))
                {
                    filePaths.Add(subFile.Path.Value);
                }
            }

            filePaths.RemoveAll(p => savedSubmarines.Any(sub => sub.FilePath == p));

            foreach (string path in filePaths)
            {
                var subInfo = new SubmarineInfo(path);
                if (!subInfo.IsFileCorrupted)
                {
                    savedSubmarines.Add(subInfo);
                }
            }
        }

        public static XDocument OpenFile(string file)
        {
            return OpenFile(file, out _);
        }

        public static XDocument OpenFile(string file, out Exception exception)
        {
            XDocument doc = null;
            string extension = "";
            exception = null;

            try
            {
                extension = System.IO.Path.GetExtension(file);
            }
            catch
            {
                //no file extension specified: try using the default one
                file += ".sub";
            }

            if (string.IsNullOrWhiteSpace(extension))
            {
                extension = ".sub";
                file += ".sub";
            }

            if (extension == ".sub")
            {
                System.IO.Stream stream;
                try
                {
                    stream = SaveUtil.DecompressFileToStream(file);
                }
                catch (System.IO.FileNotFoundException e)
                {
                    exception = e;
                    DebugConsole.ThrowError("Loading submarine \"" + file + "\" failed! (File not found) " + Environment.StackTrace.CleanupStackTrace(), e);
                    return null;
                }
                catch (Exception e)
                {
                    exception = e;
                    DebugConsole.ThrowError("Loading submarine \"" + file + "\" failed!", e);
                    return null;
                }

                try
                {
                    stream.Position = 0;
                    using (var reader = XMLExtensions.CreateReader(stream))
                    {
                        doc = XDocument.Load(reader);
                    }
                    stream.Close();
                    stream.Dispose();
                }

                catch (Exception e)
                {
                    exception = e;
                    DebugConsole.ThrowError("Loading submarine \"" + file + "\" failed! (" + e.Message + ")");
                    return null;
                }
            }
            else if (extension == ".xml")
            {
                try
                {
                    ToolBox.IsProperFilenameCase(file);
                    using var stream = File.Open(file, System.IO.FileMode.Open, System.IO.FileAccess.Read);
                    using var reader = XMLExtensions.CreateReader(stream);
                    doc = XDocument.Load(reader);
                }
                catch (Exception e)
                {
                    exception = e;
                    DebugConsole.ThrowError("Loading submarine \"" + file + "\" failed! (" + e.Message + ")");
                    return null;
                }
            }
            else
            {
                DebugConsole.ThrowError("Couldn't load submarine \"" + file + "! (Unrecognized file extension)");
                return null;
            }

            return doc;
        }

        public int GetPrice(Location location = null, ImmutableHashSet<Character> characterList = null)
        {
            if (location is null)
            {
                if (GameMain.GameSession?.Campaign?.Map?.CurrentLocation is { } currentLocation)
                {
                    location = currentLocation;
                }
                else
                {

                    return Price;
                }
            }

            characterList ??= GameSession.GetSessionCrewCharacters(CharacterType.Both);

            float price = Price;

            // Adjust by campaign difficulty settings
            if (GameMain.GameSession?.Campaign is CampaignMode campaign)
            {
                price *= campaign.Settings.ShipyardPriceMultiplier;
            }

            price *= location.Type.ShipyardPriceMultiplier;

            if (characterList.Any())
            {
                if (location.Faction is { } faction && Faction.GetPlayerAffiliationStatus(faction) is FactionAffiliation.Positive)
                {
                    price *= 1f - characterList.Max(static c => c.GetStatValue(StatTypes.ShipyardBuyMultiplierAffiliated));
                }
                price *= 1f - characterList.Max(static c => c.GetStatValue(StatTypes.ShipyardBuyMultiplier));
            }

            return (int)price;
        }

        public static int GetDefaultTier(int price) => price > 20000 ? HighestTier : price > 10000 ? 2 : 1;

        public const int HighestTier = 3;

#nullable enable
        public ContentPackage? FindPackage() => ContentPackageManager.AllPackages.FirstOrDefault(p => p.Files.Any(f => f.Path == FilePath));
    }
}
