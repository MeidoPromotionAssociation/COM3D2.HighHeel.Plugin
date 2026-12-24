using BepInEx.Configuration;
using UnityEngine;

namespace COM3D2.Highheel.Plugin
{
    public class PluginConfig
    {
        public ConfigEntry<bool> Enabled { get; private set; }
        public ConfigEntry<KeyboardShortcut> UIShortcut { get; private set; }
        public static ConfigEntry<bool> EnableGlobalPreSceneOffsetSettings { get; private set; }
        public static ConfigEntry<bool> UseManOffset { get; private set; }
        public static ConfigEntry<bool> AddGearMenuButton { get; private set; }

        public PluginConfig(ConfigFile config)
        {
            const string configSection = "Config";

            Enabled = config.Bind(configSection, nameof(Enabled), true, "Plugin enabled");

            UIShortcut = config.Bind(configSection, nameof(UIShortcut), new KeyboardShortcut(KeyCode.F9, KeyCode.LeftControl), "Shortcut to toggle configuration UI");

            AddGearMenuButton = config.Bind(configSection, nameof(AddGearMenuButton), false, "Add gear menu button");

            EnableGlobalPreSceneOffsetSettings = config.Bind(configSection,nameof(EnableGlobalPreSceneOffsetSettings) , false, "If ture, enable global pre-scene offset settings, else use pre-shoes pre-scene offset settings");

            UseManOffset = config.Bind(configSection, nameof(UseManOffset), false, "If true, offset men to align with maids (uses non-zero manual ManBodyOffset when set, otherwise auto-syncs to the paired maid's lift)");
        }
    }
}