using DarkwoodMultiplayerFramework.Core;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>World entity category.</summary>
public enum WorldEntityKind
{
    Unknown = 0,
    Item,
    Inventory,
    Character,
    LootContainer,
    DroppedItem,
    Enemy,
    Door,
    Window
}

/// <summary>
/// A single entity ID binds all components of a world object.
/// </summary>
public sealed class WorldEntityBinding
{
    public EntityId Id { get; set; }
    public GameObject Root { get; set; }
    public Item Item { get; set; }
    public Inventory Inventory { get; set; }
    public Character Character { get; set; }
    public Component Primary { get; set; }
    public WorldEntityKind Kind { get; set; }

    public static WorldEntityKind InferKind(Component component)
    {
        if (component is Character) return WorldEntityKind.Enemy;
        if (component is Player) return WorldEntityKind.Character;
        if (component is Inventory inventory)
        {
            if (inventory.invType == Inventory.InvType.itemInv) return WorldEntityKind.DroppedItem;
            if (inventory.invType == Inventory.InvType.deathDrop) return WorldEntityKind.LootContainer;
            return WorldEntityKind.Inventory;
        }
        if (component is Item) return WorldEntityKind.Item;
        return WorldEntityKind.Unknown;
    }

    /// <summary>Build a persistent binding from one component.</summary>
    public static WorldEntityBinding FromComponent(EntityId id, Component component)
    {
        return new WorldEntityBinding
        {
            Id = id,
            Root = component != null ? component.gameObject : null,
            Primary = component,
            Item = component as Item,
            Inventory = component as Inventory,
            Character = component as Character,
            Kind = InferKind(component)
        };
    }
}
