using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>Host-owned, slot-exact inventory model for a remote player.</summary>
public sealed class DarkwoodPlayerInventoryShadow
{
    public readonly struct Item
    {
        public Item(string type,int amount,float durability,int quality,bool recipe,int maxAmount,bool stackable, EquipmentState equipment = default)
        {Equipment=equipment;Type=type;Amount=amount;Durability=durability;Quality=quality;Recipe=recipe;MaxAmount=maxAmount;Stackable=stackable;}
        public EquipmentState Equipment {get;}
        public string Type {get;} public int Amount {get;} public float Durability {get;} public int Quality {get;} public bool Recipe {get;} public int MaxAmount {get;} public bool Stackable {get;}
    }
    internal sealed class Slot { public EquipmentState Equipment; public string Type=string.Empty; public int Amount; public float Durability; public int Quality; public bool Recipe; public int MaxAmount=1; public bool Stackable; }
    private readonly List<Slot> backpack=new List<Slot>();
    private readonly List<Slot> hotbar=new List<Slot>();

    public static DarkwoodPlayerInventoryShadow FromRecord(GuestProfileRecord record, Action<string>? warn = null)
    {
        var shadow = new DarkwoodPlayerInventoryShadow();
        Restore(record.Backpack, shadow.backpack, warn);
        Restore(record.Hotbar, shadow.hotbar, warn);
        return shadow;
    }

    /// <summary>Grants config starter items. Invalid or unknown item types are skipped with a warning.</summary>
    public void AddStarterKit(IReadOnlyList<GuestStarterEntry>? kit, Action<string>? warn = null)
    {
        if (kit == null) return;
        foreach (var entry in kit)
        {
            try
            {
                var item = new InvItemClass(entry.Type, 1f, entry.Amount, (InvItem.ModifierQuality)0, false);
                if (item == null || item.baseClass == null) throw new InvalidOperationException("Unknown item type");
                if (!CanAdd(item)) { warn?.Invoke($"Starting inventory full. Skipping {entry.Type}"); continue; }
                Add(item);
            }
            catch (Exception error) { warn?.Invoke($"Invalid starting equipment. Skipping {entry.Type}: " + error.Message); }
        }
    }

    private static void Restore(InventorySlotWire[] wire, List<Slot> destination, Action<string>? warn)
    {
        foreach (var s in wire)
        {
            if (string.IsNullOrEmpty(s.Type) || s.Amount <= 0) { destination.Add(new Slot()); continue; }
            try
            {
                var item = DarkwoodInventoryAdapter.Restore(s.Type, s.Durability, s.Amount, (InvItem.ModifierQuality)s.Quality, s.Recipe, s.Equipment);
                var baseClass = item?.baseClass;
                if (baseClass == null) throw new InvalidOperationException("Unknown item type");
                destination.Add(new Slot { Type = s.Type, Amount = s.Amount, Durability = s.Durability, Quality = s.Quality, Recipe = s.Recipe, Equipment = DarkwoodInventoryAdapter.Equipment(item!), MaxAmount = Math.Max(1, baseClass.maxAmount), Stackable = baseClass.stackable });
            }
            catch (Exception error)
            {
                warn?.Invoke($"Skipping unrestorable item {s.Type}: " + error.Message);
                destination.Add(new Slot());
            }
        }
    }

    public bool CanAdd(InvItemClass source)
    {
        // The host's inventory mirror may lack slots that the client has already unlocked.
        return !InvItemClass.isNull(source)&&source.amount>0&&source.baseClass!=null;
    }

    public void Add(InvItemClass source)
    {
        if(!CanAdd(source)||source.baseClass==null)throw new InvalidOperationException("Remote inventory has no capacity.");var remaining=source.amount;
        if(source.baseClass.stackable)foreach(var slot in AllSlots())if(slot.Type==source.type&&slot.Stackable&&slot.Amount<slot.MaxAmount){var add=Math.Min(remaining,slot.MaxAmount-slot.Amount);slot.Durability=InvItemClass.getStackedDurability(ToItemClass(slot),source,add);slot.Amount+=add;remaining-=add;if(remaining==0)return;}
        foreach(var slot in AllSlots())if(string.IsNullOrEmpty(slot.Type)){slot.Type=source.type;slot.Stackable=source.baseClass.stackable;slot.MaxAmount=Math.Max(1,source.baseClass.maxAmount);slot.Amount=source.baseClass.stackable?Math.Min(remaining,slot.MaxAmount):1;slot.Durability=source.durability;slot.Quality=(int)source.modifierQuality;slot.Recipe=source.isRecipe;slot.Equipment=DarkwoodInventoryAdapter.Equipment(source);remaining-=slot.Amount;if(remaining==0)return;}
        // Add empty slots when the reported capacity permits.
        while(remaining>0)
        {
            var slot=new Slot();backpack.Add(slot);
            slot.Type=source.type;slot.Stackable=source.baseClass.stackable;slot.MaxAmount=Math.Max(1,source.baseClass.maxAmount);slot.Amount=source.baseClass.stackable?Math.Min(remaining,slot.MaxAmount):1;slot.Durability=source.durability;slot.Quality=(int)source.modifierQuality;slot.Recipe=source.isRecipe;slot.Equipment=DarkwoodInventoryAdapter.Equipment(source);remaining-=slot.Amount;
        }
    }

