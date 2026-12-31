using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.World;

/// <summary>Serialize the known state of a native item.
/// Let Item.Update refresh the visuals except where a specialized adapter takes over.</summary>
public sealed class GenericItemStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.GenericItem;
    public bool CanHandle(Component component) => component is not Character && component is not Door && component is not Window && component is Item;
    public byte[] Capture(Component component)
    {
        var item = (Item)component;
        using var s = new MemoryStream(); using var w = new BinaryWriter(s);
        w.Write(item.destroyed); w.Write(item.isOn); w.Write(item.hasPower); w.Write(item.searched);
        w.Write(item.health); w.Write(item.invItemAmount); w.Write(item.enabled);
        return s.ToArray();
    }
    public bool HasChanged(byte[] o, byte[] n) { if (o == null || n == null || o.Length != n.Length) return true; for (var i = 0; i < o.Length; i++) if (o[i] != n[i]) return true; return false; }
    public void Apply(Component component, byte[] state)
    {
        var item = (Item)component;
        var (destroyed, isOn, hasPower, searched, health, amount, enabled) = TypedWorldState.ReadItem(state);
        item.destroyed = destroyed; item.hasPower = hasPower; item.searched = searched;
        item.health = health; item.invItemAmount = amount; item.enabled = enabled;
        // Assign the final power state directly to avoid toggling twice.
        if (item.isOn != isOn) item.isOn = isOn;
    }
    public void EnterClientProxyMode(Component component) { }
    public void ExitClientProxyMode(Component component) { }
}

/// <summary>Extend generic item state with bear trap activation.
/// The native trigger controls the closed trap appearance.
/// Replay only the transition to triggered.</summary>
public sealed class BearTrapStateAdapter : IWorldStateAdapter
{
    public const string MarkerName = "beartrap";
    public ushort SchemaId => WorldStateSchemas.BearTrap;
    public bool CanHandle(Component component) => component is Item item && item.name.ToLowerInvariant().Contains(MarkerName);
    public static bool IsBearTrap(Item item) => item != null && item.name.ToLowerInvariant().Contains(MarkerName);
    // Capture arming, damage and trigger state.
    public byte[] Capture(Component component)
    {
        var item = (Item)component;
        using var s = new MemoryStream(); using var w = new BinaryWriter(s);
        w.Write(item.isOn); w.Write(item.destroyed); w.Write(item.health);
        w.Write(ResolveTrigger(item)?.triggered ?? false);
        return s.ToArray();
    }
    public bool HasChanged(byte[] o, byte[] n) { if (o == null || n == null || o.Length != n.Length) return true; for (var i = 0; i < o.Length; i++) if (o[i] != n[i]) return true; return false; }
    private static Trigger ResolveTrigger(Item item)
    {
        try { return item.GetComponent<Trigger>() ?? item.GetComponentInChildren<Trigger>(true); }
        catch (Exception) { return null; }
    }
    public void Apply(Component component, byte[] state)
    {
        var item = (Item)component;
        var (armed, destroyed, health, triggered) = TypedWorldState.ReadTrap(state);
        item.health = health;
        // Assign the final state directly to prevent oscillation.
        if (item.isOn != armed) item.isOn = armed;
        if (item.destroyed != destroyed) item.destroyed = destroyed;
        if (item.gameObject.activeSelf != !destroyed) item.gameObject.SetActive(!destroyed);
        // Enable the pressure blocker only on an armed, intact trap.
        var blocker = item.GetComponent<TriggerBlocker>();
        if (blocker != null && blocker.enabled != (armed && !destroyed)) blocker.enabled = armed && !destroyed;
        // Replay native closure when the authoritative trigger becomes active.
        var trigger = ResolveTrigger(item);
        var refreshed = false;
        if (trigger != null && triggered && !destroyed && !trigger.triggered)
        {
            try { trigger.switchToTriggered(); refreshed = true; }
            catch (Exception error) { DarkwoodAdapterRuntime.LogMessage($"[BEARTRAP] Failed to replay switchToTriggered: {error.Message}"); }
        }
        DarkwoodAdapterRuntime.LogMessage($"[BEARTRAP] id={item.name} armed={armed} triggered={triggered} localTriggered={trigger?.triggered} broken={destroyed} visualRefreshed={refreshed} source=Host");
        // Register for local trigger detection without triggering during replay.
        try { DarkwoodAdapterRuntime.Instance?.WatchTrap(item); } catch (Exception) { }
        // Play the native trap sound once at the point of activation.
        if (refreshed)
        {
            try
            {
                var pos = item.transform != null ? item.transform.position : Vector3.zero;
                Vector3 ground;
                try { ground = global::Core.getYPos(pos, global::PosType.items1); }
                catch (Exception) { ground = pos; }
                var fxGo = global::Core.AddPrefab("FX/Bloodsplats/Shotsplat_stay", ground + new Vector3(0f, 0.08f, 0f), Quaternion.Euler(90f, UnityEngine.Random.Range(0, 360), 0f), null);
                DarkwoodAdapterRuntime.LogMessage($"[BEARTRAP-FX] Bleeding effect item={item.name} pos=({pos.x:F0},{pos.y:F0},{pos.z:F0}) ground=({ground.x:F0},{ground.y:F0},{ground.z:F0}) goNull={(fxGo == null ? "yes" : "no")}");
            }
            catch (Exception error) { DarkwoodAdapterRuntime.LogMessage($"[BEARTRAP] Failed to play bleeding effect: {error.Message}"); }
        }
    }
    public void EnterClientProxyMode(Component component) { }
    public void ExitClientProxyMode(Component component) { }
}

