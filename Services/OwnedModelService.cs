namespace Dispeller.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using Dalamud.Plugin.Services;
    using Lumina.Excel;
    using Lumina.Excel.Sheets;
    using CsInventoryManager = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager;
    using CsInventoryType = FFXIVClientStructs.FFXIV.Client.Game.InventoryType;
    using CsUiState = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState;

    [Flags]
    public enum OwnerSource
    {
        None = 0,
        Dresser = 1,
        Inventory = 2,
        Armoire = 4,
    }

    public enum OwnedModelStatus
    {
        /// <summary>The hovered item has no equippable model, so there is nothing to report.</summary>
        NotApplicable,

        /// <summary>Nothing stored matches, but the dresser has not been read yet so "new" would be a guess.</summary>
        DresserNotScanned,

        /// <summary>No item in the dresser or armoire shares this model.</summary>
        New,

        /// <summary>The dresser or armoire already holds this model (possibly the hovered item itself).</summary>
        Stored,
    }

    /// <summary>
    /// "Stored" means the dresser or armoire, which is what matters when deciding whether to put an item
    /// there. Items that are only in inventory/armoury/equipped are reported separately as "carried".
    /// </summary>
    /// <param name="SelfStored">Where the hovered item itself is stored (dresser/armoire), if anywhere.</param>
    /// <param name="StoredOthers">Other items with the same model that are stored, with where.</param>
    /// <param name="CarriedOthers">Names of other items with the same model that are only carried, not stored.</param>
    public sealed record OwnedModelResult(
        OwnedModelStatus Status,
        OwnerSource SelfStored,
        IReadOnlyList<(string Name, OwnerSource Source)> StoredOthers,
        IReadOnlyList<string> CarriedOthers,
        bool ArmoireChecked,
        bool ArmoireNotLoaded);

    /// <summary>
    /// Keeps an index of every equipment model the player owns (dresser, inventory/equipped/armoury, armoire)
    /// so a hovered item can be checked against it. Rebuilt about once a second, and only when something changed.
    /// </summary>
    public sealed class OwnedModelService : IDisposable
    {
        private const int RebuildIntervalFrames = 60;

        private static readonly CsInventoryType[] InventoryTypesToScan =
        [
            CsInventoryType.Inventory1,
            CsInventoryType.Inventory2,
            CsInventoryType.Inventory3,
            CsInventoryType.Inventory4,
            CsInventoryType.EquippedItems,
            CsInventoryType.ArmoryMainHand,
            CsInventoryType.ArmoryOffHand,
            CsInventoryType.ArmoryHead,
            CsInventoryType.ArmoryBody,
            CsInventoryType.ArmoryHands,
            CsInventoryType.ArmoryWaist,
            CsInventoryType.ArmoryLegs,
            CsInventoryType.ArmoryFeets,
            CsInventoryType.ArmoryEar,
            CsInventoryType.ArmoryNeck,
            CsInventoryType.ArmoryWrist,
            CsInventoryType.ArmoryRings,
        ];

        private readonly Configuration config;

        private volatile Snapshot snapshot = new();
        private int frames = RebuildIntervalFrames;
        private int lastSignature;
        private bool hasSignature;
        private bool loggedError;
        private bool loggedSaveError;
        private bool disposed;

        // Saved copy of the dresser and armoire for the current character, so the tooltip works before they
        // have been opened this session. null means nothing has ever been saved for that part.
        private ulong currentContentId;
        private List<uint>? savedDresser;
        private List<uint>? savedArmoire;
        private bool savedCopyDirty;

        // Memo of the last hover lookup, touched from the draw thread only.
        private Snapshot? cachedSnapshot;
        private uint cachedItemId;
        private OwnedModelResult? cachedResult;

        public OwnedModelService(Configuration config)
        {
            this.config = config;
            Plugin.Framework.Update += this.OnFrameworkUpdate;
        }

        /// <summary>
        /// Strips the HQ (+1,000,000) and collectable (+500,000) offsets the game adds to item ids.
        /// Event items (2,000,000+) are not equipment and map to 0.
        /// </summary>
        public static uint BaseId(ulong raw) => raw < 2_000_000 ? (uint)(raw % 500_000) : 0;

        public OwnedModelResult Check(uint baseItemId)
        {
            Snapshot snap = this.snapshot;

            if (this.cachedResult != null && ReferenceEquals(this.cachedSnapshot, snap) && this.cachedItemId == baseItemId)
            {
                return this.cachedResult;
            }

            OwnedModelResult result = Compute(snap, baseItemId);
            this.cachedSnapshot = snap;
            this.cachedItemId = baseItemId;
            this.cachedResult = result;
            return result;
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            Plugin.Framework.Update -= this.OnFrameworkUpdate;
            this.disposed = true;
        }

        private static OwnedModelResult Compute(Snapshot snap, uint itemId)
        {
            const OwnerSource stored = OwnerSource.Dresser | OwnerSource.Armoire;

            bool armoireChecked = snap.ArmoireWanted && snap.ArmoireLoaded;
            bool armoireNotLoaded = snap.ArmoireWanted && !snap.ArmoireLoaded;

            if (itemId == 0 || !TryGetKey(itemId, snap.IgnoreVariant, out ModelKey key))
            {
                return new OwnedModelResult(OwnedModelStatus.NotApplicable, OwnerSource.None, [], [], false, false);
            }

            snap.Index.TryGetValue(key, out Dictionary<uint, OwnerSource>? owners);
            owners ??= [];

            // Where the hovered item itself is stored. Its inventory copy is deliberately ignored: that is
            // usually just the item being looked at, and says nothing about the dresser or armoire.
            OwnerSource selfStored = owners.TryGetValue(itemId, out OwnerSource own) ? own & stored : OwnerSource.None;

            List<(string Name, OwnerSource Source)> storedOthers = owners
                .Where(pair => pair.Key != itemId && (pair.Value & stored) != 0)
                .Select(pair => (Name: GetItemName(pair.Key), Source: pair.Value & stored))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> carriedOthers = owners
                .Where(pair => pair.Key != itemId && (pair.Value & stored) == 0)
                .Select(pair => GetItemName(pair.Key))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            OwnedModelStatus status;
            if (selfStored != OwnerSource.None || storedOthers.Count > 0)
            {
                status = OwnedModelStatus.Stored;
            }
            else
            {
                status = snap.DresserScanned ? OwnedModelStatus.New : OwnedModelStatus.DresserNotScanned;
            }

            return new OwnedModelResult(status, selfStored, storedOthers, carriedOthers, armoireChecked, armoireNotLoaded);
        }

        private void OnFrameworkUpdate(IFramework framework)
        {
            if (++this.frames < RebuildIntervalFrames)
            {
                return;
            }

            this.frames = 0;

            try
            {
                this.Refresh();
            }
            catch (Exception ex)
            {
                // Log once; a persistent failure must not spam the log every second.
                if (!this.loggedError)
                {
                    this.loggedError = true;
                    Plugin.Log.Error(ex, "Owned model index refresh failed");
                }
            }
        }

        private void Refresh()
        {
            if (!this.config.ShowOwnedModelTooltip || !Plugin.ClientState.IsLoggedIn)
            {
                if (this.hasSignature)
                {
                    this.snapshot = new Snapshot();
                    this.hasSignature = false;
                }

                this.currentContentId = 0;
                return;
            }

            ulong contentId = Plugin.PlayerState.ContentId;
            if (contentId != this.currentContentId)
            {
                this.LoadSavedCopy(contentId);
            }

            bool ignoreVariant = this.config.CountRecolorsAsDuplicates;
            bool wantInventory = this.config.OwnedModelIncludeInventory;
            bool wantArmoire = this.config.OwnedModelIncludeArmoire;

            // Live data wins whenever it exists and is saved as it changes. Otherwise fall back to the saved copy.
            bool liveDresser = DresserScanner.HasCachedData();
            List<uint> dresser;
            if (liveDresser)
            {
                dresser = [.. DresserScanner.GetDresserItems().Select(item => BaseId(item.ItemId))];
                this.RememberDresser(dresser);
            }
            else
            {
                dresser = this.savedDresser != null ? [.. this.savedDresser] : [];
            }

            bool dresserKnown = liveDresser || this.savedDresser != null;

            List<uint> inventory = wantInventory ? CollectInventory() : [];

            List<uint> armoire = [];
            bool armoireKnown = false;
            if (wantArmoire)
            {
                armoire = CollectArmoire(out bool armoireLoaded);
                if (armoireLoaded)
                {
                    armoireKnown = true;
                    this.RememberArmoire(armoire);
                }
                else if (this.savedArmoire != null)
                {
                    armoire = [.. this.savedArmoire];
                    armoireKnown = true;
                }
            }

            this.SaveCopyIfDirty(contentId);

            HashCode hash = new();
            hash.Add(ignoreVariant);
            hash.Add(wantInventory);
            hash.Add(wantArmoire);
            hash.Add(dresserKnown);
            hash.Add(armoireKnown);
            foreach (uint id in dresser)
            {
                hash.Add(id);
            }

            hash.Add(-1);
            foreach (uint id in inventory)
            {
                hash.Add(id);
            }

            hash.Add(-2);
            foreach (uint id in armoire)
            {
                hash.Add(id);
            }

            int signature = hash.ToHashCode();
            if (this.hasSignature && signature == this.lastSignature)
            {
                return;
            }

            Snapshot next = new()
            {
                IgnoreVariant = ignoreVariant,
                DresserScanned = dresserKnown,
                ArmoireWanted = wantArmoire,
                ArmoireLoaded = armoireKnown,
            };

            AddAll(next.Index, dresser, OwnerSource.Dresser, ignoreVariant);
            AddAll(next.Index, inventory, OwnerSource.Inventory, ignoreVariant);
            AddAll(next.Index, armoire, OwnerSource.Armoire, ignoreVariant);

            this.snapshot = next;
            this.lastSignature = signature;
            this.hasSignature = true;
        }

        private static List<uint> Normalize(IEnumerable<uint> ids) =>
            [.. ids.Where(id => id != 0).Distinct().OrderBy(id => id)];

        private static string GetSavedCopyPath(ulong contentId)
        {
            string directory = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "owned-model-cache");
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, $"{contentId:X}.json");
        }

        private void LoadSavedCopy(ulong contentId)
        {
            this.currentContentId = contentId;
            this.savedDresser = null;
            this.savedArmoire = null;
            this.savedCopyDirty = false;

            try
            {
                string path = GetSavedCopyPath(contentId);
                if (!File.Exists(path))
                {
                    return;
                }

                SavedCopy? copy = JsonSerializer.Deserialize<SavedCopy>(File.ReadAllText(path));
                if (copy == null)
                {
                    return;
                }

                this.savedDresser = copy.Dresser != null ? Normalize(copy.Dresser) : null;
                this.savedArmoire = copy.Armoire != null ? Normalize(copy.Armoire) : null;
                Plugin.Log.Information(
                    $"Loaded saved model copy: {this.savedDresser?.Count ?? 0} dresser items, {this.savedArmoire?.Count ?? 0} armoire items");
            }
            catch (Exception ex)
            {
                // A missing or corrupt file only means the tooltip waits for live data instead.
                Plugin.Log.Warning(ex, "Could not read the saved model copy");
            }
        }

        private void RememberDresser(List<uint> liveIds)
        {
            List<uint> sorted = Normalize(liveIds);
            if (this.savedDresser == null || !sorted.SequenceEqual(this.savedDresser))
            {
                this.savedDresser = sorted;
                this.savedCopyDirty = true;
            }
        }

        private void RememberArmoire(List<uint> liveIds)
        {
            List<uint> sorted = Normalize(liveIds);
            if (this.savedArmoire == null || !sorted.SequenceEqual(this.savedArmoire))
            {
                this.savedArmoire = sorted;
                this.savedCopyDirty = true;
            }
        }

        private void SaveCopyIfDirty(ulong contentId)
        {
            if (!this.savedCopyDirty)
            {
                return;
            }

            this.savedCopyDirty = false;

            try
            {
                string path = GetSavedCopyPath(contentId);
                string temp = path + ".tmp";
                SavedCopy copy = new() { Dresser = this.savedDresser, Armoire = this.savedArmoire };
                File.WriteAllText(temp, JsonSerializer.Serialize(copy));
                File.Move(temp, path, true);
            }
            catch (Exception ex)
            {
                if (!this.loggedSaveError)
                {
                    this.loggedSaveError = true;
                    Plugin.Log.Warning(ex, "Could not write the saved model copy");
                }
            }
        }

        private static void AddAll(
            Dictionary<ModelKey, Dictionary<uint, OwnerSource>> index,
            List<uint> itemIds,
            OwnerSource source,
            bool ignoreVariant)
        {
            foreach (uint id in itemIds)
            {
                if (id == 0 || !TryGetKey(id, ignoreVariant, out ModelKey key))
                {
                    continue;
                }

                if (!index.TryGetValue(key, out Dictionary<uint, OwnerSource>? owners))
                {
                    owners = [];
                    index[key] = owners;
                }

                owners[id] = owners.TryGetValue(id, out OwnerSource existing) ? existing | source : source;
            }
        }

        private static unsafe List<uint> CollectInventory()
        {
            List<uint> ids = [];

            CsInventoryManager* manager = CsInventoryManager.Instance();
            if (manager == null)
            {
                return ids;
            }

            foreach (CsInventoryType type in InventoryTypesToScan)
            {
                var container = manager->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded || container->Items == null)
                {
                    continue;
                }

                for (int i = 0; i < container->Size; i++)
                {
                    var slot = &container->Items[i];
                    if (slot->ItemId != 0)
                    {
                        ids.Add(BaseId(slot->ItemId));
                    }

                    // A glamoured piece keeps its projected item here instead of in the dresser.
                    if (slot->GlamourId != 0)
                    {
                        ids.Add(BaseId(slot->GlamourId));
                    }
                }
            }

            return ids;
        }

        private static unsafe List<uint> CollectArmoire(out bool loaded)
        {
            loaded = false;
            List<uint> ids = [];

            CsUiState* uiState = CsUiState.Instance();
            if (uiState == null || !uiState->Cabinet.IsCabinetLoaded())
            {
                return ids;
            }

            ExcelSheet<Lumina.Excel.Sheets.Cabinet>? sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Cabinet>();
            if (sheet == null)
            {
                return ids;
            }

            loaded = true;
            foreach (Lumina.Excel.Sheets.Cabinet row in sheet)
            {
                if (row.Item.RowId != 0 && uiState->Cabinet.IsItemInCabinet(row.RowId))
                {
                    ids.Add(row.Item.RowId);
                }
            }

            return ids;
        }

        /// <summary>
        /// Slot category is part of the key because the same model numbers are reused across slots
        /// (a body and a pair of legs can share a set id), matching what FindSharedModelItems does.
        /// </summary>
        private static bool TryGetKey(uint itemId, bool ignoreVariant, out ModelKey key)
        {
            key = default;

            ExcelSheet<Item>? sheet = Plugin.DataManager.GetExcelSheet<Item>();
            if (sheet == null || !sheet.TryGetRow(itemId, out Item item))
            {
                return false;
            }

            if (item.ModelMain == 0 || item.EquipSlotCategory.RowId == 0)
            {
                return false;
            }

            (ushort a, ushort b, ushort c, ushort d) = ModelDetectionService.ExtractModelInfo(item.ModelMain, ignoreVariant);
            key = new ModelKey(item.EquipSlotCategory.RowId, a, b, c, d);
            return true;
        }

        private static string GetItemName(uint itemId)
        {
            ExcelSheet<Item>? sheet = Plugin.DataManager.GetExcelSheet<Item>();
            return sheet != null && sheet.TryGetRow(itemId, out Item item)
                ? item.Name.ExtractText()
                : $"Item #{itemId}";
        }

        private sealed class SavedCopy
        {
            public int Version { get; set; } = 1;

            public List<uint>? Dresser { get; set; }

            public List<uint>? Armoire { get; set; }
        }

        private readonly record struct ModelKey(uint Slot, ushort A, ushort B, ushort C, ushort D);

        private sealed class Snapshot
        {
            public Dictionary<ModelKey, Dictionary<uint, OwnerSource>> Index { get; } = [];

            public bool IgnoreVariant { get; init; }

            public bool DresserScanned { get; init; }

            public bool ArmoireWanted { get; init; }

            public bool ArmoireLoaded { get; init; }
        }
    }
}
