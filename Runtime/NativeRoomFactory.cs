using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using SteamShelf.Items;
using SteamShelf.Placeables;
using SteamShelf.Rooms;
using SteamShelf.Save;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BoxroomMultiRoom;

// Prototype entry point, deliberately not called by the shipped mod. The
// temporary manager must never be activated or assigned to Singleton.Instance.
internal static class NativeRoomFactory
{
    private const string PatchId="BoxroomMultiRoom.NativeRoomFactory";
    private static readonly FieldInfo Grid = AccessTools.Field(typeof(RoomDataManager),"grid");
    private static readonly FieldInfo InitialBuild = AccessTools.Field(typeof(RoomDataManager),"m_isInitialBuild");
    private static readonly FieldInfo PaintTasks = AccessTools.Field(typeof(RoomDataManager),"m_pendingRoomBuildTasks");
    private static readonly FieldInfo Font = AccessTools.Field(typeof(RoomDataManager),"signFontConfig");
    private static GameObject constructing;

    internal static async Task<(int Floors,int Edges,int NativeChildren)> BuildShell(
        RoomStateSave detached, Func<bool> stillValid, Action<RoomDataManager> retain=null)
    {
        var live=RoomDataManager.Instance;
        var saver=SaveManager.Instance;
        var originalLayout=live == null ? null : live.Grid;
        var originalState=saver == null ? null : saver.RoomState;
        var slot=saver == null ? -1 : saver.CurrentSlot;
        var scene=SceneManager.GetActiveScene();
        if (constructing != null || live == null || saver == null || detached==null || detached==originalState ||
            detached.RoomLayout==null || detached.RoomLayout==originalLayout || !stillValid() ||
            live.IsSpawningRoom || !ItemManager.HasInstance() || !ItemManager.Instance.HasLoadedData)
            throw new InvalidOperationException("The live room is not ready or the input is not a detached save.");
        var grid=detached.RoomLayout;
        if (grid.Length==0 || grid.GetLength(0)!=grid.GetLength(1) ||
            grid.Cast<RoomBlock>().Any(b=>b==null || b.FloorObject!=null || b.EdgeObjects.Any(go=>go!=null)))
            throw new InvalidOperationException("Unsupported or previously materialized room grid.");

        var before=Object.FindObjectsByType<PlacementTag>(FindObjectsSortMode.None)
            .Select(tag=>tag.GetInstanceID()).OrderBy(id=>id).ToArray();
        var root=new GameObject("MultiRoom native construction probe") {hideFlags=HideFlags.DontSave};
        root.SetActive(false);
        var patch=new HarmonyLib.Harmony(PatchId);
        bool retained=false;
        bool SameOwner()=>stillValid() && SaveManager.Instance==saver && saver.CurrentSlot==slot &&
            saver.RoomState==originalState && RoomDataManager.Instance==live && live.Grid==originalLayout &&
            SceneManager.GetActiveScene().handle==scene.handle;
        try
        {
            constructing=root;
            var probe=root.AddComponent<RoomDataManager>();
            probe.enabled=false;
            if (!SameOwner() || root.activeInHierarchy) throw new InvalidOperationException("Detached manager was activated.");
            probe.Size=grid.GetLength(0);
            probe.Floor=live.Floor;
            probe.Wall=live.Wall;
            probe.ExteriorWall=live.ExteriorWall;
            probe.ExteriorCorner=live.ExteriorCorner;
            probe.InteriorCorner=live.InteriorCorner;
            probe.DoorFrame=live.DoorFrame;
            probe.Doors=detached.Doors ?? new List<Door>();
            probe.Windows=detached.Windows ?? new List<Window>();
            Grid.SetValue(probe,grid);
            Font.SetValue(probe,Font.GetValue(live));
            InitialBuild.SetValue(probe,true);
            try
            {
                patch.Patch(AccessTools.Method(typeof(RoomDataManager),"UpdateEdgeObject"),
                    transpiler:new HarmonyMethod(typeof(NativeRoomFactory),nameof(AllowProbeEdgeLookup)));
                probe.BuildRoom(); // Native layout, corner, trim, and material setup. Not Start().
            }
            finally { InitialBuild.SetValue(probe,false); patch.UnpatchSelf(); }
            await Task.WhenAll((List<Task>)PaintTasks.GetValue(probe));
            if (!SameOwner() || root==null || root.activeInHierarchy ||
                !before.SequenceEqual(Object.FindObjectsByType<PlacementTag>(FindObjectsSortMode.None)
                    .Select(tag=>tag.GetInstanceID()).OrderBy(id=>id)))
                throw new InvalidOperationException("Live owner or active objects changed during the probe.");

            var tiles=grid.Cast<RoomBlock>().ToArray();
            var visuals=tiles.SelectMany(tile=>tile.EdgeObjects.Prepend(tile.FloorObject)).Where(go=>go!=null).ToArray();
            if (visuals.Any(go=>!go.transform.IsChildOf(root.transform) || go.activeInHierarchy) ||
                tiles.Any(tile=>tile.RoomID>0 && tile.FloorObject==null))
                throw new InvalidOperationException("Native geometry escaped its detached root or is incomplete.");
            retain?.Invoke(probe);
            retained=retain!=null;
            return (tiles.Count(t=>t.FloorObject!=null),tiles.Sum(t=>t.EdgeObjects.Count(o=>o!=null)),root.transform.childCount);
        }
        finally
        {
            constructing=null;
            if(!retained && root!=null) Object.Destroy(root);
        }
    }

    private static bool IsProbe(GameObject go)=>constructing!=null && go!=null &&
        go.transform.IsChildOf(constructing.transform);
    private static Interactable_door DoorLookup(GameObject go)=>go.GetComponentInChildren<Interactable_door>(IsProbe(go));
    private static PlaceablePainter[] PainterLookup(GameObject go)=>go.GetComponentsInChildren<PlaceablePainter>(IsProbe(go));

    private static IEnumerable<CodeInstruction> AllowProbeEdgeLookup(IEnumerable<CodeInstruction> instructions)
    {
        var door=AccessTools.Method(typeof(GameObject),nameof(GameObject.GetComponentInChildren),Type.EmptyTypes,new[]{typeof(Interactable_door)});
        var paint=AccessTools.Method(typeof(GameObject),nameof(GameObject.GetComponentsInChildren),Type.EmptyTypes,new[]{typeof(PlaceablePainter)});
        var code=instructions.ToList();
        int doors=0,painters=0;
        foreach(var i in code)
        {
            if(i.Calls(door)) { i.opcode=System.Reflection.Emit.OpCodes.Call; i.operand=AccessTools.Method(typeof(NativeRoomFactory),nameof(DoorLookup)); doors++; }
            else if(i.Calls(paint)) { i.opcode=System.Reflection.Emit.OpCodes.Call; i.operand=AccessTools.Method(typeof(NativeRoomFactory),nameof(PainterLookup)); painters++; }
        }
        if(doors!=1 || painters!=1) throw new InvalidOperationException("Native edge lookup changed. Probe stopped before construction.");
        return code;
    }
}