public sealed class DoorStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.Door;
    public bool CanHandle(Component component) => component is Door;
    public byte[] Capture(Component component)
    {
        var d = (Door)component;
        var flags = (byte)((d.opened ? 1 : 0) | (d.blocked ? 2 : 0) | (d.barricaded ? 4 : 0)
            | (d.destroyed ? 8 : 0) | (d.playerBarricade ? 16 : 0) | (d.orientationFlip ? 32 : 0));
        return TypedWorldState.EncodeDoor(flags, d.health, d.barricadeHealth, d.barricadeState, d.rot);
    }
    public bool HasChanged(byte[] o, byte[] n) => !o.SequenceEqual(n);
    public void Apply(Component component, byte[] state)
    {
        var d = (Door)component;
        var (flags, health, barricadeHealth, barricadeState, rotation) = TypedWorldState.ReadDoor(state);
        d.opened = (flags & 1) != 0; d.blocked = (flags & 2) != 0; d.barricaded = (flags & 4) != 0;
        d.destroyed = (flags & 8) != 0; d.playerBarricade = (flags & 16) != 0; d.orientationFlip = (flags & 32) != 0;
        d.health = health; d.barricadeHealth = barricadeHealth; d.barricadeState = barricadeState; d.rot = rotation;
    }
    public void EnterClientProxyMode(Component component) { }
    public void ExitClientProxyMode(Component component) { }
}

public sealed class WindowStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.Window;
    public bool CanHandle(Component component) => component is Window;
    public byte[] Capture(Component component)
    {
        var w = (Window)component;
        var flags = (byte)((w.barricaded ? 1 : 0) | (w.blocked ? 2 : 0) | (w.playerBarricade ? 4 : 0));
        return TypedWorldState.EncodeWindow(flags, w.barricadeHealth, w.barricadeState);
    }
    public bool HasChanged(byte[] o, byte[] n) => !o.SequenceEqual(n);
    public void Apply(Component component, byte[] state)
    {
        var w = (Window)component;
        var (flags, health, progress) = TypedWorldState.ReadWindow(state);
        w.barricaded = (flags & 1) != 0; w.blocked = (flags & 2) != 0; w.playerBarricade = (flags & 4) != 0;
        w.barricadeHealth = health; w.barricadeState = progress;
    }
    public void EnterClientProxyMode(Component component) { }
    public void ExitClientProxyMode(Component component) { }
}

// Observations only. Never resolve a host Transform as a local target or run an AI decision on a proxy.
public sealed class CharacterStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.Character;
    public bool CanHandle(Component component) => component is Character && component.GetType() != typeof(Player);
    public byte[] Capture(Component component)
    {
        var c = (Character)component;
        var p = c.lastKnownTargetPosition;
        var flags = (ushort)((c.isBeingAlerted ? 1 : 0) | (c.canSeeEnemyFar ? 2 : 0) | (c.canSeeEnemyNear ? 4 : 0)
            | (c.lostSightOfEnemy ? 8 : 0) | (c.enemyInSight ? 16 : 0) | (c.agitated ? 32 : 0)
            | (c.scared ? 64 : 0) | (c.sleeping ? 128 : 0) | (c.wakingUp ? 256 : 0) | (c.hiding ? 512 : 0)
            | (c.dodging ? 1024 : 0) | (c.defensive ? 2048 : 0) | (c.aiming ? 4096 : 0));
        return TypedWorldState.EncodeCharacter((int)c.behaviour, flags, p.x, p.y, p.z);
    }
    public bool HasChanged(byte[] o, byte[] n) => !o.SequenceEqual(n);
    public void Apply(Component component, byte[] state)
    {
        var c = (Character)component;
        var (mode, flags, x, y, z) = TypedWorldState.ReadCharacter(state);
        c.behaviour = (Character.Behaviour)mode;
        c.lastKnownTargetPosition = new Vector3(x, y, z);
        c.isBeingAlerted = (flags & 1) != 0; c.canSeeEnemyFar = (flags & 2) != 0; c.canSeeEnemyNear = (flags & 4) != 0;
        c.lostSightOfEnemy = (flags & 8) != 0; c.enemyInSight = (flags & 16) != 0; c.agitated = (flags & 32) != 0;
        c.scared = (flags & 64) != 0; c.sleeping = (flags & 128) != 0; c.wakingUp = (flags & 256) != 0;
        c.hiding = (flags & 512) != 0; c.dodging = (flags & 1024) != 0; c.defensive = (flags & 2048) != 0;
        c.aiming = (flags & 4096) != 0;
    }
    public void EnterClientProxyMode(Component component)
    {
        // Save the original state before disabling simulation.
        if (component is not Character ch) return;
        try { CharacterProxyStateStore.Enter(ch); }
        catch (Exception error) { DarkwoodAdapterRuntime.LogMessage("[PROXY] Failed to enter proxy mode: " + error.Message); }
    }
    public void ExitClientProxyMode(Component component)
    {
        // Restore the recorded component and physics state.
        if (component is not Character ch) return;
        try { CharacterProxyStateStore.Exit(ch); }
        catch (Exception error) { DarkwoodAdapterRuntime.LogMessage("[PROXY] Failed to exit proxy mode: " + error.Message); }
    }
}

