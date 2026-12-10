#if MULTIROOM_V2
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using SteamShelf.Materials;
using SteamShelf.Placeables;
using SteamShelf.PlayerTools;
using SteamShelf.Rooms;
using UnityEngine;
using Object=UnityEngine.Object;

namespace BoxroomMultiRoom;

// Reuse native build mutations. The room record (tiles, paint, trim, doors and
// windows) stays in room coordinates; the shell is translated in world space.
internal sealed class ResidentStructureTools : IDisposable
{
    private sealed class FloorContext
    {
        internal readonly RoomDataManager Grid;
        internal readonly Transform Shell;
        internal readonly List<(Vector2Int Opening,Vector2Int Landing)> Protections=new();
        internal FloorContext(RoomDataManager grid,Transform shell)
        { Grid=grid; Shell=shell; }
    }
    private static ResidentStructureTools live;
    private static readonly AsyncLocal<FloorContext> PaintOrigin=new();
    private readonly HarmonyLib.Harmony h=new("BoxroomMultiRoom.ResidentStructureTools");
    private readonly FloorContext[] floors;
    private readonly Action roofChanged;
    internal void Protect(RoomDataManager manager,Vector2Int opening,Vector2Int landing)=>
        Find(manager)?.Protections.Add((opening,landing));
    private readonly FieldInfo highlight=AccessTools.Field(typeof(PlayerRoomExpansion),"wallHighlightInstance");
    private static FloorContext Current=>live?.Find(RoomDataManager.Instance);
    private FloorContext Find(RoomDataManager grid)=>floors.FirstOrDefault(f=>f.Grid==grid);
    private static FloorContext Find(Transform tr)=>tr==null ? null :
        live?.floors.FirstOrDefault(f=>tr==f.Grid.transform || tr==f.Shell || tr.IsChildOf(f.Shell));

    internal ResidentStructureTools(IEnumerable<(RoomDataManager Manager,Transform Shell)> rooms,Action roofChanged)
    {
        floors=rooms.Select(r=>new FloorContext(r.Manager,r.Shell)).ToArray();
        this.roofChanged=roofChanged;
        if(live!=null || highlight==null)throw new InvalidOperationException("Native structure bindings unavailable.");
        live=this;
        try
        {
            Hook(typeof(RoomDataManager),"GetRoomRoot",post:nameof(AttachRoot));
            Hook(typeof(RoomDataManager),"FindValidPlayerResetPosition",post:nameof(ResetWorld));
            Hook(typeof(RoomBlock),"SetFloor",pre:nameof(TileWorld));
            Hook(typeof(RoomBlock),"SetEdge",pre:nameof(TileWorld));
            foreach(var method in new[]{"UpdateExteriorCorner","SpawnExteriorCorner","SpawnInteriorCorner","UpdateMapEdgeExteriorWall"})
                Hook(typeof(RoomDataManager),method,trans:nameof(TranslateNativeSpawn));
            foreach(var method in new[]{"UpdateWallHighlight","RemoveTile","ExpandRoom","TryResolveWallHit"})
                Hook(typeof(PlayerRoomExpansion),method,trans:nameof(LocalWallHit));
            Hook(typeof(PlayerRoomExpansion),"ShowHighlight",post:nameof(TranslateHighlight));
            Hook(typeof(PlayerRoomExpansion),"GetEdgePose",post:nameof(TranslatePreview));
            foreach(var method in new[]{"ExpandRoom","RemoveTile","AddDoor","AddWindow","ConnectPendingRooms","AddDoorToPendingWall"})
                Hook(typeof(PlayerRoomExpansion),method,post:nameof(AfterEdit));
            foreach(var method in new[]{"RefreshAllSkirting","CollectRoomSkirtingRenderers"})
                Hook(typeof(RoomDataManager),method,trans:nameof(ScopeSkirting));
            foreach(var method in new[]{"SetFloorMaterial","SetCeilingMaterial"})
                Hook(typeof(RoomDataManager),method,post:nameof(AfterEdit));
            foreach(var method in new[]{"ApplyMaterial","ApplyMaterialRoom"})
            {
                var start=AccessTools.Method(typeof(MaterialSwapper),method);
                Hook(start,pre:nameof(CapturePaintOrigin),end:nameof(ClearPaintOrigin));
                var state=start.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>();
                Hook(AccessTools.Method(state.StateMachineType,"MoveNext"),trans:nameof(ScopePaint));
            }
        }
        catch { Dispose(); throw; }
    }

