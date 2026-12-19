namespace Dispeller
{
    using System;
    using Dalamud.Configuration;

    [Serializable]
    public class Configuration : IPluginConfiguration
    {
        public int Version { get; set; } = 0;

        public bool ShowOnlyWeapons { get; set; } = false;
        public bool ShowOnlyClothing { get; set; } = false;

        public bool CountRecolorsAsDuplicates { get; set; } = true;

        public bool ShowOwnedModelTooltip { get; set; } = true;
        public bool OwnedModelIncludeInventory { get; set; } = true;
        public bool OwnedModelIncludeArmoire { get; set; } = true;
        public bool ShowOutfitInfo { get; set; } = true;

        public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
    }
}
