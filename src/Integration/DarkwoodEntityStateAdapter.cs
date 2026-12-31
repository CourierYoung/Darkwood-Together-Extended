using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Convert between native game components and network state.
/// </summary>
public static class DarkwoodEntityStateAdapter
{
    public static EntityStateWire Capture(EntityId id, Component c, ulong rev)
    {
        var p = c.transform.position; var q = c.transform.rotation;
        float h = 0; int a = 0, b = 0; byte f = 0; string anim = ""; int frame = 0; byte kind = Kind(c);
        if (c is Character ch)
        {
            h = ch.health; f = Flags(ch.alive, ch.gameObject.activeSelf, ch.attacking, ch.walking, ch.running, ch.inBearTrap);
            if (ch.animator != null && ch.animator.CurrentClip != null) { anim = ch.animator.CurrentClip.name; frame = ch.animator.CurrentFrame; }
        }
        else if (c is Door d)
        {
            h = d.health; a = d.barricadeHealth; b = d.barricadeState; f = Flags(d.opened, d.barricaded, d.destroyed, d.blocked, d.gameObject.activeSelf);
            if (d.body != null) { p = d.body.position; q = d.body.rotation; }
        }
        else if (c is Window w)
        {
            h = w.barricadeHealth; a = w.barricadeState; f = Flags(w.barricaded, w.blocked, w.gameObject.activeSelf, false);
        }
        else if (c is Item item)
        {
            if (DarkwoodAdapterRuntime.IsFurniture(item)) b = DarkwoodAdapterRuntime.Instance?.DragHolder(item) ?? 0;
            else if (item.TryGetComponent<Feeder>(out var well) && well.isEnabled)
                b = well.Active ? 2 : 1;
            h = item.health; a = item.invItemAmount; f = Flags(item.destroyed, item.isOn, item.hasPower, item.searched, item.gameObject.activeSelf);
        }
        if ((c is Item || c is Door) && c.TryGetComponent<Padlock>(out var padlock))
            f = DarkwoodTogether.Fix.PrivateChest(padlock) ? (byte)(f & ~8) : PadlockSync.WithLock(f, padlock.locked);
        return new EntityStateWire(id.Value, id.IsPersistent, kind, p.x, p.y, p.z, q.x, q.y, q.z, q.w, h, a, b, f, anim, frame, rev);
    }

