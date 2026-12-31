using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    private ConfigEntry<string>? addressConfig;
    private ConfigEntry<int>? portConfig;
    private ConfigEntry<int>? playerCountConfig;
    private ConfigEntry<string>? playerNameConfig;
    private ConfigEntry<string>? starterKitTier1Config;
    private ConfigEntry<string>? starterKitTier2Config;
    private ConfigEntry<string>? starterKitTier3Config;
    private ConfigEntry<int>? starterKitTier2DayConfig;
    private ConfigEntry<int>? starterKitTier3DayConfig;
#if !TOGETHER
    private ConfigEntry<bool>? autoSelfTestConfig;
#endif
    public void Initialize(ManualLogSource logger)
    {
        log = logger;
        if (Players != null) Players.RemotePlayers.Logger = message => log?.LogInfo(message); // Initialize may run before Awake creates the services.
        log.LogInfo("Darkwood co-op adapter initialized.");
    }
    public void Configure(ConfigFile config)
    {
        addressConfig = config.Bind("Network", "Address", "127.0.0.1", "Default host address for a direct LAN connection.");
        portConfig = config.Bind("Network", "Port", 17777, "TCP port for LAN play.");
        playerCountConfig = config.Bind("Gameplay", "PlayerCount", 2, "Target player count. Each player receives single-player loot.");
        playerCountConfig.Value = Mathf.Clamp(playerCountConfig.Value, 2, 8);
        playerNameConfig = config.Bind("Gameplay", "PlayerName", string.Empty, "Display name. Leave blank to generate one.");
        if (string.IsNullOrWhiteSpace(playerNameConfig.Value)) { playerNameConfig.Value = "Guest" + Guid.NewGuid().ToString("N").Substring(0, 4); playerNameConfig.ConfigFile.Save(); }
        starterKitTier2DayConfig = config.Bind("Gameplay", "GuestStarterKitTier2Day", 3, "First day for tier 2 guest supplies.");
        starterKitTier3DayConfig = config.Bind("Gameplay", "GuestStarterKitTier3Day", 7, "First day for tier 3 guest supplies.");
        starterKitTier1Config = config.Bind("Gameplay", "GuestStarterKitTier1", "", "Initial supplies for first-time guests. Separate item:count pairs with semicolons. Leave empty for none.");
        starterKitTier2Config = config.Bind("Gameplay", "GuestStarterKitTier2", "", "Tier 2 supplies for first-time guests.");
        starterKitTier3Config = config.Bind("Gameplay", "GuestStarterKitTier3", "", "Tier 3 supplies for first-time guests.");
#if !TOGETHER
        autoSelfTestConfig = config.Bind("Gameplay", "SelfTestAuto", false, "Start a local host, load a save and run a loopback client on 127.0.0.1 once ready. Leave disabled for normal multiplayer.");
#endif
        Players.AttachGuestProfiles(new DarkwoodGuestProfiles(log, starterKitTier2DayConfig.Value, starterKitTier3DayConfig.Value, starterKitTier1Config.Value, starterKitTier2Config.Value, starterKitTier3Config.Value));
        lootScaleLedgerPath = Path.Combine(Paths.ConfigPath, "DarkwoodMultiplayerFramework.loot-scale-ledger.txt");
        LoadLootScaleLedger();
#if TOGETHER
        log?.LogInfo("Built-in LAN and Steam transports are ready.");
#else
        telepathyPath = Path.Combine(Paths.PluginPath, "Telepathy.dll");
        log?.LogInfo($"Transport configured at {telepathyPath} on TCP port {portConfig.Value}.");
#endif
    }
}
