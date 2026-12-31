#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // At a shared grid boundary, choose the same first hit as vanilla grid.nodes.
        // Index only this co-op load, using its real cell positions and registration order.
        sealed class GridLookup
        {
            internal readonly WorldGrid.Grid Grid;
            internal readonly int Spacing,NodeCount;
            internal readonly HashSet<CullableObject> Members;
            readonly Dictionary<long,List<int>> cells = new Dictionary<long,List<int>>();
            internal int Fast,Normal;
            internal readonly long Started=Stopwatch.GetTimestamp();
            internal GridLookup(WorldGrid.Grid grid,int spacing)
            {
                Grid=grid;Spacing=spacing;
                Members=new HashSet<CullableObject>(grid.cullables);
                NodeCount=grid.nodes.Count;
                for(int i=0;i<NodeCount;i++)
                {
                    var node=grid.nodes[i];
                    if(node==null)continue;
                    var pos=node.position;
                    var key=Cell(Bin(pos.x),Bin(pos.y));
                    if(!cells.TryGetValue(key,out var list))cells[key]=list=new List<int>(1);
                    list.Add(i);
                }
            }
            int Bin(float v)=>(int)Math.Floor((double)v/Spacing);
            static long Cell(int x,int z)=>((long)x<<32)|(uint)z;

            internal WorldGrid.Node Find(Vector3 point)
            {
                if(!Finite(point.x) || !Finite(point.z) || Mathf.Abs(point.x)>1e7f || Mathf.Abs(point.z)>1e7f)return null;
                int x=Bin(point.x),z=Bin(point.z),best=NodeCount;
                float half=Spacing/2;
                for(int i=x-1;i<=x+1;i++)
                for(int j=z-1;j<=z+1;j++)
                {
                    if(!cells.TryGetValue(Cell(i,j),out var list))continue;
                    foreach(int id in list)
                    {
                        if(id>=best)break;
                        var pos=Grid.nodes[id].position;
                        if(Mathf.Abs(point.x-pos.x)<=half && Mathf.Abs(point.z-pos.y)<=half)
                        { best=id;break; }
                    }
                }
                return best==NodeCount?null:Grid.nodes[best];
            }
        }

        [ThreadStatic] static GridLookup lookup;
        static void InstallLoadGrid()
        {
            Hook(typeof(WorldGrid.Grid),"registerCullablesOnLoad",nameof(StartGrid),final:nameof(EndGrid));
            Hook(typeof(WorldGrid),"registerToNode",nameof(FastNode));
        }
        static void StartGrid(WorldGrid.Grid __instance,out GridLookup __state)
        {
            __state=lookup;lookup=null;
            try
            {
                if(!Visiting || !Core.loadingGame || __instance==null ||
                    __instance.nodes==null || __instance.nodes.Count<32 ||
                    __instance.cullables==null || __instance.cullables.Count<128)return;
                var grid=Singleton<WorldGrid>.Instance;
                if(grid && grid.distance>0)lookup=new GridLookup(__instance,grid.distance);
            }
            catch(Exception e){Warning("Building the world grid index",e);}
        }
        static void EndGrid(GridLookup __state)
        {
            var scope=lookup;
            lookup=__state;
            if(scope!=null)
            {
                double ms=(Stopwatch.GetTimestamp()-scope.Started)*1000.0/Stopwatch.Frequency;
                Log.LogInfo($"[Together] Grid {scope.Grid.name}, indexed {scope.Fast}, fallback {scope.Normal}, elapsed {ms:F0} ms");
            }
        }
        static bool FastNode(WorldGrid __instance,GameObject __0,WorldGrid.Cullable.Type __1)
        {
            var t=lookup;
            if(t==null)return true;
            t.Normal++;
            if(!__0 || t.Grid!=__instance.currentGrid || t.Spacing!=__instance.distance ||
                t.Grid.nodes.Count!=t.NodeCount || __1!=WorldGrid.Cullable.Type.normal)return true;
            var c=__0.GetComponent<CullableObject>();
            // Keep vanilla fallback for dynamic, repeated, large, and unmatched registrations.
            if(!c || c.registered || c.node!=null || c.size!=Vector2.zero || !t.Members.Contains(c) ||
                __0.GetComponent<Location>())return true;
            var node=t.Find(__0.transform.position);
            if(node==null || node.cullables==null)return true;
            var item=new WorldGrid.Cullable(__0,__1){isMapElement=__0.GetComponent<MapElement>()!=null};
            node.cullables.Add(item);
            c.node=node;c.registered=true;
            t.Fast++;t.Normal--;
            return false;
        }
    }
}
