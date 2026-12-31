// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using DarkwoodTogether;
using UnityEngine;
using Group=DarkwoodTogether.Fix.EnemyGroup;
using Kind=DarkwoodTogether.Fix.EnemyKind;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal sealed partial class CoopMenu
{
    private Kind rule;
    private int speciesPage;
    private bool scanning;
    private const int PageSize=6;

    // Remember the entry point across category, type and value pages. Host
    // setup has no player or network session yet and must stay on the title UI.
    private bool hostSettingsFromSetup;
    private void OpenHostSettings(Page target)
    {
        hostSettingsFromSetup=page==Page.Host;
        Open(target);
    }
    internal bool CanEditCombat => IsDifficulty && CanEditHostSettings;
    private bool CanEditHostSettings => IsHostSetting && (hostSettingsFromSetup
        ? AtTitle && !global::Core.loadingGame && !waitingHost && !Game.CoopChangingChapter &&
            !CoopSaves.Active && !Game.SaveGuardActive && !CoopRooms.Active && !CoopRooms.Busy
        : Game.IsHost && CoopRooms.Active);

    private void ReturnFromHostSettings()
    {
        if(page==Page.Difficulty || page==Page.Morning) Open(hostSettingsFromSetup ? Page.Host : Page.Room);
        else if(page==Page.EnemyTypes)
        {
            rule=new Kind(rule.Group);
            Open(Page.EnemyValues);
        }
        else if(rule.IsKind) Open(Page.EnemyTypes);
        else Open(Page.Difficulty);
    }

    internal bool ReadingEnemyList => page==Page.EnemyTypes && CanEditCombat;
    internal void RefreshEnemyList()
    {
        if(scanning && ReadingEnemyList && !Fix.ReadingEnemies)Draw();
    }

    private void DrawDifficulty()
    {
        if(!CanEditCombat)return;
        if(page==Page.Difficulty)
        {
            Note(Text("Combat settings"),193,29);
            if(hostSettingsFromSetup) Note(Text("Applies to all worlds you host"),155,16);
            int row=0;
            foreach(Group group in Enum.GetValues(typeof(Group)))
            {
                var setting=new Kind(group);
                Option("Enemies"+group,setting.Title,120-45*row++,()=>{
                    rule=setting;
                    speciesPage=0;
                    Open(Page.EnemyValues);
                });
            }
        }
        else if(page==Page.EnemyTypes)
        {
            Note(Fix.GroupTitle(rule.Group),201,28);
            scanning=Fix.ReadingEnemies;
            // Wait for a stable ordering before enabling clicks on the names.
            if(scanning) Note(Text("Loading…"),32);
            else
            {
                Kind[] types=Fix.TypesIn(rule.Group);
                int pages=Math.Max(1,(types.Length+PageSize-1)/PageSize);
                speciesPage=Mathf.Clamp(speciesPage,0,pages-1);
                if(types.Length==0)Note(Text("No entries in this group yet"),48,17);
                for(int i=0;i<PageSize && speciesPage*PageSize+i<types.Length;i++)
                {
                    var type=types[speciesPage*PageSize+i];
                    Option("Species"+i,type.Title,146-i*40,()=>{rule=type;Open(Page.EnemyValues);},18);
                }
                if(pages>1)
                {
                    Option("PrevSpecies",Text("Previous page"),-97,()=>{
                        speciesPage=(speciesPage+pages-1)%pages; Draw();},17);
                    Option("NextSpecies",Text("Next page")+"   "+(speciesPage+1)+" / "+pages,-137,()=>{
                        speciesPage=(speciesPage+1)%pages; Draw();},17);
                }
            }
        }
        else
        {
            Note(rule.Title,207,28);
            RateControls(true,157);
            RateControls(false,0);
            if(!rule.IsKind && rule.Group!=Group.All)
                Option("ChooseSpecies",rule.Group==Group.Traders ? Text("Choose a merchant") :
                    Text("Choose a type"),-157,()=>{
                    Fix.DiscoverEnemies();
                    Open(Page.EnemyTypes);
                },18);
        }
        Option("Back",Text("Back"),-203,Back);
    }

    private void RateControls(bool hp,int y)
    {
        string id=hp?"EnemyHealth":"EnemyDamage";
        string name=hp?Text("Max health"):Text("Damage to players");
        string parent=rule.Group==Group.All ? Text("Default") :
            rule.IsKind ? Fix.GroupTitle(rule.Group) : Text("Global");
        string value=Fix.EnemyRate(rule,hp)+"%";
        if(!Fix.HasEnemyRate(rule,hp))value+="   ("+parent+")";
        Note(name+"    "+value,y,18,true);
        void Change(int step){Fix.ChangeRate(rule,hp,step);Draw();}
        Option(id+"More",Text("Increase")+"   +25%",y-38,()=>Change(25),17);
        Option(id+"Less",Text("Decrease")+"   -25%",y-74,()=>Change(-25),17);
        Option(id+"Default",rule.Group==Group.All?Text("Reset to 100%"):
            rule.IsKind ? Text("Use group settings") :
            Text("Use global settings"),y-110,()=>Change(0),16);
    }
}