    private void Hook(Type type,string method,string pre=null,string post=null,string trans=null,string end=null)=>
        Hook(AccessTools.Method(type,method),pre,post,trans,end);
    private void Hook(MethodBase method,string pre=null,string post=null,string trans=null,string end=null)
    {
        HarmonyMethod M(string n)=>n==null ? null : new(typeof(ResidentStructureTools),n);
        if(method==null)throw new InvalidOperationException($"Native structure method missing ({pre??post??trans}).");
        h.Patch(method,prefix:M(pre),postfix:M(post??end),transpiler:M(trans));
    }

    internal static bool ProtectedWallHit(RaycastHit hit)
    {
        var f=Current;
        if(f==null)return false;
        var p=f.Shell.InverseTransformPoint(hit.point+hit.normal*.02f);
        var near=new Vector2Int(Mathf.FloorToInt(p.x+.5f),Mathf.FloorToInt(p.z+.5f));
        var next=near+GridUtility.NormalToDirection(hit.normal);
        if(Protected(f,near) || Protected(f,next))return true;
        var neighbor=f.Shell.TransformPoint(new Vector3(next.x,0,next.y));
        foreach(var room in live.floors)
        {
            if(room==f)continue;
            var cell=room.Shell.InverseTransformPoint(neighbor);
            if(Mathf.Abs(cell.y)>.1f)continue;
            var at=new Vector2Int(Mathf.RoundToInt(cell.x),Mathf.RoundToInt(cell.z));
            if(room.Grid.InBounds(at) && room.Grid.GetRoomID(at)>0)return true;
        }
        return false;
    }

    private static bool Protected(FloorContext f,Vector2Int p)
    {
        return f.Protections.Any(zone=>zone.Landing==Vector2Int.zero ? p==zone.Opening : IsProtected(p-zone.Opening,zone.Landing));
    }
    private static bool IsProtected(Vector2Int d,Vector2Int landing)=>
        (Math.Abs(d.x)<=1 && Math.Abs(d.y)<=1) ||
        (Math.Abs(d.x-landing.x)<=Math.Abs(landing.y)/2 &&
         Math.Abs(d.y-landing.y)<=Math.Abs(landing.x)/2);

    private static void AttachRoot(RoomDataManager __instance,ref Transform __result)
    {
        var f=live?.Find(__instance);
        if(f!=null && __result!=null && !__result.IsChildOf(f.Shell))
        {
            __result.SetParent(f.Shell,false);
            __result.localPosition=Vector3.zero;
        }
    }

    private static void ResetWorld(RoomDataManager __instance,ref Vector3 __result)
    {
        var f=live?.Find(__instance);
        if(f!=null)__result=f.Shell.TransformPoint(__result);
    }

    private static void TileWorld(Transform parent,ref Vector3 position)
    {
        var f=Find(parent);
        if(f!=null)position=f.Shell.TransformPoint(position);
    }

    private static bool IsPrefabSpawn(CodeInstruction i)=>i.operand is MethodInfo m &&
        m.DeclaringType==typeof(Object) && m.Name=="Instantiate" && m.IsGenericMethod &&
        m.GetGenericArguments()[0]==typeof(GameObject) && m.GetParameters().Length==4;
    private static GameObject SpawnWorld(GameObject prefab,Vector3 position,Quaternion rotation,Transform parent)
    {
        var f=Find(parent);
        if(f==null)return Object.Instantiate(prefab,position,rotation,parent);
        return Object.Instantiate(prefab,f.Shell.TransformPoint(position),rotation,
            parent==f.Grid.transform ? f.Shell : parent);
    }
    private static void CornerWorld(Transform t,Vector3 pos)
    {
        var f=Find(t);
        t.position=f==null ? pos : f.Shell.TransformPoint(pos);
    }

    private static IEnumerable<CodeInstruction> TranslateNativeSpawn(IEnumerable<CodeInstruction> input)
    {
        var rows=input.ToList();
        int count=0;
        foreach(var row in rows)
        {
            if(IsPrefabSpawn(row)){Replace(row,nameof(SpawnWorld));count++;}
            else if(row.Calls(AccessTools.PropertySetter(typeof(Transform),"position")))Replace(row,nameof(CornerWorld));
        }
        if(count!=1)throw new InvalidOperationException($"Native spawn signature changed ({count}).");
        return rows;
    }

