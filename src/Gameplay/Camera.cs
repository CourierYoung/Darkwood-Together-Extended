#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Unity can report a pointer far outside the window after a display change.
        // The vanilla camera can move a full window away and hide even the local player.
        // Clamp only the two camera reads. Keep native aim, interaction and cutscene input.
        static Vector2 ViewCursor()
        {
            var v=Core.cursorPos();
            if(!Playing || !Hosting && !Visiting || Singleton<Globals>.Instance.controllerMode)return v;
            float w=Screen.width,h=Screen.height;
            if(v.x>=0 && v.x<=w && v.y>=0 && v.y<=h)return v;
            if(!Application.isFocused || !Finite(v.x) || !Finite(v.y) ||
                v.x< -w || v.x>2*w || v.y< -h || v.y>2*h)
                return new Vector2(.5f*w,.5f*h);
            return new Vector2(Mathf.Clamp(v.x,0,w),Mathf.Clamp(v.y,0,h));
        }

        static IEnumerable<CodeInstruction> GuardView(IEnumerable<CodeInstruction> input)
        {
            var original=AccessTools.Method(typeof(Core),"cursorPos");
            var guarded=AccessTools.Method(typeof(Fix),nameof(ViewCursor));
            int n=0;
            foreach(var op in input)
            {
                if(op.Calls(original)){op.opcode=OpCodes.Call;op.operand=guarded;n++;}
                yield return op;
            }
            if(n!=2)throw new InvalidProgramException("Could not locate the native camera input");
        }
    }
}
