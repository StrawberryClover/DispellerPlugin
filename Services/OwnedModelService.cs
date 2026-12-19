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
    using CsItemFinderModule = FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderModule;
    using CsMirageManager = FFXIVClientStructs.FFXIV.Client.Game.MirageManager;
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
    /// <param name="StoredOthers">Other items with the same model that are stored, with where. Recolor is true when the item
    /// shares the model but not the colour variant. Recolors only appear here when they count as duplicates.</param>
    /// <param name="UncountedRecolors">Stored recolors of this model that do not count because the recolor setting is off.</param>
    /// <param name="CarriedOthers">Names of other items with the same model that are only carried, not stored.</param>
    /// <param name="Outfits">Outfit glamours (sets that take one dresser slot) this item is a piece of.</param>
    /// <param name="OutfitsKnown">False until the dresser's outfit data has been read at least once.</param>
    public sealed record OwnedModelResult(
        OwnedModelStatus Status,
        OwnerSource SelfStored,
        IReadOnlyList<(string Name, OwnerSource Source, bool Recolor)> StoredOthers,
        IReadOnlyList<(string Name, OwnerSource Source)> UncountedRecolors,
        IReadOnlyList<string> CarriedOthers,
        bool ArmoireChecked,
        bool ArmoireNotLoaded,
        IReadOnlyList<OutfitStatus> Outfits,
        bool OutfitsKnown);

    /// <summary>One outfit glamour the hovered item belongs to, and how much of it is already in the dresser.</summary>
    /// <param name="StoredCount">Pieces stored in the best matching dresser entry (0 if there is none).</param>
    /// <param name="TotalCount">Pieces the outfit has in total.</param>
    /// <param name="PieceStored">The hovered item itself is already stored in this outfit.</param>
    /// <param name="EntryExists">The dresser already has an entry for this outfit, so a missing piece can be added to it.</param>
    public sealed record OutfitStatus(string Name, int StoredCount, int TotalCount, bool PieceStored, bool EntryExists);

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
        private List<SavedOutfit>? savedOutfits;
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

            // The index is keyed by the model ignoring the colour variant, so every recolor of a model lands in
            // the same bucket. Whether a stored item is the exact same model or a recolor is decided here, by
            // comparing full model keys, so the tooltip can say which it is whatever the recolor setting is.
            bool countRecolors = snap.IgnoreVariant;

            if (itemId == 0
                || !TryGetKey(itemId, true, out ModelKey loose)
                || !TryGetKey(itemId, false, out ModelKey exact))
            {
                return new OwnedModelResult(OwnedModelStatus.NotApplicable, OwnerSource.None, [], [], [], false, false, [], false);
            }

            snap.Index.TryGetValue(loose, out Dictionary<uint, OwnerSource>? owners);
            owners ??= [];

            // Where the hovered item itself is stored. Its inventory copy is deliberately ignored: that is
            // usually just the item being looked at, and says nothing about the dresser or armoire.
            OwnerSource selfStored = owners.TryGetValue(itemId, out OwnerSource own) ? own & stored : OwnerSource.None;

            List<(string Name, OwnerSource Source, bool Recolor)> storedAll = [];
            List<(string Name, OwnerSource Source)> uncountedAll = [];
            List<string> carriedAll = [];

            foreach (KeyValuePair<uint, OwnerSource> pair in owners)
            {
                if (pair.Key == itemId)
                {
                    continue;
                }

                bool recolor = !TryGetKey(pair.Key, false, out ModelKey ownerExact) || ownerExact != exact;
                string name = GetItemName(pair.Key);
                OwnerSource inStorage = pair.Value & stored;

                if (inStorage != OwnerSource.None)
                {
                    if (!recolor || countRecolors)
                    {
                        storedAll.Add((name, inStorage, recolor));
                    }
                    else
                    {
                        uncountedAll.Add((name, inStorage));
                    }
                }
                else if (!recolor || countRecolors)
                {
                    carriedAll.Add(recolor ? $"{name} (recolor)" : name);
                }
            }

            List<(string Name, OwnerSource Source, bool Recolor)> storedOthers = [.. storedAll
                .OrderBy(entry => entry.Recolor)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
            List<(string Name, OwnerSource Source)> uncountedRecolors = [.. uncountedAll
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
            List<string> carriedOthers = [.. carriedAll.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];

            OwnedModelStatus status;
            if (selfStored != OwnerSource.None || storedOthers.Count > 0)
            {
                status = OwnedModelStatus.Stored;
            }
            else
            {
                status = snap.DresserScanned ? OwnedModelStatus.New : OwnedModelStatus.DresserNotScanned;
            }

            return new OwnedModelResult(
                status, selfStored, storedOthers, uncountedRecolors, carriedOthers, armoireChecked, armoireNotLoaded,
                ComputeOutfits(snap, itemId), snap.OutfitsKnown);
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

            // Outfit glamours: one dresser slot holding several pieces. Read from the game's item finder data,
            // the same source other tooltip plugins use, with the saved copy as the fallback.
            List<SavedOutfit> outfits = ReadOutfits(out bool liveOutfits);
            if (liveOutfits)
            {
                this.RememberOutfits(outfits);
            }
            else if (this.savedOutfits != null)
            {
                outfits = [.. this.savedOutfits];
            }

            bool outfitsKnown = liveOutfits || this.savedOutfits != null;

            this.SaveCopyIfDirty(contentId);

            HashCode hash = new();
            hash.Add(ignoreVariant);
            hash.Add(wantInventory);
            hash.Add(wantArmoire);
            hash.Add(dresserKnown);
            hash.Add(armoireKnown);
            hash.Add(outfitsKnown);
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

            hash.Add(-3);
            foreach (SavedOutfit outfit in outfits)
            {
                hash.Add(outfit.SetId);
                foreach (uint id in outfit.Pieces)
                {
                    hash.Add(id);
                }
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
                OutfitsKnown = outfitsKnown,
            };

            AddAll(next.Index, dresser, OwnerSource.Dresser, true);
            AddAll(next.Index, inventory, OwnerSource.Inventory, true);
            AddAll(next.Index, armoire, OwnerSource.Armoire, true);

            // Pieces stored inside an outfit are stored in the dresser too, so they count towards the model check.
            List<uint> outfitPieces = [];
            foreach (SavedOutfit outfit in outfits)
            {
                if (!next.OutfitEntries.TryGetValue(outfit.SetId, out List<HashSet<uint>>? entries))
                {
                    entries = [];
                    next.OutfitEntries[outfit.SetId] = entries;
                }

                entries.Add([.. outfit.Pieces]);
                outfitPieces.AddRange(outfit.Pieces);
            }

            AddAll(next.Index, outfitPieces, OwnerSource.Dresser, true);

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
            this.savedOutfits = null;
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
                this.savedOutfits = copy.Outfits != null ? NormalizeOutfits(copy.Outfits) : null;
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
                SavedCopy copy = new() { Dresser = this.savedDresser, Armoire = this.savedArmoire, Outfits = this.savedOutfits };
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

        private void RememberOutfits(List<SavedOutfit> liveOutfits)
        {
            List<SavedOutfit> sorted = NormalizeOutfits(liveOutfits);
            if (this.savedOutfits == null || !OutfitsEqual(sorted, this.savedOutfits))
            {
                this.savedOutfits = sorted;
                this.savedCopyDirty = true;
            }
        }

        private static List<SavedOutfit> NormalizeOutfits(IEnumerable<SavedOutfit> outfits) =>
            [.. outfits
                .Where(outfit => outfit.SetId != 0)
                .Select(outfit => new SavedOutfit { SetId = outfit.SetId, Pieces = Normalize(outfit.Pieces) })
                .OrderBy(outfit => outfit.SetId)
                .ThenBy(outfit => string.Join(',', outfit.Pieces))];

        private static bool OutfitsEqual(List<SavedOutfit> a, List<SavedOutfit> b) =>
            a.Count == b.Count
            && a.Zip(b).All(pair => pair.First.SetId == pair.Second.SetId && pair.First.Pieces.SequenceEqual(pair.Second.Pieces));

        /// <summary>
        /// Reads which pieces of each outfit glamour are in the dresser. Follows what other tooltip plugins do:
        /// the item finder holds the dresser's item ids plus, for outfit entries, a bit per piece, and the game
        /// can answer per piece directly once the dresser has been loaded.
        /// </summary>
        private static unsafe List<SavedOutfit> ReadOutfits(out bool live)
        {
            live = false;
            List<SavedOutfit> result = [];

            CsItemFinderModule* finder = CsItemFinderModule.Instance();
            ExcelSheet<MirageStoreSetItem>? sheet = Plugin.DataManager.GetExcelSheet<MirageStoreSetItem>();
            if (finder == null || sheet == null)
            {
                return result;
            }

            CsMirageManager* mirage = CsMirageManager.Instance();
            bool askGame = mirage != null && mirage->PrismBoxLoaded;

            int count = Math.Min(finder->GlamourDresserItemIds.Length, finder->GlamourDresserItemSetUnlockBits.Length);
            bool anyEntry = false;

            for (int i = 0; i < count; i++)
            {
                uint raw = finder->GlamourDresserItemIds[i];
                if (raw == 0)
                {
                    continue;
                }

                anyEntry = true;

                uint setId = BaseId(raw);
                if (setId == 0 || !sheet.TryGetRow(setId, out MirageStoreSetItem row))
                {
                    continue;
                }

                uint[] pieces = GetSetPieces(row);
                ushort bits = finder->GlamourDresserItemSetUnlockBits[i];
                List<uint> stored = [];

                for (int slot = 0; slot < pieces.Length; slot++)
                {
                    if (pieces[slot] == 0)
                    {
                        continue;
                    }

                    // A cleared bit means the piece is in the set.
                    bool inSet = askGame ? mirage->IsSetSlotUnlocked((uint)i, slot) : ((bits >> slot) & 1) == 0;
                    if (inSet)
                    {
                        stored.Add(pieces[slot]);
                    }
                }

                result.Add(new SavedOutfit { SetId = setId, Pieces = Normalize(stored) });
            }

            live = finder->IsGlamourDresserCached || anyEntry;
            return result;
        }

        /// <summary>The 11 piece slots of an outfit, in the sheet's column order (0 means that slot is unused).</summary>
        private static uint[] GetSetPieces(MirageStoreSetItem row) =>
        [
            row.MainHand.RowId,
            row.OffHand.RowId,
            row.Head.RowId,
            row.Body.RowId,
            row.Hands.RowId,
            row.Legs.RowId,
            row.Feet.RowId,
            row.Earrings.RowId,
            row.Necklace.RowId,
            row.Bracelets.RowId,
            row.Ring.RowId,
        ];

        /// <summary>The outfit glamours (by set item id) that the given piece can be stored in.</summary>
        private static List<uint> GetOutfitIds(uint pieceId)
        {
            List<uint> ids = [];

            ExcelSheet<MirageStoreSetItemLookup>? sheet = Plugin.DataManager.GetExcelSheet<MirageStoreSetItemLookup>();
            if (sheet != null && sheet.TryGetRow(pieceId, out MirageStoreSetItemLookup row))
            {
                foreach (var reference in row.Item)
                {
                    if (reference.RowId != 0)
                    {
                        ids.Add(reference.RowId);
                    }
                }
            }

            return ids;
        }

        private static List<OutfitStatus> ComputeOutfits(Snapshot snap, uint itemId)
        {
            List<OutfitStatus> result = [];

            ExcelSheet<MirageStoreSetItem>? sheet = Plugin.DataManager.GetExcelSheet<MirageStoreSetItem>();
            foreach (uint setId in GetOutfitIds(itemId))
            {
                int total = sheet != null && sheet.TryGetRow(setId, out MirageStoreSetItem row)
                    ? GetSetPieces(row).Count(piece => piece != 0)
                    : 0;

                snap.OutfitEntries.TryGetValue(setId, out List<HashSet<uint>>? entries);
                entries ??= [];

                bool pieceStored = entries.Any(entry => entry.Contains(itemId));
                HashSet<uint>? best = (pieceStored ? entries.Where(entry => entry.Contains(itemId)) : entries)
                    .OrderByDescending(entry => entry.Count)
                    .FirstOrDefault();

                result.Add(new OutfitStatus(GetItemName(setId), best?.Count ?? 0, total, pieceStored, entries.Count > 0));
            }

            return [.. result
                .OrderByDescending(outfit => outfit.EntryExists)
                .ThenBy(outfit => outfit.Name, StringComparer.OrdinalIgnoreCase)];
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

            public List<SavedOutfit>? Outfits { get; set; }
        }

        private sealed class SavedOutfit
        {
            public uint SetId { get; set; }

            public List<uint> Pieces { get; set; } = [];
        }

        private readonly record struct ModelKey(uint Slot, ushort A, ushort B, ushort C, ushort D);

        private sealed class Snapshot
        {
            public Dictionary<ModelKey, Dictionary<uint, OwnerSource>> Index { get; } = [];

            public bool IgnoreVariant { get; init; }

            public bool DresserScanned { get; init; }

            public bool ArmoireWanted { get; init; }

            public bool ArmoireLoaded { get; init; }

            public bool OutfitsKnown { get; init; }

            // Outfit set id -> one entry per time that outfit is in the dresser, each holding the pieces stored in it.
            public Dictionary<uint, List<HashSet<uint>>> OutfitEntries { get; } = [];
        }
    }
}
