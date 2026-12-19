namespace Dispeller.Windows
{
    using System;
    using System.Numerics;
    using Dalamud.Bindings.ImGui;
    using Dalamud.Interface.Windowing;

    public class ConfigWindow : Window, IDisposable
    {
        private readonly Plugin plugin;

        public ConfigWindow(Plugin plugin)
            : base("Dispeller Configuration", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize)
        {
            this.SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(320, 160),
                MaximumSize = new Vector2(600, 520)
            };

            this.plugin = plugin;
        }

        public void Dispose() { }

        public override void Draw()
        {
            Configuration config = this.plugin.Configuration;
            bool changed = false;

            ImGui.TextUnformatted("Filter Settings");
            ImGui.Separator();
            ImGui.Spacing();

            bool showOnlyWeapons = config.ShowOnlyWeapons;
            if (ImGui.Checkbox("Show only weapons", ref showOnlyWeapons))
            {
                config.ShowOnlyWeapons = showOnlyWeapons;
                if (showOnlyWeapons)
                {
                    config.ShowOnlyClothing = false;
                }

                changed = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Filter results to only display Main Hand and Off Hand items.");
            }

            bool showOnlyClothing = config.ShowOnlyClothing;
            if (ImGui.Checkbox("Show only clothing / armor", ref showOnlyClothing))
            {
                config.ShowOnlyClothing = showOnlyClothing;
                if (showOnlyClothing)
                {
                    config.ShowOnlyWeapons = false;
                }

                changed = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Filter results to only display non-weapon armor and gear pieces.");
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.TextUnformatted("Matching");
            ImGui.Separator();
            ImGui.Spacing();

            bool countRecolors = config.CountRecolorsAsDuplicates;
            if (ImGui.Checkbox("Count recolors as duplicates", ref countRecolors))
            {
                config.CountRecolorsAsDuplicates = countRecolors;
                changed = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "An item's model is a mesh plus a color / material variant.\n" +
                    "With this on, only the mesh has to match, so a recolor is flagged as a duplicate.\n" +
                    "Turn it off to require the variant to match too, which finds far fewer duplicates.");
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.TextUnformatted("Item tooltip");
            ImGui.Separator();
            ImGui.Spacing();

            bool tooltipChanged = false;

            bool showTooltip = config.ShowOwnedModelTooltip;
            if (ImGui.Checkbox("Show a model note on item tooltips", ref showTooltip))
            {
                config.ShowOwnedModelTooltip = showTooltip;
                tooltipChanged = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "Adds a line to gear and weapon tooltips saying whether the model is already\n" +
                    "in your Glamour Dresser or Armoire.\n" +
                    "Uses the same recolor setting as above.\n" +
                    "Dresser and Armoire contents are saved per character each time you open them,\n" +
                    "and that saved copy is used until you open them again. It can be out of date\n" +
                    "if you changed them while the plugin was not running.");
            }

            bool includeInventory = config.OwnedModelIncludeInventory;
            if (ImGui.Checkbox("Also mention similar items in inventory, armoury or equipped", ref includeInventory))
            {
                config.OwnedModelIncludeInventory = includeInventory;
                tooltipChanged = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "These are never counted as 'already stored', since they are not in the dresser or Armoire.\n" +
                    "They are only listed as an extra line for reference.");
            }

            bool includeArmoire = config.OwnedModelIncludeArmoire;
            if (ImGui.Checkbox("Count items stored in the Armoire", ref includeArmoire))
            {
                config.OwnedModelIncludeArmoire = includeArmoire;
                tooltipChanged = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("The game only loads the Armoire after you open it. Until you have opened it once, nothing from it is counted.");
            }

            bool showOutfits = config.ShowOutfitInfo;
            if (ImGui.Checkbox("Show outfit glamour info on item tooltips", ref showOutfits))
            {
                config.ShowOutfitInfo = showOutfits;
                tooltipChanged = true;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "For gear that belongs to an outfit glamour, shows how many pieces of that outfit are already\n" +
                    "in your dresser. A piece of an outfit you already have stored takes no extra dresser slot.");
            }

            if (changed)
            {
                config.Save();

                this.plugin.MainWindow.RefreshResults();
            }
            else if (tooltipChanged)
            {
                config.Save();
            }
        }
    }
}
