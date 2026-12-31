// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// A clip ("Fire1", "Aim", "Idle"...) is only meaningful inside its library.
// Keep the pose format and send a small fixed identifier, never a resource path.
internal static class PeerMotion
{
    // Append only. Only these original resources may be selected by the sender.
    static readonly string[] Names = {
        "AntagonistAct1AxeAnims", "AntagonistAct1BottleAnims", "AntagonistAct1ConsumableAnims",
        "AntagonistAct1CutscenesAnims", "AntagonistAct1MatchesAnims", "AntagonistAct1MolotovAnims",
        "AntagonistAct1NoneAnims", "AntagonistAct1TorchAnims", "AntagonistAct2Lv2Anims",
        "AntagonistAct2Lv3Anims", "AntagonistAct2Lv4Anims", "AntagonistAct2Lv4_B_Anims",
        "PlayerAssaultRifleAnims", "PlayerAxeAnims", "PlayerBandagesAnims",
        "PlayerBottleAnims", "PlayerConsumableAnims", "PlayerCutscenesAnims",
        "PlayerEpilogueAnims", "PlayerFlareAnims", "PlayerFlashlightAnims",
        "PlayerGasolineAnims", "PlayerHammerAnims", "PlayerKnifeAnims",
        "PlayerMatchesAnims", "PlayerMolotovAnims", "PlayerNakedFlamethrowerAnims",
        "PlayerNakedNoneAnims", "PlayerNoneAnims", "PlayerPistolAnims",
        "PlayerPitchforkAnims", "PlayerPlankAnims", "PlayerRifleAnims",
        "PlayerShotgunAnims", "PlayerShotgunPumpAnims", "PlayerShovelAnims",
        "PlayerSickleAnims", "PlayerStickAnims", "PlayerTorchAnims",
    };
    static readonly tk2dSpriteAnimation[] Cache=new tk2dSpriteAnimation[Names.Length];

    internal static string Encode(tk2dSpriteAnimator animator,string clip)
    {
        var lib=animator.Library;
        if(!lib || string.IsNullOrEmpty(clip))return clip;
        int index=Array.IndexOf(Names,lib.name);
        if(index<0)return clip;
        return "~"+(char)('A'+index)+clip;
    }

    internal static bool Select(tk2dSpriteAnimator animator,ref string clip)
    {
        if(clip[0]!='~')return true;
        if(clip.Length<3)return false;
        int index=clip[1]-'A';
        if(index<0 || index>=Names.Length)return false;
        clip=clip.Substring(2);
        var lib=animator.Library;
        if(!lib || lib.name!=Names[index])
        {
            lib=Cache[index];
            if(!lib)lib=Cache[index]=Resources.Load(Names[index],typeof(tk2dSpriteAnimation)) as tk2dSpriteAnimation;
        }
        if(!lib || lib.GetClipByName(clip)==null)return false;
        if(animator.Library!=lib)animator.Library=lib;
        return true;
    }
}