    private static void Replace(CodeInstruction row,string replacement)
    {
        row.opcode=OpCodes.Call;
        row.operand=AccessTools.Method(typeof(ResidentStructureTools),replacement);
    }
    private static Vector3 LocalPoint(ref RaycastHit hit)=>Current?.Shell.InverseTransformPoint(hit.point)??hit.point;
    private static Vector3 LocalPlayer(Transform tr)=>Current?.Shell.InverseTransformPoint(tr.position)??tr.position;
    private static IEnumerable<CodeInstruction> LocalWallHit(IEnumerable<CodeInstruction> input,MethodBase __originalMethod)
    {
        var rows=input.ToList();
        var point=rows.FirstOrDefault(i=>i.Calls(AccessTools.PropertyGetter(typeof(RaycastHit),"point")));
        if(point==null)throw new InvalidOperationException("Native wall hit location changed.");
        Replace(point,nameof(LocalPoint)); // Leave later hits in world space for audio.
        if(__originalMethod.Name=="RemoveTile")
        {
            var player=rows.Single(i=>i.Calls(AccessTools.PropertyGetter(typeof(Transform),"position")));
            Replace(player,nameof(LocalPlayer));
        }
        return rows;
    }

    private static void TranslateHighlight(PlayerRoomExpansion __instance)
    {
        var f=Current;
        if(f==null)return;
        var go=(GameObject)live.highlight.GetValue(__instance);
        if(go!=null)go.transform.position=f.Shell.TransformPoint(go.transform.position);
    }
    private static void TranslatePreview(ref Vector3 position)
    {
        var f=Current;
        if(f!=null)position=f.Shell.TransformPoint(position);
    }
    private static void AfterEdit(){if(Current!=null)live.roofChanged();}

    internal static Vector3 SkirtingLocal(Vector3 pos)=>Current?.Shell.InverseTransformPoint(pos)??pos;

    private static SkirtingAndCoving[] SkirtingInShell(Component manager,bool includeInactive)
    {
        var f=live?.Find(manager as RoomDataManager);
        return f==null ? manager.GetComponentsInChildren<SkirtingAndCoving>(includeInactive) :
            f.Shell.GetComponentsInChildren<SkirtingAndCoving>(includeInactive);
    }
    private static IEnumerable<CodeInstruction> ScopeSkirting(IEnumerable<CodeInstruction> source)
    {
        var rows=source.ToList();
        var match=rows.Single(i=>i.operand is MethodInfo m && m.Name=="GetComponentsInChildren" &&
            m.IsGenericMethod && m.GetGenericArguments()[0]==typeof(SkirtingAndCoving) && m.GetParameters().Length==1);
        Replace(match,nameof(SkirtingInShell));
        return rows;
    }

    private static void CapturePaintOrigin(out FloorContext __state){__state=PaintOrigin.Value;PaintOrigin.Value=Current;}
    private static void ClearPaintOrigin(FloorContext __state)=>PaintOrigin.Value=__state;
    private static RoomDataManager PaintGrid()=>PaintOrigin.Value?.Grid??RoomDataManager.Instance;
    private static PlaceablePainter[] PaintSurfaces(Component manager)
    {
        var f=live?.Find(manager as RoomDataManager);
        return f==null ? manager.GetComponentsInChildren<PlaceablePainter>() : f.Shell.GetComponentsInChildren<PlaceablePainter>();
    }

    private static async Task<Material> LoadForPaint(MaterialsManager manager,string id)
    {
        var origin=PaintOrigin.Value;
        var material=await manager.GetMaterialByID(id);
        return origin==null || (Current==origin && origin.Shell!=null) ? material : null;
    }
    private static IEnumerable<CodeInstruction> ScopePaint(IEnumerable<CodeInstruction> input)
    {
        var rows=input.ToList();
        var owner=AccessTools.Field(typeof(Singleton<RoomDataManager>),"Instance");
        int loaded=0;
        foreach(var row in rows)
        {
            if(row.LoadsField(owner))Replace(row,nameof(PaintGrid));
            else if(row.operand is MethodInfo m && m.Name=="GetComponentsInChildren" &&
                m.IsGenericMethod && m.GetGenericArguments()[0]==typeof(PlaceablePainter) && m.GetParameters().Length==0)
                Replace(row,nameof(PaintSurfaces));
            else if(row.Calls(AccessTools.Method(typeof(MaterialsManager),"GetMaterialByID",new[]{typeof(string)})))
            {Replace(row,nameof(LoadForPaint));loaded++;}
        }
        if(loaded!=1)throw new InvalidOperationException("Native paint material loading changed.");
        return rows;
    }

    public void Dispose(){h.UnpatchSelf();if(live==this)live=null;}
}
#endif
