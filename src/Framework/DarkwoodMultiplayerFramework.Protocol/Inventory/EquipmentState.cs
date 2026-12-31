// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;

namespace DarkwoodMultiplayerFramework.Protocol;

// A firearm occupies one slot even with an empty magazine. A stack count
// cannot describe its rounds or the upgrades installed on a particular tool.
public readonly struct EquipmentState
{
    public readonly struct Modifier
    {
        public readonly int Type, StrengthType;
        public readonly float Strength;
        public readonly bool Attachment;

        public Modifier(int type, int strengthType, float strength, bool attachment)
        {
            Type = type;
            StrengthType = strengthType;
            Strength = strength;
            Attachment = attachment;
        }
    }

    public readonly int Ammo, UsedRecipe;
    public readonly string? RecipeFor;
    public readonly string[]? Upgrades;
    public readonly Modifier[]? Modifiers;

    public EquipmentState(int ammo, string? recipeFor = null, int usedRecipe = 0,
        string[]? upgrades = null, Modifier[]? modifiers = null)
    {
        Ammo = ammo;
        UsedRecipe = usedRecipe;
        RecipeFor = string.IsNullOrEmpty(recipeFor) ? null : recipeFor;
        Upgrades = upgrades;
        Modifiers = modifiers;
    }

    public bool SameAs(EquipmentState other)
    {
        if (Ammo != other.Ammo || RecipeFor != other.RecipeFor || UsedRecipe != other.UsedRecipe)
            return false;
        var upgrades = Upgrades ?? Array.Empty<string>();
        var theirs = other.Upgrades ?? Array.Empty<string>();
        if (upgrades.Length != theirs.Length) return false;
        for (int i = 0; i < upgrades.Length; i++)
            if (upgrades[i] != theirs[i]) return false;
        var mods = Modifiers ?? Array.Empty<Modifier>();
        var others = other.Modifiers ?? Array.Empty<Modifier>();
        if (mods.Length != others.Length) return false;
        for (int i = 0; i < mods.Length; i++)
        {
            var a = mods[i];
            var b = others[i];
            if (a.Type != b.Type || a.StrengthType != b.StrengthType ||
                a.Strength != b.Strength || a.Attachment != b.Attachment) return false;
        }
        return true;
    }
}
