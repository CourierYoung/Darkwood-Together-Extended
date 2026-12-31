// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using DarkwoodTogether;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal sealed partial class CoopMenu
{
    private static string ClockLabel(MorningRule rule) => rule switch
    {
        MorningRule.AnyoneLeaves => Text("Anyone leaves"),
        MorningRule.OnWaking => Text("On waking"),
        _ => Text("Host leaves")
    };

    private void MorningOption(float y) =>
        Option("MorningClock",Text("Morning clock")+"    "+ClockLabel(Fix.MorningChoice),
            y,()=>OpenHostSettings(Page.Morning),18);

    private void DrawMorning()
    {
        if(!CanEditHostSettings)return;
        Note(Text("Morning clock"),190,29);
        Note(Text("When does time start moving?"),131,18);
        void Choice(MorningRule rule,string title,int y)
        {
            bool chosen=rule==Fix.MorningChoice;
            Option("Dawn"+rule,(chosen?">  ":"")+title,y,()=>{
                if(page!=Page.Morning || !CanEditHostSettings)return;
                Fix.SelectMorning(rule);
                Draw();
            },20);
        }
        Choice(MorningRule.HostLeaves,Text("When the host leaves the hideout"),71);
        Choice(MorningRule.AnyoneLeaves,Text("When anyone leaves the hideout"),19);
        Choice(MorningRule.OnWaking,Text("On waking, with no time freeze"),-33);
        Option("Back",Text("Back"),-175,Back);
    }
}