    /// <summary>Apply remote state with the caller's frozen and dead character sets.</summary>
    public static void Apply(Component c, EntityStateWire s, bool immediate, HashSet<Character> frozen, HashSet<Character> deadCharacters)
    {
        var p = new Vector3(s.X, s.Y, s.Z); var q = new Quaternion(s.Qx, s.Qy, s.Qz, s.Qw);
        if ((c is Item || c is Door) && PadlockSync.TryRead(s.Flags, out var locked) &&
            c.TryGetComponent<Padlock>(out var padlock))
            if (!DarkwoodTogether.Fix.PrivateChest(padlock)) DarkwoodAdapterRuntime.ApplyPadlockState(padlock, locked);
        if (c is Character ch)
        {
            // Authoritative death mirror: when the host reports alive 1→0, let the game
            // turn the local copy into a corpse (die2, not die(): no onDeath story trigger
            // on the client). The corpse inventory is then corrected by the host's
            // authoritative InventoryState broadcast.
            if (ch.alive && !Flag(s.Flags, 0) && !deadCharacters.Contains(ch)) { deadCharacters.Add(ch); frozen.Remove(ch); ch.enabled = true; try { ch.die2(); } catch (Exception) { ch.gameObject.SetActive(false); } if (ch.gameObject.activeSelf) ch.enabled = false; }
            if (!deadCharacters.Contains(ch) && frozen.Add(ch)) { ch.enabled = false; if (ch.AIpath != null) ch.AIpath.enabled = false; }
            ch.health = s.Health; ch.Health = s.Health; ch.alive = Flag(s.Flags, 0); ch.walking = Flag(s.Flags, 3); ch.running = Flag(s.Flags, 4); ch.attacking = Flag(s.Flags, 2); ch.inBearTrap = Flag(s.Flags, 5); ch.gameObject.SetActive(Flag(s.Flags, 1)); if (immediate) { ch.transform.position = p; ch.transform.rotation = q; }
            // Change clips only when the host animation changes. Align frames when supported.
            ApplyHostAnimation(ch, s);
        }
        else if (c is Door d)
        {
            if (d.body != null) DarkwoodTogether.Fix.ApplyLeaf(d,p,q,s.Flags,immediate); d.opened = Flag(s.Flags, 0); d.barricaded = Flag(s.Flags, 1); d.destroyed = Flag(s.Flags, 2); d.blocked = Flag(s.Flags, 3); d.health = Mathf.RoundToInt(s.Health); d.barricadeHealth = s.StateA; d.barricadeState = s.StateB;  d.gameObject.SetActive(Flag(s.Flags, 4));
        }
        else if (c is Window w)
        {
            w.barricaded = Flag(s.Flags, 0); w.blocked = Flag(s.Flags, 1); w.barricadeHealth = Mathf.RoundToInt(s.Health); w.barricadeState = s.StateA; w.gameObject.SetActive(Flag(s.Flags, 2));
        }
        else if (c is Item item)
        {
            var oldPower = item.hasPower; var oldOn = item.isOn; var oldDestroyed = item.destroyed;
            item.destroyed = Flag(s.Flags, 0); item.health = Mathf.RoundToInt(s.Health); item.invItemAmount = s.StateA; item.hasPower = Flag(s.Flags, 2); if (item.searched != Flag(s.Flags, 3) && (!item.TryGetComponent<Padlock>(out var personalLock) || !DarkwoodTogether.Fix.PrivateChest(personalLock))) item.searched = Flag(s.Flags, 3);
            // Assign the desired power state to avoid toggling it on each update.
            item.isOn = Flag(s.Flags, 1);
            if (DarkwoodAdapterRuntime.IsFurniture(item))
            {
                // Losing a simultaneous grab must release the local hinge before
                // moving the body. An echo must never fight our own physics.
                if (item.beingDragged && (item.destroyed || !Flag(s.Flags, 4) ||
                    (s.StateB != 0 && s.StateB != DarkwoodAdapterRuntime.Instance?.LocalPeerId + 1)))
                    item.stopDragging(force: true);
                if (DarkwoodAdapterRuntime.Instance?.AcceptFurniturePose(item,s.StateB,immediate) ?? !item.beingDragged) MoveFurniture(item, p, q);
            }
            else if (immediate) item.transform.SetPositionAndRotation(p, q);
            // A guest joining after the construction event also needs the
            // usable well. Never replay the builder's ingredient consumption.
            if (!item.draggable && s.StateB > 0 && item.TryGetComponent<Feeder>(out var well))
            {
                if (!well.isEnabled) well.enable();
                if (s.StateB == 1 && well.Active) well.makeInactive();
                else if (s.StateB == 2 && !well.Active) well.makeActive();
            }
            item.gameObject.SetActive(Flag(s.Flags, 4));
            // Compare supplied power and switch state with the actual light.
            if ((item.hasPower != oldPower || item.isOn != oldOn) && IsLikelyLamp(item.name))
            {
                bool lightEnabled = false;
                try { var il = item.GetComponentInChildren<ItemLight>(true); lightEnabled = il != null && il.light != null && il.light.enabled; } catch (Exception) { }
                DarkwoodAdapterRuntime.LogMessage($"[LAMP-APPLY] {item.name} hasPower {oldPower}→{item.hasPower} isOn {oldOn}→{item.isOn} destroyed {oldDestroyed}→{item.destroyed} itemLightEnabled={lightEnabled}");
            }
        }
    }

