// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        internal enum EnemyGroup { All, Animals, Mutants, People, Traders, Other }

        internal static string GroupTitle(EnemyGroup group)
        {
            switch(group)
            {
                case EnemyGroup.Animals: return Fix.Translate("Animals");
                case EnemyGroup.Mutants: return Fix.Translate("Mutants");
                case EnemyGroup.People: return Fix.Translate("Humans");
                case EnemyGroup.Traders: return Fix.Translate("Merchants");
                case EnemyGroup.Other: return Fix.Translate("Other creatures");
                default: return Fix.Translate("Global multipliers");
            }
        }

        internal sealed class EnemyKind
        {
            internal readonly EnemyGroup Group;
            internal readonly string Key, Label;
            internal EnemyKind(EnemyGroup group, string id=null, string label=null)
            {
                Group=group; Key=id==null ? group.ToString() : group+"/"+id;
                Label=label;
            }
            internal bool IsKind => Label!=null;
            internal string Title => Label ?? GroupTitle(Group);
        }
        static readonly Dictionary<string,EnemyKind> enemyKinds=new Dictionary<string,EnemyKind>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string,int> enemyRates=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        static ConfigEntry<string> savedRates;
        static readonly Regex copySuffix=new Regex(@"(?:\s*\(Clone\)|\s+\(\d+\))+$",RegexOptions.IgnoreCase);
        static readonly Regex camelWord=new Regex(@"(?<=[a-z])(?=[A-Z])");
        static readonly Regex spacesInName=new Regex(@"[\s_]+");

        internal static void InstallDifficulty(ConfigFile cfg)
        {
            savedRates=cfg.Bind("Hosting","EnemyDifficulty","{}",
                "Host settings. Health and damage are independent percentages. A missing entry inherits its parent.");
            try
            {
                var settings=JsonConvert.DeserializeObject<Dictionary<string,int>>(savedRates.Value);
                if(settings!=null) foreach(var r in settings)
                    if(r.Value>=25 && r.Value<=500 && r.Value%25==0) enemyRates[r.Key]=r.Value;
            }
            catch(JsonException) { Log.LogWarning("Could not read enemy difficulty. Using default values."); }
            InstallEnemyHooks();
        }

        static EnemyKind ClassifyEnemy(Character c)
        {
            if(!c || c.fakeCharacter || c.dummy || c.GetComponent<Player>()) return null;
            var npc=c.npc ? c.npc : c.GetComponent<NPC>();
            if(npc && npc.isItem) return null;
            string objName=copySuffix.Replace(c.gameObject.name.Trim(),"");
            bool wolf=objName.Equals("Wolf",StringComparison.OrdinalIgnoreCase) ||
                objName.Equals("Wolfman_att",StringComparison.OrdinalIgnoreCase) ||
                objName.Equals("Wolfman",StringComparison.OrdinalIgnoreCase) ||
                (npc && (string.Equals(npc.name,"Wolf",StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(npc.name,"Wolfman",StringComparison.OrdinalIgnoreCase)));
            bool attacks=c.enemyTypes!=null && c.attacksFaction(Faction.player);
            bool fights=c.damagesAroundMe || c.hasRangedAttack || (c.attacks!=null && c.attacks.Count>0)
                || (c.sensorTypes!=null && c.sensorTypes.Count>0);
            if(!wolf && !attacks && !c.flier && !(fights && (c.damagesAroundMe || c.aggressiveness==Aggressiveness.attackOnSight ||
                c.aggressiveness==Aggressiveness.defensive || c.aggressiveness==Aggressiveness.stalker ||
                (npc && npc.trader)))) return null;
            EnemyGroup group;
            if(wolf || (npc && npc.trader)) group=EnemyGroup.Traders;
            else switch(c.faction)
            {
                case Faction.animalAggressive:case Faction.animalPassive:group=EnemyGroup.Animals;break;
                case Faction.mutant:group=EnemyGroup.Mutants;break;
                case Faction.army:case Faction.villagerNeutral:case Faction.villagerPsycho:group=EnemyGroup.People;break;
                default:group=EnemyGroup.Other;break;
            }
            string name=wolf ? "Wolfman" : (npc && !string.IsNullOrWhiteSpace(npc.name) ? npc.name : objName);
            if(!npc && !wolf && c.saveableObject && !string.IsNullOrWhiteSpace(c.saveableObject.prefabName))
                name=c.saveableObject.prefabName;
            name=copySuffix.Replace(name.Substring(name.LastIndexOf('/')+1).Trim(),"");
            if(name.Length==0)name=objName;
            string key=group+"/"+name;
            if(!enemyKinds.TryGetValue(key,out var kind))
            {
                var label=spacesInName.Replace(camelWord.Replace(name," ")," ").Trim();
                if(label.Length>0) label=char.ToUpperInvariant(label[0])+label.Substring(1);
                kind=enemyKinds[key]=new EnemyKind(group,name,label);
            }
            return kind;
        }

        // Build the list from the game's own prefabs. No world instances are spawned here.
        static readonly HashSet<string> catalogPaths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> catalogQueue=new Queue<string>();
        static ResourceRequest pendingPrefab;
        internal static bool ReadingEnemies => pendingPrefab!=null || catalogQueue.Count!=0;
        internal static void DiscoverEnemies()
        {
            if(!CoopMenu.instance || !CoopMenu.instance.CanEditCombat)return;
            foreach(var ch in Resources.FindObjectsOfTypeAll<Character>()) ClassifyEnemy(ch);
            var save=Singleton<SaveManager>.Instance;
            if(!save || save.prefabDictionary==null)return;
            foreach(var path in save.prefabDictionary.Values)
            {
                if(string.IsNullOrEmpty(path) || path.IndexOf("FakeChars/",StringComparison.OrdinalIgnoreCase)>=0)continue;
                if(!(path.StartsWith("Characters/",StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("NPC/",StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("NPCs/",StringComparison.OrdinalIgnoreCase)))continue;
                if(catalogPaths.Add(path))catalogQueue.Enqueue(path);
            }
        }
        static void ReadNextPrefab()
        {
            if(pendingPrefab!=null)
            {
                if(!pendingPrefab.isDone)return;
                var obj=pendingPrefab.asset as GameObject;
                pendingPrefab=null;
                if(obj && obj.TryGetComponent<Character>(out var character))ClassifyEnemy(character);
            }
            if(catalogQueue.Count>0)
                pendingPrefab=Resources.LoadAsync<GameObject>("prefabs/"+catalogQueue.Dequeue());
        }
        internal static EnemyKind[] TypesIn(EnemyGroup group) =>
            enemyKinds.Values.Where(k=>k.Group==group).OrderBy(k=>k.Label,StringComparer.OrdinalIgnoreCase).ToArray();

        static string RateKey(string name,bool hp) => name+(hp ? ".Health" : ".Damage");
        internal static bool HasEnemyRate(EnemyKind kind,bool hp) => enemyRates.ContainsKey(RateKey(kind.Key,hp));
        internal static int EnemyRate(EnemyKind kind,bool hp)
        {
            if(enemyRates.TryGetValue(RateKey(kind.Key,hp),out int value))return value;
            if(kind.IsKind && enemyRates.TryGetValue(RateKey(kind.Group.ToString(),hp),out value))return value;
            return enemyRates.TryGetValue(RateKey("All",hp),out value) ? value : 100;
        }
        internal static void ChangeRate(EnemyKind kind,bool hp,int step)
        {
            if(!CoopMenu.instance || !CoopMenu.instance.CanEditCombat || kind==null)return;
            string key=RateKey(kind.Key,hp);
            if(step==0)enemyRates.Remove(key);
            else
            {
                int old=EnemyRate(kind,hp);
                int value=Mathf.Clamp(old+step,25,500);
                if(old==value)return;
                enemyRates[key]=value;
            }
            savedRates.Value=JsonConvert.SerializeObject(enemyRates);
            // On the title screen only the local host preferences change.
            // EnemySettingsFrame applies them when the host world is ready.
            if(Hosting)RefreshEnemyStats();
        }
    }
}
