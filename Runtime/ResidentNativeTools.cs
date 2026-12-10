#if MULTIROOM_V2
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SteamShelf.Items;
using SteamShelf.Materials;
using SteamShelf.Placeables;
using SteamShelf.PlayerTools;
using SteamShelf.Save;
using SteamShelf.UI;
using UnityEngine;
using Object=UnityEngine.Object;

namespace BoxroomMultiRoom;

// The game still owns the catalogue, previews, placement rules and Move/Trash
// tools. This adapter only scopes targets, object lifetime and saved ownership.
internal sealed class ResidentNativeTools : IDisposable
{
    private static ResidentNativeTools live;
    private readonly HarmonyLib.Harmony patches=new("BoxroomMultiRoom.ResidentNativeTools");
    private readonly Func<ResidentFurniture> room;
    private readonly Func<RoomDataManager> grid;
    private readonly ToolbarData toolbar;
    private readonly List<ToolbarSlotSaveState> originalSlots;
    private readonly int originalIndex;
    private readonly FieldInfo activeTool=AccessTools.Field(typeof(PlayerToolController),"currentTool");
    private readonly MethodInfo cancel=AccessTools.Method(typeof(FurnitureMoveTool),"CancelHold");
    private readonly FieldInfo source=AccessTools.Field(typeof(ObjectPlacer),"sourcePrefab");
    private PlayerToolController Controller=>PlayerToolController.Instance;
    internal bool ToolsReady;

    internal ResidentNativeTools(Func<ResidentFurniture> active,Func<RoomDataManager> activeGrid)
    {
        if(live!=null || !PlayerToolController.HasInstance()) throw new InvalidOperationException("Native Build Mode is unavailable.");
        room=active; grid=activeGrid;
        toolbar=PlaceableManager.Instance.ToolbarData;
        if(toolbar==null || cancel==null || activeTool==null || source==null || Controller.ObjectPlacer==null)
            throw new InvalidOperationException("Native Build Mode bindings changed.");
        originalSlots=toolbar.CreateSaveState(); originalIndex=toolbar.CurrentSelectedIndex;
        try
        {
            Add(typeof(PlayerTool), "TryGetRaycastHit", post:nameof(RestrictToolRay));
            Add(typeof(ObjectPlacer), "TryRaycast", post:nameof(RestrictPlacementRay));
            Add(typeof(ObjectPlacer), "CommitPlacement", pre:nameof(ValidateCommit), trans:nameof(ParentCommittedPlacement));
            Add(typeof(RoomDataManager), "GetRoomIDAtWorldPosition", pre:nameof(WorldToFloor));
            Add(typeof(PlayerToolController), "SetActiveTool", pre:nameof(KeepFurnitureTools));
            Add(typeof(PlayerToolController), "SetCurrentItem", pre:nameof(KeepFurnitureSelection));
            Add(typeof(UIToolbar), "GetNextToolbarItemInDirectionWithWrapping", pre:nameof(CycleBuildItems));
            Add(typeof(UIToolbar), "SelectSlot", pre:nameof(SelectBuildItem));
            Add(typeof(PlayerInteractionTool), "OnUpdate", pre:nameof(AllowWorldInteraction));

            live=this;
        }
        catch { patches.UnpatchSelf(); throw; }
    }

    private void Add(Type type,string method,string pre=null,string post=null,string trans=null)
    {
        HarmonyMethod M(string name)=>name==null ? null : new(typeof(ResidentNativeTools),name);
        patches.Patch(AccessTools.Method(type,method),prefix:M(pre),postfix:M(post),transpiler:M(trans));
    }
    private static ResidentFurniture Owner=>live?.ToolsReady==true ? live.room() : null;

    private static void RestrictToolRay(PlayerTool __instance,ref bool __result,ref RaycastHit hit)
    {
        var owner=Owner;
        if(owner==null || !__result)return;
        bool furnitureOnly=__instance is FurnitureMoveTool || __instance is DeletionTool;
        if((!owner.OwnsSurface(hit.transform,furnitureOnly) && !(__instance is PlayerInteractionTool && ResidentBuilding.SharedDoorSurface(hit.transform))) ||
            (__instance is PlayerRoomExpansion && ResidentStructureTools.ProtectedWallHit(hit)))
        {__result=false;hit=default;}
    }

    private static void RestrictPlacementRay(ref bool __result,ref RaycastHit hit)
    {
        var owner=Owner;
        if(owner==null || !__result)return;
        if(!owner.OwnsSurface(hit.transform,false)){__result=false;hit=default;}
    }

    private static bool ValidateCommit(ObjectPlacer __instance)
    {
        var owner=Owner;
        if(owner==null)return true;
        var prefab=(GameObject)live.source.GetValue(__instance);
        return prefab!=null && prefab.TryGetComponent<PlacementTag>(out var tag) &&
            tag.PlaceableData!=null && !ResidentStairCatalogue.IsStair(tag.PlaceableData.ID) &&
            owner.ContainsPlacementPosition(live.grid(),__instance.PreviewPosition);
    }

