namespace Dispeller.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Dalamud.Game.Text.SeStringHandling;
    using Dalamud.Game.Text.SeStringHandling.Payloads;
    using Dalamud.Hooking;
    using FFXIVClientStructs.FFXIV.Client.UI;
    using FFXIVClientStructs.FFXIV.Client.UI.Agent;
    using FFXIVClientStructs.FFXIV.Component.GUI;

    /// <summary>
    /// Adds the "model already stored" note to the game's own item tooltip.
    /// Hooks the function that fills the tooltip's string array (the same one other tooltip plugins hook)
    /// and appends to the description field before the game lays the tooltip out.
    /// </summary>
    public sealed unsafe class OwnedModelTooltip : IDisposable
    {
        // Indices into the ItemDetail string array, and the bits in the tooltip's visibility flags that say whether
        // the game will actually draw that part. These come from the game's data layout, so a patch can move them.
        // Gear usually has no description, so the note falls back to the effects line, then the level line,
        // whichever is visible first (the same order InventoryTools uses).
        private const int ItemDescriptionField = 13;
        private const int EffectsField = 16;
        private const int LevelsField = 23;

        private const int DescriptionVisible = 2;
        private const int EffectsVisible = 256;
        private const int LevelsVisible = 32768;

        // The number array that holds the tooltip's visibility flags, and which slot of it.
        private const int ItemDetailNumberArray = 30;
        private const int VisibilityFlagsIndex = 5;

        // Text colour keys (UIColor sheet). Same keys other tooltip plugins use for good / warn / dim text.
        private const ushort NewColor = 45;
        private const ushort StoredColor = 26;
        private const ushort DimColor = 3;

        // Pale yellow on the dark UI theme (#FFF8B0), dark olive on the light theme, so it stays readable on both.
        private const ushort RecolorColor = 24;

        private const int MaxListedItems = 3;
        private const int MaxListedOutfits = 3;

        // Every note starts with this word, which doubles as the check that stops us appending twice
        // when the game regenerates the same tooltip.
        private const string Marker = "Dispeller";

        private readonly Plugin plugin;
        private readonly Hook<AddonItemDetail.Delegates.GenerateItemTooltip>? hook;
        private bool loggedError;
        private bool disposed;

        public OwnedModelTooltip(Plugin plugin)
        {
            this.plugin = plugin;

            try
            {
                this.hook = Plugin.GameInteropProvider.HookFromAddress<AddonItemDetail.Delegates.GenerateItemTooltip>(
                    (nint)AddonItemDetail.MemberFunctionPointers.GenerateItemTooltip,
                    this.GenerateItemTooltipDetour);
                this.hook.Enable();
            }
            catch (Exception ex)
            {
                // The rest of the plugin keeps working without the tooltip.
                Plugin.Log.Error(ex, "Could not hook the item tooltip; the model note will not be shown");
            }
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.hook?.Dispose();
            this.disposed = true;
        }

        private void GenerateItemTooltipDetour(AddonItemDetail* thisPtr, NumberArrayData* numberArray, StringArrayData* stringArray)
        {
            try
            {
                this.AppendNote(stringArray);
            }
            catch (Exception ex)
            {
                // Never let a failure here break the game's own tooltip.
                if (!this.loggedError)
                {
                    this.loggedError = true;
                    Plugin.Log.Error(ex, "Failed to add the model note to the item tooltip");
                }
            }

            this.hook!.Original(thisPtr, numberArray, stringArray);
        }

        private void AppendNote(StringArrayData* stringArray)
        {
            if (stringArray == null || !this.plugin.Configuration.ShowOwnedModelTooltip)
            {
                return;
            }

            AgentItemDetail* agent = AgentItemDetail.Instance();
            if (agent == null)
            {
                return;
            }

            uint itemId = OwnedModelService.BaseId(agent->ItemId);
            if (itemId == 0)
            {
                return;
            }

            OwnedModelResult result = this.plugin.OwnedModels.Check(itemId);
            if (result.Status == OwnedModelStatus.NotApplicable)
            {
                return;
            }

            List<(string Text, ushort Color)> lines = BuildLines(result, this.plugin.Configuration.OwnedModelIncludeInventory, this.plugin.Configuration.ShowOutfitInfo);
            if (lines.Count == 0)
            {
                return;
            }

            int flags = ReadVisibilityFlags();

            int field = -1;
            SeString? text = null;
            foreach ((int candidate, int visibleBit) in new[]
            {
                (ItemDescriptionField, DescriptionVisible),
                (EffectsField, EffectsVisible),
                (LevelsField, LevelsVisible),
            })
            {
                if ((flags & visibleBit) != 0 && TryRead(stringArray, candidate, out text))
                {
                    field = candidate;
                    break;
                }
            }

            if (field < 0 || text == null)
            {
                return;
            }

            if (text.TextValue.Contains(Marker, StringComparison.Ordinal))
            {
                return;
            }

            if (text.TextValue.Trim().Length > 0)
            {
                text.Payloads.Add(new NewLinePayload());
                if (field == ItemDescriptionField)
                {
                    text.Payloads.Add(new NewLinePayload());
                }
            }

            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                {
                    text.Payloads.Add(new NewLinePayload());
                }

                (string line, ushort color) = lines[i];
                if (color != 0)
                {
                    text.Payloads.Add(new UIForegroundPayload(color));
                }

                text.Payloads.Add(new TextPayload(line));

                if (color != 0)
                {
                    text.Payloads.Add(new UIForegroundPayload(0));
                }
            }

            byte[] bytes = text.EncodeWithNullTerminator();
            stringArray->SetValue(field, bytes, false);
        }

        private static int ReadVisibilityFlags()
        {
            RaptureAtkModule* module = RaptureAtkModule.Instance();
            if (module == null)
            {
                return 0;
            }

            NumberArrayData* numbers = module->AtkArrayDataHolder.GetNumberArrayData(ItemDetailNumberArray);
            if (numbers == null || numbers->AtkArrayData.Size <= VisibilityFlagsIndex)
            {
                return 0;
            }

            return numbers->IntArray[VisibilityFlagsIndex];
        }

        private static bool TryRead(StringArrayData* stringArray, int field, out SeString? text)
        {
            text = null;

            if (field >= stringArray->AtkArrayData.Size)
            {
                return false;
            }

            var value = stringArray->Span[field];
            if (!value.HasValue)
            {
                return false;
            }

            text = SeString.Parse(value.AsSpan());
            return true;
        }

        private static List<(string Text, ushort Color)> BuildLines(OwnedModelResult result, bool mentionCarried, bool showOutfits)
        {
            List<(string Text, ushort Color)> lines = [];

            switch (result.Status)
            {
                case OwnedModelStatus.Stored:
                {
                    var exactOthers = result.StoredOthers.Where(entry => !entry.Recolor).ToList();
                    var recolors = result.StoredOthers.Where(entry => entry.Recolor).ToList();

                    // The header says which kind of match it is, so it can be read at a glance:
                    // the very same item, a different item with the same model, or only a recolor.
                    string header;
                    ushort headerColor = StoredColor;
                    if (result.SelfStored != OwnerSource.None)
                    {
                        header = $"this item is already in your {PlaceText(result.SelfStored)}";
                    }
                    else if (exactOthers.Count > 0)
                    {
                        OwnerSource places = OwnerSource.None;
                        foreach ((string _, OwnerSource source, bool _) in exactOthers)
                        {
                            places |= source;
                        }

                        header = $"same model already in your {PlaceText(places)}";
                    }
                    else
                    {
                        OwnerSource places = OwnerSource.None;
                        foreach ((string _, OwnerSource source, bool _) in recolors)
                        {
                            places |= source;
                        }

                        header = $"only a recolor of this model is in your {PlaceText(places)}";
                        headerColor = RecolorColor;
                    }

                    lines.Add(($"{Marker}: {header}", headerColor));

                    foreach ((string name, OwnerSource source, bool recolor) in result.StoredOthers.Take(MaxListedItems))
                    {
                        lines.Add(($"    {name} ({PlaceText(source)}{(recolor ? ", recolor" : string.Empty)})", 0));
                    }

                    if (result.StoredOthers.Count > MaxListedItems)
                    {
                        lines.Add(($"    +{result.StoredOthers.Count - MaxListedItems} more", DimColor));
                    }

                    break;
                }

                case OwnedModelStatus.New:
                    lines.Add(($"{Marker}: new model, not in your {(result.ArmoireChecked ? "Dresser or Armoire" : "Dresser")}", NewColor));
                    if (result.ArmoireNotLoaded)
                    {
                        lines.Add(("    Armoire not loaded, so this may be wrong", DimColor));
                    }

                    // With the recolor setting off, a stored recolor does not make this "already stored", but it is
                    // still worth seeing.
                    if (result.UncountedRecolors.Count > 0)
                    {
                        (string recolorName, OwnerSource recolorSource) = result.UncountedRecolors[0];
                        string more = result.UncountedRecolors.Count > 1 ? $" +{result.UncountedRecolors.Count - 1}" : string.Empty;
                        lines.Add(($"    A recolor is stored (not counted): {recolorName} ({PlaceText(recolorSource)}){more}", RecolorColor));
                    }

                    break;

                case OwnedModelStatus.DresserNotScanned:
                    lines.Add(($"{Marker}: dresser not read yet, open it once", DimColor));
                    break;
            }

            if (showOutfits && result.Outfits.Count > 0 && lines.Count > 0)
            {
                foreach (OutfitStatus outfit in result.Outfits.Take(MaxListedOutfits))
                {
                    lines.Add(OutfitLine(outfit, result.OutfitsKnown));
                }

                if (result.Outfits.Count > MaxListedOutfits)
                {
                    lines.Add(($"    +{result.Outfits.Count - MaxListedOutfits} more outfits", DimColor));
                }
            }

            if (mentionCarried && result.CarriedOthers.Count > 0 && lines.Count > 0)
            {
                string names = string.Join(", ", result.CarriedOthers.Take(2));
                string more = result.CarriedOthers.Count > 2 ? $" +{result.CarriedOthers.Count - 2}" : string.Empty;
                lines.Add(($"    Also in inventory or equipped: {names}{more}", DimColor));
            }

            return lines;
        }

        private static (string Text, ushort Color) OutfitLine(OutfitStatus outfit, bool known)
        {
            if (!known)
            {
                return ($"    Outfit {outfit.Name}: dresser not read yet", DimColor);
            }

            string count = $"{outfit.StoredCount}/{outfit.TotalCount}";

            if (outfit.PieceStored)
            {
                return ($"    Outfit {outfit.Name}: this piece is already stored ({count})", StoredColor);
            }

            if (outfit.EntryExists)
            {
                return ($"    Outfit {outfit.Name}: {count} stored, this piece fits in with no new slot", NewColor);
            }

            return ($"    Outfit {outfit.Name}: none stored, would take a new slot", DimColor);
        }

        private static string PlaceText(OwnerSource source)
        {
            bool dresser = source.HasFlag(OwnerSource.Dresser);
            bool armoire = source.HasFlag(OwnerSource.Armoire);

            if (dresser && armoire)
            {
                return "Dresser and Armoire";
            }

            return armoire ? "Armoire" : "Dresser";
        }
    }
}
