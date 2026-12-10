#if MULTIROOM_V2
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using SteamShelf.Placeables;
using SteamShelf.Save;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace BoxroomMultiRoom;

// Run BOXROOM's actual saved-furniture method while diverting only parent,
// coordinates, and the gameplay registration pass for the detached manager.
internal sealed class ResidentFurniture
{
    private static readonly AsyncLocal<Transform> Target=new();
    private static readonly MethodInfo Spawn=AccessTools.Method(typeof(RoomDataManager),"SpawnSavedPlaceables");
    private static RoomDataManager cooking;
    private readonly List<(PlaceableSaveState original,PlacementTag tag)> entries=new();
    private readonly RoomStateSave state;
    private readonly Transform shell;
    private readonly NativeOwnedPropCapture capture=new();
    private readonly int slot;
    private readonly long stamp;
    internal Transform FurnitureRoot {get;private set;}
    internal Transform Shell=>shell;

    internal ResidentFurniture(RoomStateSave state,Transform shell,int slot,long stamp)
    {
        this.state=state; this.shell=shell; this.slot=slot; this.stamp=stamp;
    }

    internal async Task Load(RoomDataManager grid)
    {
        var records=state.PlacedObjects?.ToList()??new List<PlaceableSaveState>();
        var load=records.Where(record=>record!=null && !ResidentStairCatalogue.IsStair(record.ID)).ToList();
        // Let BOXROOM's own factories and installed mod hooks hydrate both
        // native and modded catalogue items. Preserve unavailable records.
        load=load.Where(record=>PlaceableManager.Instance.GetDataByID(record.ID)!=null).ToList();
        var root=new GameObject("Native saved furniture");
        root.transform.SetParent(shell,false);
        FurnitureRoot=root.transform;
        var h=new HarmonyLib.Harmony("BoxroomMultiRoom.ResidentFurniture");
        if(cooking!=null) throw new InvalidOperationException("Furniture hydration already running.");
        cooking=grid;
        Target.Value=root.transform;
        try
        {
            h.Patch(MoveNext(Spawn),transpiler:Patch(nameof(RemapPose)));
            h.Patch(MoveNext(AccessTools.Method(typeof(VanillaPlaceableLoader),"InstantiatePlaceable")),
                transpiler:Patch(nameof(ParentNativePrefab)));
            h.Patch(AccessTools.Method(typeof(RoomDataManager),"ForceInitAllPlacementTags"),prefix:Patch(nameof(AllowRegistration)));
            await (Task)Spawn.Invoke(grid,new object[]{load});
            if(root==null)throw new InvalidOperationException("The resident furniture root was lost.");
            var remaining=load.ToList();
            foreach(Transform item in root.transform)
            {
                var tag=item.GetComponent<PlacementTag>();
                var record=tag==null || tag.PlaceableData==null ? null : remaining.FirstOrDefault(candidate=>
                    candidate.ID==tag.PlaceableData.ID &&
                    Vector3.Distance(item.localPosition,candidate.Position.ToVector3())<=.02f);
                if(record==null)
                {
                    // A mod may wrap its asset differently. Don't let an
                    // unidentified visual become a second saved object.
                    item.gameObject.SetActive(false);
                    continue;
                }
                remaining.Remove(record);
                entries.Add((record,tag));
                capture.Own(tag,slot,stamp);
                foreach(var rb in item.GetComponentsInChildren<Rigidbody>(true)) rb.isKinematic=true;
                // Interaction is gated by the native tool's ray, not by mutating
                // furniture layers or the collider settings needed by placement.
            }
            int loadedCount=entries.Count;
            foreach(var record in records.Where(record=>record!=null && (!load.Contains(record)||remaining.Contains(record)))) entries.Add((record,null));
            // Seed native stack relationships after both poses have been set,
            // without firing the native OnPlaced registration pass for residents.
            Physics.SyncTransforms();
            foreach(var item in entries) if(item.tag!=null)item.tag.TryDetectItemBelow();
            MelonLoader.MelonLogger.Msg($"[MultiRoom] Room {slot}: loaded {loadedCount} furniture objects through the native pipeline; retained {records.Count-loadedCount} unspawned records.");
        }
        finally
        {
            Target.Value=null;
            cooking=null;
            h.UnpatchSelf();
        }
    }

