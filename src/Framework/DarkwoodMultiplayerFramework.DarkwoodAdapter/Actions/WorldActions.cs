using System;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions;

/// <summary>
/// The host runs the native interaction inline. Clients replay its side effects.
/// </summary>
public static class WorldActions
{
    public static void RegisterAll(ActionSyncManager manager)
    {
        manager?.Register(new GeneratorToggleAction());
        manager?.Register(new ConstructAction());
        manager?.Register(new DoorToggleAction());
        manager?.Register(new LampToggleAction());
    }

    private static Generator? FindGenerator(Component target)
    {
        if (target == null) return null;
        try { return target.GetComponent<Generator>() ?? target.GetComponentInChildren<Generator>(true); }
        catch { return null; }
    }
    private static Door? FindDoor(Component target)
    {
        if (target == null) return null;
        try { return target as Door ?? target.GetComponentInChildren<Door>(true); }
        catch { return null; }
    }

    /// <summary>The first parameter selects generator power. Replay the native switch
    /// to restore power to the client's lights.</summary>
    public sealed class GeneratorToggleAction : ActionSyncManager.IWorldObjectAction
    {
        public byte ActionKey => ActionSyncManager.Keys.GeneratorToggle;
        public void ExecuteHost(DarkwoodAdapterRuntime runtime, EntityId id, byte[] param) { /* The host runs this in the StateObjectInteract handler. */ }
        public void Replay(DarkwoodAdapterRuntime runtime, Component target, byte[] param)
        {
            var g = FindGenerator(target);
            if (g == null) { runtime?.log?.LogWarning("[ACTION] Generator replay target has no Generator component."); return; }
            var on = param != null && param.Length > 0 && param[0] == 1;
            try
            {
                if (on && !g.isOn) g.turnOn();
                else if (!on && g.isOn) g.turnOff();
            }
            catch (Exception error) { runtime?.log?.LogWarning($"[ACTION] Generator replay failed: {error.Message}"); }
            // Mirror visibility immediately without restarting the power fade.
            try
            {
                var items = g.powerItems;
                if (items != null)
                {
                    for (var i = 0; i < items.Count; i++)
                    {
                        var it = items[i];
                        if (it == null || !it.isLight) continue;
                        var il = it.itemLight;
                        try
                        {
                            if (on && it.isOn)
                            {
                                it.restorePower();
                                if (il != null)
                                {
                                    il.destLightIntensity = il.lightIntensity;
                                    if (il.light != null)
                                    {
                                        il.light.enabled = true;
                                        if (!il.light.gameObject.activeSelf) il.light.gameObject.SetActive(true);
                                    }
                                }
                            }
                            else if (!on)
                            {
                                if (il != null)
                                {
                                    il.destLightIntensity = 0f;
                                    if (il.light != null)
                                    {
                                        il.light.enabled = false;
                                        if (il.light.gameObject.activeSelf) il.light.gameObject.SetActive(false);
                                    }
                                }
                            }
                        }
                        catch (Exception) { }
                    }
                    try { if (Singleton<Controller>.Instance != null) Singleton<Controller>.Instance.updateLogicLights(); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            // Inspect the local power network after replay.
            try
            {
                var items = g.powerItems;
                var lit = 0;
                if (items != null)
                {
                    var names = new System.Text.StringBuilder();
                    for (var i = 0; i < items.Count; i++)
                    {
                        var it = items[i];
                        if (it == null) continue;
                        var light = it.GetComponentInChildren<ItemLight>(true);
                        if (names.Length > 0) names.Append(',');
                        names.Append(it.name);
                        if (light != null && light.light != null && light.light.enabled) lit++;
                    }
                    runtime?.log?.LogInfo($"[ACTION] After replay isOn={g.isOn} powerItems={items.Count} litItemLight={lit} names=[{names}]");
                }
                else runtime?.log?.LogInfo("[ACTION] After generator replay isOn=" + g.isOn + " powerItems=(null)");
            }
            catch (Exception error) { runtime?.log?.LogWarning($"[ACTION] Generator replay diagnostics failed: {error.Message}"); }
        }
    }

    /// <summary>The first parameter is the desired door state. Replay openClose only if needed.</summary>
    public sealed class DoorToggleAction : ActionSyncManager.IWorldObjectAction
    {
        public byte ActionKey => ActionSyncManager.Keys.DoorToggle;
        public void ExecuteHost(DarkwoodAdapterRuntime runtime, EntityId id, byte[] param) { /* The host runs this in the DoorInteract handler. */ }
        public void Replay(DarkwoodAdapterRuntime runtime, Component target, byte[] param)
        {
            var d = FindDoor(target);
            if (d == null) return;
            var shouldOpen = param != null && param.Length > 0 && param[0] == 1;
            if (d.opened == shouldOpen) return; // Already in sync.
            try
            {
                var opener = Player.Instance != null ? Player.Instance._transform : null;
                d.openClose(opener);
            }
            catch (Exception) { }
        }
    }

    /// <summary>Mirror the final switch state from the first parameter.</summary>
    public sealed class LampToggleAction : ActionSyncManager.IWorldObjectAction
    {
        public byte ActionKey => ActionSyncManager.Keys.LampToggle;
        public void ExecuteHost(DarkwoodAdapterRuntime runtime, EntityId id, byte[] param) { }
        public void Replay(DarkwoodAdapterRuntime runtime, Component target, byte[] param)
        {
            Item it = target as Item;
            if (it == null) { try { it = target.GetComponentInChildren<Item>(true); } catch { } }
            if (it == null || !it.isLight) { runtime?.log?.LogWarning("[ACTION] Lamp replay target has no light item."); return; }
            var on = param != null && param.Length > 0 && param[0] == 1;
            try
            {
                it.isOn = on;
                var il = it.itemLight;
                if (il != null)
                {
                    if (on && it.hasPower)
                    {
                        il.destLightIntensity = il.lightIntensity;
                        if (il.light != null) { il.light.enabled = true; if (!il.light.gameObject.activeSelf) il.light.gameObject.SetActive(true); }
                    }
                    else
                    {
                        il.destLightIntensity = 0f;
                        if (il.light != null) { il.light.enabled = false; if (il.light.gameObject.activeSelf) il.light.gameObject.SetActive(false); }
                    }
                }
                try { if (Singleton<Controller>.Instance != null) Singleton<Controller>.Instance.updateLogicLights(); } catch (Exception) { }
            }
            catch (Exception error) { runtime?.log?.LogWarning($"[ACTION] Lamp replay failed: {error.Message}"); }
        }
    }
}