    public bool TryPeek(bool fromHotbar,int slotIndex,int requestedAmount,out Item item)
    {
        var source=fromHotbar?hotbar:backpack;
        if(slotIndex<0||slotIndex>=source.Count||string.IsNullOrEmpty(source[slotIndex].Type)||source[slotIndex].Amount<=0){item=default;return false;}
        var slot=source[slotIndex];var amount=requestedAmount<0?slot.Amount:Math.Min(Math.Max(1,requestedAmount),slot.Amount);
        item=new Item(slot.Type,amount,slot.Durability,slot.Quality,slot.Recipe,slot.MaxAmount,slot.Stackable,slot.Equipment);return true;
    }

    public bool Remove(bool fromHotbar,int slotIndex,int amount)
    {
        var source=fromHotbar?hotbar:backpack;
        if(slotIndex<0||slotIndex>=source.Count||amount<=0||source[slotIndex].Amount<amount)return false;
        var slot=source[slotIndex];slot.Amount-=amount;if(slot.Amount==0)Clear(slot);
        Touch(); // Bump the revision to reject stale updates.
        return true;
    }

    public enum HeldPlaceResult : byte { Placed, Stacked, Occupied, Invalid }
    /// <summary>Last reported backpack and hotbar capacities.</summary>
    public int BackpackCapacity;
    public int HotbarCapacity;
    /// <summary>Current slot count for diagnostics.</summary>
    public int BackpackCountOut => backpack.Count;
    public int HotbarCountOut => hotbar.Count;
    /// <summary>Require a layout matching the client's inventory before handling items.</summary>
    public bool TopologyReady;
    /// <summary>Advance the revision whenever the host changes the mirror.</summary>
    public int Revision;
    internal void Touch()=>Revision++;
    /// <summary>Place, merge or swap according to the destination slot.</summary>
    public HeldPlaceResult PlaceAt(bool fromHotbar,int slotIndex,InvItemClass source)
    {
        var capacity = fromHotbar ? HotbarCapacity : BackpackCapacity;
        if(source==null||InvItemClass.isNull(source)||source.baseClass==null)return HeldPlaceResult.Invalid;
        if(capacity>0&&(slotIndex<0||slotIndex>=capacity))return HeldPlaceResult.Invalid;
        var targetList = fromHotbar ? hotbar : backpack;
        var count = targetList.Count;
        // Respect reported capacity even if a request supplies a larger index.
        var limit = capacity>0?capacity:count;
        if(slotIndex<0)return HeldPlaceResult.Invalid;
        if(slotIndex>=limit)return HeldPlaceResult.Invalid;
        while (targetList.Count <= slotIndex) targetList.Add(new Slot());
        var slot=targetList[slotIndex];
        if(string.IsNullOrEmpty(slot.Type))
        {
            slot.Type=source.type;slot.Stackable=source.baseClass.stackable;slot.MaxAmount=Math.Max(1,source.baseClass.maxAmount);
            slot.Amount=source.baseClass.stackable?Math.Min(source.amount,slot.MaxAmount):1;slot.Durability=source.durability;slot.Quality=(int)source.modifierQuality;slot.Recipe=source.isRecipe;slot.Equipment=DarkwoodInventoryAdapter.Equipment(source);
            Touch(); // P0-Authority-Drift
            return HeldPlaceResult.Placed;
        }
        if(slot.Stackable&&slot.Type==source.type&&slot.Amount<slot.MaxAmount)
        {
            // Reject partial transfers that would lose the held remainder.
            var space=slot.MaxAmount-slot.Amount;
            if(source.amount>space)return HeldPlaceResult.Occupied;
            slot.Durability=InvItemClass.getStackedDurability(ToItemClass(slot),source,source.amount);
            slot.Amount+=source.amount;
            Touch(); // P0-Authority-Drift
            return HeldPlaceResult.Stacked;
        }
        return HeldPlaceResult.Occupied;
    }

    /// <summary>Before bootstrap, update capacity only and preserve profile contents.</summary>
    public void RefreshTopology(int backpackCapacity, int hotbarCapacity)
    {
        BackpackCapacity = backpackCapacity;
        HotbarCapacity = hotbarCapacity;
        if (BackpackCapacity > 0 || HotbarCapacity > 0) TopologyReady = true;
        Touch();
    }

    /// <summary>Rebuild from all reported slots, including empty ones, after local crafting or looting.</summary>
    public void Rebuild(InventorySlotWire[] backpackWire, InventorySlotWire[] hotbarWire, Action<string>? warn = null)
    {
        backpack.Clear();
        hotbar.Clear();
        BackpackCapacity = backpackWire?.Length ?? 0;
        HotbarCapacity = hotbarWire?.Length ?? 0;
        Restore(backpackWire, backpack, warn);
        Restore(hotbarWire, hotbar, warn);
        TopologyReady = BackpackCapacity > 0 || HotbarCapacity > 0;
        Touch(); // Rebuilding also advances the revision.
    }