// Synchronize object state independently of gameplay simulation.

/// <summary>Capture the generator's power, running state and fuel.</summary>
public sealed class GeneratorStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.Generator;
    public bool CanHandle(Component component) => component is Generator;
    public byte[] Capture(Component component)
    {
        var g = (Generator)component;
        using var s = new MemoryStream(); using var w = new BinaryWriter(s);
        w.Write(g.isOn); w.Write(g.fuel); w.Write(g.lowPower);
        return s.ToArray();
    }
    public bool HasChanged(byte[] o, byte[] n) { if (o == null || n == null || o.Length != n.Length) return true; for (var i = 0; i < o.Length; i++) if (o[i] != n[i]) return true; return false; }
    public void Apply(Component component, byte[] state)
    {
        TypedWorldState.Validate(SchemaId, state);
        var g = (Generator)component;
        using var r = new BinaryReader(new MemoryStream(state));
        var isOn = r.ReadBoolean(); var fuel = r.ReadSingle(); var lowPower = r.ReadBoolean();
        bool changed = g.isOn != isOn || Math.Abs(g.fuel - fuel) > 0.01f || g.lowPower != lowPower;
        // Mirror the native power network so connected lights update too.
        var shouldTurnOn = isOn && !g.isOn;
        var shouldTurnOff = !isOn && g.isOn;
        // Vanilla checks the old isOn flag before refreshing its power network.
        g.fuel = fuel;
        if (shouldTurnOn && fuel > 0) g.turnOn();
        else if (shouldTurnOff) g.turnOff();
        g.isOn = isOn;
        g.lowPower = lowPower;
        var item = g.GetComponent<Item>();
        if (item != null) item.isOn = isOn;
        if (changed) DarkwoodAdapterRuntime.LogMessage($"[GENERATOR] id={component.gameObject.name} running={isOn} fuel={fuel:F0} powered={!lowPower} source=Host{(shouldTurnOn ? " +mirror-turnOn" : shouldTurnOff ? " +mirror-turnOff" : "")}");
    }
    public void EnterClientProxyMode(Component component) { /* Only the host consumes fuel. */ }
    public void ExitClientProxyMode(Component component) { }
}

/// <summary>Capture the light's enabled state and intensity.</summary>
public sealed class LightStateAdapter : IWorldStateAdapter
{
    public ushort SchemaId => WorldStateSchemas.Light;
    public bool CanHandle(Component component) => component is ItemLight;
    public byte[] Capture(Component component)
    {
        var l = (ItemLight)component;
        using var s = new MemoryStream(); using var w = new BinaryWriter(s);
        bool on = l.light != null && l.light.enabled;
        w.Write(on); w.Write(l.destLightIntensity); w.Write(l.poweringDown); w.Write(l.lowPower);
        return s.ToArray();
    }
    public bool HasChanged(byte[] o, byte[] n) { if (o == null || n == null || o.Length != n.Length) return true; for (var i = 0; i < o.Length; i++) if (o[i] != n[i]) return true; return false; }
    public void Apply(Component component, byte[] state)
    {
        TypedWorldState.Validate(SchemaId, state);
        var l = (ItemLight)component;
        using var r = new BinaryReader(new MemoryStream(state));
        var on = r.ReadBoolean(); var dest = r.ReadSingle(); var poweringDown = r.ReadBoolean(); var lowPower = r.ReadBoolean();
        bool changed = (l.light != null && l.light.enabled != on) || Math.Abs(l.destLightIntensity - dest) > 0.001f || l.poweringDown != poweringDown || l.lowPower != lowPower;
        // Apply the final values without simulating flicker.
        if (l.light != null && l.light.enabled != on) l.light.enabled = on;
        l.destLightIntensity = dest;
        if (l.poweringDown != poweringDown) l.poweringDown = poweringDown;
        if (l.lowPower != lowPower) l.lowPower = lowPower;
        if (changed) DarkwoodAdapterRuntime.LogMessage($"[STATE] entity={(component.gameObject != null ? component.gameObject.name : "?")} type=Light on={on} dest={dest:F1} poweringDown={poweringDown} source=Host");
    }
    public void EnterClientProxyMode(Component component) { }
    public void ExitClientProxyMode(Component component) { }
}

// Generator.drainFuel() is subscribed by turnOn even on a mirrored generator.
[HarmonyLib.HarmonyPatch(typeof(Generator), nameof(Generator.drainFuel))]
internal static class HostFuelDrainPatch
{
    private static bool Prefix() => DarkwoodAdapterRuntime.Instance?.IsClient != true;
}