    private static HarmonyMethod Patch(string name)=>new(typeof(ResidentFurniture),name);
    private static MethodInfo MoveNext(MethodInfo method)=>
        AccessTools.Method(method.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>().StateMachineType,"MoveNext");
    private static bool AllowRegistration(RoomDataManager __instance)=>__instance!=cooking;

    private static AsyncOperationHandle<GameObject> InstantiateUnderRoot(AssetReference reference,Vector3 pos,Quaternion rot) =>
        reference.InstantiateAsync(pos,rot,Target.Value);

    private static void ApplyPose(Transform item,Vector3 pos,Quaternion rot)
    {
        var target=Target.Value;
        if(target==null){item.SetPositionAndRotation(pos,rot);return;}
        if(item.parent!=target)item.SetParent(target,false);
        item.SetLocalPositionAndRotation(pos,rot);
    }

    private static IEnumerable<CodeInstruction> ParentNativePrefab(IEnumerable<CodeInstruction> code)=>
        ReplaceCall(code,AccessTools.Method(typeof(AssetReference),"InstantiateAsync",new[]{typeof(Vector3),typeof(Quaternion),typeof(Transform)}),
            nameof(InstantiateUnderRoot),trimNull:true);

    private static IEnumerable<CodeInstruction> RemapPose(IEnumerable<CodeInstruction> code)=>
        ReplaceCall(code,AccessTools.Method(typeof(Transform),nameof(Transform.SetPositionAndRotation)),nameof(ApplyPose),false);

    private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> code,MethodInfo method,string replacement,bool trimNull)
    {
        var list=code.ToList();
        var matches=list.Select((row,index)=>(row,index)).Where(entry=>entry.row.Calls(method)).ToArray();
        if(matches.Length!=1) throw new InvalidOperationException($"Native method changed: {replacement}.");
        var (call,i)=matches[0];
        if(trimNull)
        {
            if(i==0 || list[i-1].opcode!=OpCodes.Ldnull)
                throw new InvalidOperationException("Native furniture no longer uses a null prefab parent.");
            list[i-1].opcode=OpCodes.Nop;
        }
        call.opcode=OpCodes.Call;
        call.operand=AccessTools.Method(typeof(ResidentFurniture),replacement);
        return list;
    }

    internal bool OwnsSurface(Transform hit,bool furnitureOnly)
    {
        if(hit==null || !hit.IsChildOf(shell))return false;
        if(!furnitureOnly)return true;
        var tag=hit.GetComponentInParent<PlacementTag>();
        return tag!=null && tag.transform.IsChildOf(FurnitureRoot) && !tag.IsPreview;
    }

    internal bool ContainsPlacementPosition(RoomDataManager grid,Vector3 world)
    {
        var local=shell.InverseTransformPoint(world);
        int x=Mathf.RoundToInt(local.x), z=Mathf.RoundToInt(local.z);
        var tiles=grid.Grid;
        return local.y>=-.3f && local.y<=3.2f && x>=0 && z>=0 && x<tiles.GetLength(0) &&
            z<tiles.GetLength(1) && tiles[x,z]?.RoomID>0;
    }

    internal List<PlaceableSaveState> CaptureOwned()
    {
        // Adopt only actual committed native placements under this room's
        // furniture root. The preview source and the other room never enter it.
        var tags=FurnitureRoot.GetComponentsInChildren<PlacementTag>(false)
            .Where(t=>t!=null && t.PlaceableData!=null && !t.IsPreview).ToArray();
        foreach(var tag in tags) capture.Own(tag,slot,stamp);
        var list=capture.Capture(tags,slot,stamp,shell);
        list.AddRange(entries.Where(e=>ReferenceEquals(e.tag,null)).Select(e=>e.original));
        return list;
    }
}
#endif