    public static InventoryStateMessage CaptureInventory(EntityId id, Inventory inventory, ulong rev)
    {
        var slots = DarkwoodInventoryAdapter.Capture(inventory);
        var wire = new InventorySlotWire[slots.Length];
        for (var i = 0; i < slots.Length; i++) wire[i] = new InventorySlotWire(slots[i].Type, slots[i].Amount, slots[i].Durability, slots[i].Quality, slots[i].Recipe, slots[i].Equipment);
        var p = inventory.transform.position;
        return new InventoryStateMessage(id.Value, id.IsPersistent, rev, inventory.name, p.x, p.y, p.z, (int)inventory.invType, wire);
    }

    public static DarkwoodInventorySlot[] ToDarkwoodSlots(InventorySlotWire[] slots)
    {
        var result = new DarkwoodInventorySlot[slots.Length];
        for (var i = 0; i < slots.Length; i++) { var s = slots[i]; result[i] = new DarkwoodInventorySlot { Type = s.Type, Amount = s.Amount, Durability = s.Durability, Quality = s.Quality, Recipe = s.Recipe, Equipment = s.Equipment }; }
        return result;
    }

    public static bool IsShared(Inventory inventory) => inventory.invType == Inventory.InvType.itemInv || inventory.invType == Inventory.InvType.deathDrop;

    public static bool SlotsEqual(InventorySlotWire[] a, InventorySlotWire[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) if (a[i].Type != b[i].Type || a[i].Amount != b[i].Amount || Math.Abs(a[i].Durability - b[i].Durability) > .001f || a[i].Quality != b[i].Quality || a[i].Recipe != b[i].Recipe || !a[i].Equipment.SameAs(b[i].Equipment)) return false;
        return true;
    }

    /// <summary>Follow the host's animation without restarting an unchanged clip.
    /// Frame matching is optional when the animation API lacks support.</summary>
    private static void ApplyHostAnimation(Character ch, EntityStateWire s)
    {
        if (ch.animator == null || string.IsNullOrEmpty(s.Animation)) return;
        try
        {
            var clipName = ch.animator.CurrentClip?.name;
            if (!string.Equals(s.Animation, clipName, StringComparison.Ordinal))
            {
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                var play = ch.animator.GetType().GetMethod("Play", flags, null, new[] { typeof(string) }, null);
                if (play != null) play.Invoke(ch.animator, new object[] { s.Animation });
                else
                {
                    var playAny = ch.animator.GetType().GetMethod("Play", flags);
                    if (playAny != null) playAny.Invoke(ch.animator, new object[] { s.Animation });
                }
            }
            if (s.Frame >= 0)
            {
                var frameProp = ch.animator.GetType().GetProperty("CurrentFrame");
                if (frameProp != null)
                {
                    var current = (int)frameProp.GetValue(ch.animator);
                    if (current != s.Frame) frameProp.SetValue(ch.animator, s.Frame);
                }
            }
        }
        catch (Exception) { /* Leave the current state intact if tk2d cannot play the clip. */ }
    }

    public static byte Kind(Component c) => c is Character ? (byte)1 : c is Door ? (byte)2 : c is Window ? (byte)3 : c is Item ? (byte)4 : c is Inventory ? (byte)5 : (byte)0;
    internal static void MoveFurniture(Item item, Vector3 position, Quaternion rotation)
    {
        if (item.TryGetComponent<Rigidbody>(out var body))
        {
            if (!body.isKinematic)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }
            body.position = position;
            body.rotation = rotation;
        }
        item.transform.SetPositionAndRotation(position, rotation);
    }

    private static bool IsLikelyLamp(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        name = name.ToLowerInvariant();
        return name.Contains("lamp") || name.Contains("bulb") || name.Contains("light") || name.Contains("lantern");
    }
    public static byte Flags(bool a, bool b, bool c, bool d, bool e = false, bool f = false) => (byte)((a ? 1 : 0) | (b ? 2 : 0) | (c ? 4 : 0) | (d ? 8 : 0) | (e ? 16 : 0) | (f ? 32 : 0));
    public static bool Flag(byte f, int bit) => (f & (1 << bit)) != 0;
}