    /// <summary>Drains weapon durability after an accepted attack. A weapon reduced to zero breaks and is removed. Returns the remaining durability, or -1 when the slot is invalid.</summary>
    public float DrainDurability(bool fromHotbar,int slotIndex,float amount)
    {
        var source=fromHotbar?hotbar:backpack;
        if(slotIndex<0||slotIndex>=source.Count||amount<0||source[slotIndex].Amount<=0)return -1f;
        var slot=source[slotIndex];
        slot.Durability-=amount;
        if(slot.Durability<=0f){Clear(slot);return 0f;}
        return slot.Durability;
    }

    public bool CanSwap(bool fromHotbar,int slotIndex,Item expectedSource)
    {
        var source=fromHotbar?hotbar:backpack;
        if(slotIndex<0||slotIndex>=source.Count)return false;
        var slot=source[slotIndex];
        return slot.Type==expectedSource.Type&&slot.Amount==expectedSource.Amount&&slot.Quality==expectedSource.Quality&&slot.Recipe==expectedSource.Recipe&&slot.Equipment.SameAs(expectedSource.Equipment);
    }

    public void Swap(bool fromHotbar,int slotIndex,Item replacement)
    {
        var source=fromHotbar?hotbar:backpack;
        if(slotIndex<0||slotIndex>=source.Count)throw new InvalidOperationException("Remote inventory source slot is invalid.");
        var slot=source[slotIndex];slot.Type=replacement.Type;slot.Amount=replacement.Amount;slot.Durability=replacement.Durability;slot.Quality=replacement.Quality;slot.Recipe=replacement.Recipe;slot.MaxAmount=Math.Max(1,replacement.MaxAmount);slot.Stackable=replacement.Stackable;slot.Equipment=replacement.Equipment;
    }

    /// <summary>Transfer a world drop directly to the backpack.</summary>
    public bool CanFit(InvItemClass source)
    {
        if(source==null||InvItemClass.isNull(source)||source.baseClass==null||source.amount<=0)return false;
        var remaining=source.amount;
        foreach(var s in AllSlots())
        {
            if(remaining<=0)break;
            if(s.Stackable&&s.Type==source.type&&s.Amount>0&&s.Amount<s.MaxAmount)remaining-=s.MaxAmount-s.Amount;
            else if(s.Amount<=0)remaining=0;
        }
        return remaining<=0;
    }
    public bool AddItem(InvItemClass source)
    {
        if(source==null||InvItemClass.isNull(source)||source.baseClass==null||source.amount<=0)return false;
        var remaining=source.amount;
        foreach(var s in AllSlots())
        {
            if(remaining<=0)break;
            if(s.Stackable&&s.Type==source.type&&s.Amount>0&&s.Amount<s.MaxAmount){var add=Math.Min(remaining,s.MaxAmount-s.Amount);s.Amount+=add;remaining-=add;}
        }
        if(remaining>0)foreach(var s in AllSlots())
        {
            if(remaining<=0)break;
            if(s.Amount<=0)
            {
                s.Type=source.type;s.Stackable=source.baseClass.stackable;s.MaxAmount=Math.Max(1,source.baseClass.maxAmount);
                s.Amount=source.baseClass.stackable?Math.Min(remaining,s.MaxAmount):1;
                s.Durability=source.durability;s.Quality=(int)source.modifierQuality;s.Recipe=source.isRecipe;s.Equipment=DarkwoodInventoryAdapter.Equipment(source);
                remaining-=s.Amount;
            }
        }
        if(remaining>0)return false;
        Touch(); // A pickup changes the authoritative inventory.
        return true;
    }

    public PlayerInventoryStatePayload CaptureState(int playerId=0)=>new PlayerInventoryStatePayload(ToWire(backpack),ToWire(hotbar),Revision,playerId);

    private IEnumerable<Slot> AllSlots(){foreach(var slot in backpack)yield return slot;foreach(var slot in hotbar)yield return slot;}
    private static InvItemClass ToItemClass(Slot slot)=>DarkwoodInventoryAdapter.Restore(slot.Type,slot.Durability,slot.Amount,(InvItem.ModifierQuality)slot.Quality,slot.Recipe,slot.Equipment);
    private static void Clear(Slot slot){slot.Type=string.Empty;slot.Amount=0;slot.Durability=0;slot.Quality=0;slot.Recipe=false;slot.MaxAmount=1;slot.Stackable=false;slot.Equipment=default;}
    internal static InventorySlotWire[] ToWire(List<Slot> source){var result=new InventorySlotWire[source.Count];for(var i=0;i<source.Count;i++){var s=source[i];result[i]=new InventorySlotWire(s.Type,s.Amount,s.Durability,s.Quality,s.Recipe,s.Equipment);}return result;}
}
