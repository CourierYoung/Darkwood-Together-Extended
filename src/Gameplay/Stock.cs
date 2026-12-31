#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Only load registered items. Keep magazines, recipes and upgrades omitted by ordinary slots.
        static bool Finite(float f) => !(float.IsNaN(f) || float.IsInfinity(f));
        static string Short(BinaryReader r, int limit=100)
        {
            var s = r.ReadString();
            if(s.Length>limit) throw new InvalidDataException("Name too long");
            return s;
        }
        static int Range(int value, int min, int max) =>
            value>=min && value<=max ? value : throw new InvalidDataException("Amount out of range");
        static void WritePos(BinaryWriter w, Vector3 v){ w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        static Vector3 ReadPos(BinaryReader r)
        {
            Vector3 p = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if(!(p.sqrMagnitude<1e14f))throw new InvalidDataException("Invalid coordinates");
            return p;
        }
        static bool Nearby(int peer, Vector3 position, float radius=450) =>
            Game.Players.RemotePlayers.TryGetPosition(peer, out var other) && (other-position).sqrMagnitude <= radius*radius;
        static DarkwoodPlayerInventoryShadow Bag(int peer)
        {
            object[] args={peer,null};
            return (bool)Invoke(Game.Players,"TryGetInventory",args) ? (DarkwoodPlayerInventoryShadow)args[1] : null;
        }
        static void PushBag()
        {
            if(!Visiting || !Playing)return;
            Game.MarkContainerOrInventoryChangedEx(Player.Instance.Inventory);
            Write(Game,"nextDirtyReportAt",0f);
            Game.TickDirtyReport();
        }
        static void SerializeItem(BinaryWriter w,InvItemClass item)
        {
            if(InvItemClass.isNull(item)){w.Write("");return;}
            w.Write(item.type); w.Write(item.amount); w.Write(item.ammo); w.Write(item.durability);
            w.Write((int)item.modifierQuality); w.Write(item.isRecipe); w.Write(item.recipeFor??"");
            w.Write(item.timeDeactivated); w.Write(item.timeSeen); w.Write(item.shouldBeActive); w.Write(item.usedRecipe);
            w.Write(item.modifiers.Count);
            foreach(var m in item.modifiers)
            {
                w.Write((int)m.type); w.Write(m.strength); w.Write((int)m.strengthType); w.Write(m.isAttachment);
            }
            w.Write(item.upgrades.Count);
            foreach(var up in item.upgrades) w.Write(up.name);
        }
        static InvItemClass DeserializeItem(BinaryReader r)
        {
            var type=Short(r);
            if(type.Length==0)return null;
            var db=Singleton<ItemsDatabase>.Instance;
            if(!db.itemsDict.ContainsKey(type))throw new InvalidDataException("Unknown item");
            var item=new InvItemClass(type,1,1);
            item.amount=Range(r.ReadInt32(),item.baseClass.hasAmmo?0:1,item.baseClass.stackable? Math.Max(1,item.baseClass.maxAmount) : 1);
            item.ammo=Range(r.ReadInt32(),0,Math.Max(item.baseClass.clipSize,0)); item.durability=r.ReadSingle();
            if(!Finite(item.durability) || Math.Abs(item.durability)>1e7f)throw new InvalidDataException("Invalid durability");
            item.modifierQuality=(InvItem.ModifierQuality)r.ReadInt32();
            if(!Enum.IsDefined(typeof(InvItem.ModifierQuality),item.modifierQuality))throw new InvalidDataException("Invalid quality");
            item.isRecipe=r.ReadBoolean(); item.recipeFor=Short(r);
            item.timeDeactivated=r.ReadSingle(); item.timeSeen=r.ReadInt32(); item.shouldBeActive=r.ReadBoolean();
            item.usedRecipe=r.ReadInt32();
            if(!Finite(item.timeDeactivated))throw new InvalidDataException();
            int n=Range(r.ReadInt32(),0,16);
            for(int i=0;i<n;++i)
            {
                var m=new InvItemModifier{type=(InvItemModifier.Type)r.ReadInt32(),strength=r.ReadSingle(),
                    strengthType=(InvItemModifier.Strength)r.ReadInt32(),isAttachment=r.ReadBoolean()};
                if(!Finite(m.strength)||!Enum.IsDefined(typeof(InvItemModifier.Type),m.type)
                    || !Enum.IsDefined(typeof(InvItemModifier.Strength),m.strengthType))throw new InvalidDataException();
                item.modifiers.Add(m);
            }
            n=Range(r.ReadInt32(),0,24);
            for(int i=0;i<n;++i)
            {
                var name=Short(r);
                var up=db.getUpgrade(name);
                if(!up)throw new InvalidDataException("Unknown upgrade");
                item.upgrades.Add(up);
            }
            return item;
        }
        sealed class Shelf
        {
            public InvItemClass[] Items;
            public Shelf(Inventory inv)
            {
                Items=inv.slots.Select(s=>InvItemClass.isNull(s.invItem)?null:
                    new InvItemClass(s.invItem){ UIInvItem=null }).ToArray();
            }
            public Shelf(BinaryReader r, int max=128)
            {
                Items=new InvItemClass[Range(r.ReadInt32(),1,max)];
                for(int i=0;i<Items.Length;i++)Items[i]=DeserializeItem(r);
            }
            public IEnumerable<InvItemClass> Goods => Items.Where(i=>i!=null);
            public void Save(BinaryWriter w)
            {
                w.Write(Items.Length);
                foreach(var item in Items)SerializeItem(w,item);
            }
            public void Apply(Inventory inv)
            {
                if(!inv || inv.open || inv.invType!=Inventory.InvType.shop)
                    throw new InvalidOperationException("Update stock only when closing the trade");
                inv.clear();
                while(inv.slots.Count<Items.Length)inv.addSlot();
                if(inv.slots.Count>Items.Length)inv.slots.RemoveRange(Items.Length,inv.slots.Count-Items.Length);
                for(int i=0;i<Items.Length;i++)
                {
                    inv.slots[i].inventory=inv;
                    if(Items[i]!=null)inv.slots[i].createItem(Items[i],Items[i].amount);
                }
            }
            public bool Take(InvItemClass requested)
            {
                int left=requested.amount;
                foreach(int index in Enumerable.Range(0,Items.Length).Where(i=>Items[i]?.type==requested.type)
                    .OrderBy(i=>Math.Abs(Items[i].durability-requested.durability)))
                {
                    var item=Items[index];
                    if(!item.baseClass.stackable && (item.ammo!=requested.ammo || item.recipeFor!=requested.recipeFor &&
                          item.isRecipe || !item.upgrades.SequenceEqual(requested.upgrades)))continue;
                    int n=Math.Min(left,item.amount);
                    item.amount-=n;
                    if(item.amount==0)Items[index]=null;
                    if((left-=n)==0)return true;
                }
                return false;
            }
            public bool Put(InvItemClass source)
            {
                var add=new InvItemClass(source);
                if(add.baseClass.stackable)
                    foreach(var item in Goods.Where(i=>i.type==add.type))
                    {
                        int n=Math.Min(add.amount,item.baseClass.maxAmount-item.amount);
                        if(n<=0)continue;
                        item.durability=InvItemClass.getStackedDurability(item,add,n);
                        item.amount+=n;
                        if((add.amount-=n)==0)return true;
                    }
                int free=Array.IndexOf(Items,null);
                if(free<0)return false;
                Items[free]=add;
                return true;
            }
        }
    }
}