    private static GameObject CreateOwned(GameObject prefab,Vector3 pos,Quaternion rot)
    {
        var owner=Owner;
        return owner==null ? Object.Instantiate(prefab,pos,rot) : Object.Instantiate(prefab,pos,rot,owner.FurnitureRoot);
    }

    private static IEnumerable<CodeInstruction> ParentCommittedPlacement(IEnumerable<CodeInstruction> code)
    {
        var list=code.ToList();
        var matches=list.Where(i=>i.operand is MethodInfo m && m.DeclaringType==typeof(Object) &&
            m.Name=="Instantiate" && m.IsGenericMethod && m.GetGenericArguments()[0]==typeof(GameObject) &&
            m.GetParameters().Length==3).ToList();
        if(matches.Count!=1)throw new InvalidOperationException("Native furniture placement changed.");
        matches[0].opcode=OpCodes.Call;
        matches[0].operand=AccessTools.Method(typeof(ResidentNativeTools),nameof(CreateOwned));
        return list;
    }

    private static void WorldToFloor(RoomDataManager __instance,ref Vector3 worldPosition)
    {
        var owner=Owner;
        if(owner!=null && __instance==live.grid()) worldPosition=owner.Shell.InverseTransformPoint(worldPosition);
    }


    private static bool InBuildMenu=>MenuManager.HasInstance() && MenuManager.Instance.CurrentMenu is Menu_BuildMode;

    private static bool KeepFurnitureTools(EToolType type)
    {
        if(Owner==null)return true;
        // None is BOXROOM's actual BoxInspector tool, not a neutral state.
        return type!=EToolType.None || !InBuildMenu;
    }

    private static bool BuildItem(Item item)=>
        item!=null && item.ToolType!=EToolType.None && item.ToolType!=EToolType.PlayerInteraction;

    private static bool KeepFurnitureSelection(Item item)=>Owner==null || !InBuildMenu || item==null || BuildItem(item);
    private static bool SelectBuildItem(int index)=>Owner==null || !InBuildMenu || BuildItem(live.toolbar.GetItem(index));
    private static bool AllowWorldInteraction()=>Owner==null || !InBuildMenu;

    private static bool CycleBuildItems(int direction,ref int __result)
    {
        if(Owner==null || !InBuildMenu)return true;
        var bar=live.toolbar;
        __result=-1;
        if(direction==0 || bar.SlotCount==0)return false;
        int step=direction>0 ? 1 : -1;
        for(int i=1;i<=bar.SlotCount;i++)
        {
            int index=(bar.CurrentSelectedIndex+i*step+bar.SlotCount)%bar.SlotCount;
            if(BuildItem(bar.GetItem(index))){__result=index;break;}
        }
        return false;
    }

    internal bool IsHolding()=>Controller.GetToolClass<FurnitureMoveTool>()?.IsHoldingProp==true;

    internal void FinishOutgoing(RoomStateSave state)
    {
        // Stock move-tool cancel puts held furniture back before the outgoing
        // save. We do not transfer edit previews or held objects across floors.
        var mover=Controller.GetToolClass<FurnitureMoveTool>();
        if(mover?.IsHoldingProp==true)cancel.Invoke(mover,null);
        Controller.ObjectPlacer.End();
        state.ToolbarSlots=toolbar.CreateSaveState();
        state.ToolbarSelectedIndex=toolbar.CurrentSelectedIndex;
    }

    internal void ReadToolbar(RoomStateSave state)
    {
        bool inBuild=InBuildMenu;
        var before=Controller.CurrentItem;
        var items=ItemManager.Instance.AllItems;
        int index=state.ToolbarSelectedIndex;
        if(inBuild && state.ToolbarSlots!=null)
        {
            bool Usable(int i)=>i>=0 && i<state.ToolbarSlots.Count && state.ToolbarSlots[i] is { } entry &&
                items.Any(item=>BuildItem(item) && item.ID==entry.ID && item.ToolType==entry.ToolType);
            if(!Usable(index))
                for(int i=0;i<state.ToolbarSlots.Count;i++)
                    if(Usable(i)){index=i;break;}
        }
        toolbar.ApplySaveState(state.ToolbarSlots,index,items);
        if(inBuild)
        {
            var item=toolbar.GetCurrentItem();
            Controller.SetCurrentItem(item);
            // Only restart an unchanged selection; changing it already invokes
            // stock OnToolActivated, which can load the preview asynchronously.
            if(item!=null && item==before && !Controller.ObjectPlacer.IsActive)Controller.SetActiveTool(item.ToolType,true);
        }
    }

    internal void CaptureToolbar(RoomStateSave state)
    {
        state.ToolbarSlots=toolbar.CreateSaveState();
        state.ToolbarSelectedIndex=toolbar.CurrentSelectedIndex;
    }

    public void Dispose()
    {
        ToolsReady=false;
        if(live==this)live=null;
        patches.UnpatchSelf();
        if(PlayerToolController.HasInstance() && ItemManager.HasInstance())
            toolbar.ApplySaveState(originalSlots,originalIndex,ItemManager.Instance.AllItems);
    }
}
#endif
