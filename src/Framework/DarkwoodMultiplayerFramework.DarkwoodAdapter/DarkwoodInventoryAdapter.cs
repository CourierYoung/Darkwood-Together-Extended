using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed class DarkwoodInventorySlot
{
    public EquipmentState Equipment;
    public string Type = string.Empty; public int Amount; public float Durability; public int Quality; public bool Recipe;
}

public static class DarkwoodInventoryAdapter
{
    // The magazine, recipe target and installed upgrades belong to the item.
    // Never use a stack quantity as a substitute for the number of rounds.
    internal static EquipmentState Equipment(InvItemClass item)
    {
        string[]? upgrades = null;
        EquipmentState.Modifier[]? modifiers = null;
        if (item.upgrades != null && item.upgrades.Count > 0)
        {
            upgrades = new string[item.upgrades.Count];
            for (int i = 0; i < upgrades.Length; i++) upgrades[i] = item.upgrades[i].name;
        }
        if (item.modifiers != null && item.modifiers.Count > 0)
        {
            modifiers = new EquipmentState.Modifier[item.modifiers.Count];
            for (int i = 0; i < modifiers.Length; i++)
            {
                var m = item.modifiers[i];
                modifiers[i] = new EquipmentState.Modifier((int)m.type, (int)m.strengthType, m.strength, m.isAttachment);
            }
        }
        return new EquipmentState(item.baseClass.hasAmmo ? Math.Max(0,item.ammo) : 0,
            item.isRecipe ? item.recipeFor : null, item.usedRecipe, upgrades, modifiers);
    }

    private static void ApplyEquipment(InvItemClass item, EquipmentState equipment)
    {
        if (item.baseClass.hasAmmo)
            item.ammo = Math.Max(0, Math.Min(equipment.Ammo, item.baseClass.clipSize));
        if (item.isRecipe && !string.IsNullOrEmpty(equipment.RecipeFor)) item.recipeFor = equipment.RecipeFor;
        item.usedRecipe = equipment.UsedRecipe;
        item.upgrades.Clear();
        if (equipment.Upgrades != null)
        {
            var db = Singleton<ItemsDatabase>.Instance;
            foreach (var name in equipment.Upgrades)
            {
                var upgrade = db.getUpgrade(name);
                if (!upgrade) throw new System.IO.InvalidDataException("Unknown upgrade.");
                item.upgrades.Add(upgrade);
            }
        }
        item.modifiers.Clear();
        if (equipment.Modifiers != null)
        {
            foreach (var m in equipment.Modifiers)
            {
                if (!Enum.IsDefined(typeof(InvItemModifier.Type), (InvItemModifier.Type)m.Type) ||
                    !Enum.IsDefined(typeof(InvItemModifier.Strength), (InvItemModifier.Strength)m.StrengthType))
                    throw new System.IO.InvalidDataException("Unknown item modifier.");
                item.modifiers.Add(new InvItemModifier
                {
                    type = (InvItemModifier.Type)m.Type, strength = m.Strength,
                    strengthType = (InvItemModifier.Strength)m.StrengthType, isAttachment = m.Attachment
                });
            }
        }
    }

    // The string constructor uses a durability fraction. Network slots carry points.
    internal static InvItemClass Restore(string type, float points, int amount, InvItem.ModifierQuality quality,
        bool recipe, EquipmentState equipment)
    {
        var item = new InvItemClass(type, 1f, amount, quality, recipe);
        item.durability = points;
        ApplyEquipment(item, equipment);
        return item;
    }

    public static DarkwoodInventorySlot[] Capture(Inventory inventory)
    {
        if (inventory == null || inventory.slots == null) return Array.Empty<DarkwoodInventorySlot>();
        var result = new List<DarkwoodInventorySlot>(inventory.slots.Count);
        foreach (var slot in inventory.slots)
        {
            var item = slot?.invItem;
            // An emptied vanilla slot can retain modifierQuality on its item
            // object. Use the same empty representation as the transaction sender.
            result.Add(item == null || InvItemClass.isNull(item) ? new DarkwoodInventorySlot() : new DarkwoodInventorySlot { Type = item.type ?? string.Empty, Amount = item.amount, Durability = item.durability, Quality = (int)item.modifierQuality, Recipe = item.isRecipe, Equipment = Equipment(item) });
        }
        return result.ToArray();
    }
    public static void Apply(Inventory inventory, DarkwoodInventorySlot[] slots)
    {
        if (inventory == null || inventory.slots == null || slots == null) return;
        while (inventory.slots.Count < slots.Length) inventory.addSlot();
        for (var i = 0; i < inventory.slots.Count; i++)
        {
            var target = i < slots.Length ? slots[i] : new DarkwoodInventorySlot(); var slot = inventory.slots[i]; if (slot == null) continue;
            if (string.IsNullOrEmpty(target.Type)) { if (slot.invItem != null) slot.removeItem(); continue; }
            if (InvItemClass.isNull(slot.invItem) || slot.invItem.type != target.Type ||
                slot.invItem.isRecipe != target.Recipe || (int)slot.invItem.modifierQuality != target.Quality)
            {
                // createItem spawns another icon without removing the old one.
                // Retire it through vanilla before replacing a populated slot.
                if (!InvItemClass.isNull(slot.invItem)) slot.removeItem();
                slot.createItem(DarkwoodInventoryAdapter.Restore(target.Type, target.Durability, Math.Max(1, target.Amount), (InvItem.ModifierQuality)target.Quality, target.Recipe, target.Equipment));
            }
            else { slot.invItem.amount = Math.Max(1, target.Amount); slot.invItem.durability = target.Durability; slot.invItem.modifierQuality = (InvItem.ModifierQuality)target.Quality; slot.invItem.isRecipe = target.Recipe;
                if (!Equipment(slot.invItem).SameAs(target.Equipment)) ApplyEquipment(slot.invItem, target.Equipment);
                slot.invItem.refresh(); }
        }
        // refreshItems is a gameplay tick that drains active items.
        if (inventory.open) inventory.refresh();
    }
    /// <summary>Remove an unconfirmed withdrawal after a container revision conflict.</summary>
    public static void RemoveFromPlayerInventory(string type,int amount)
    {
        var player=Player.Instance;
        if(player==null||string.IsNullOrEmpty(type)||amount<=0)return;
        var inventory=player.GetComponent<Inventory>();
        if(inventory==null||inventory.slots==null)return;
        var remaining=amount;
        for(var i=0;i<inventory.slots.Count&&remaining>0;i++)
        {
            var slot=inventory.slots[i];
            if(slot==null||slot.invItem==null||slot.invItem.type!=type)continue;
            var take=Math.Min(remaining,slot.invItem.amount);
            slot.invItem.amount-=take;remaining-=take;
            if(slot.invItem.amount<=0)slot.removeItem();else slot.invItem.refresh();
        }
        inventory.refreshItems();
    }
}
