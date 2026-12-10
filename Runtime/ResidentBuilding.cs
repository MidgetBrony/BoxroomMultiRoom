#if MULTIROOM_V2
using HarmonyLib;
using MelonLoader;
using SteamShelf.Items;
using SteamShelf.Placeables;
using SteamShelf.Save;
using SteamShelf.UI;
using System.Reflection.Emit;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BoxroomMultiRoom;

// Normal room entry point. An unlinked room never runs detached construction
// and never enters a different save mode.
internal static class ResidentBuilding
{
    private static ResidentSession building;
    private static int attemptedScene = -1, attemptedSlot = -1;
    private static bool buildingUp, leaving;
    private static int leavingScene = -1;
    private static int pendingNewSlot=-1, pendingNewScene=-1, pendingSource=-1;
    private static bool enabled;
    private static readonly HarmonyLib.Harmony harmony = new("BoxroomMultiRoom.ResidentBuilding");

    internal static void Init()
    {
        try
        {
            Check(typeof(SaveManager), "SetSlot", nameof(BeforeSlot));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveManager),"SetSlot"),
                postfix:new HarmonyMethod(typeof(ResidentBuilding),nameof(AfterSlot)));
            Check(typeof(SaveManager), "OnQuitMainScene", nameof(BeforeQuit));
            Check(typeof(SaveManager), "SaveAllData", nameof(BeforeSave));
            Check(typeof(SaveManager), "GatherDataForSaveFiles", nameof(Gather));
            Check(typeof(Menu_NameSlot),"OnCreateButtonClicked",nameof(CommitNewRoom));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Menu_LoadGame),"OnNewSlotClicked"),
                transpiler:new HarmonyMethod(typeof(ResidentBuilding),nameof(DeferNewRoom)));
            var ghost = AccessTools.TypeByName("BoxroomGhostRoom.Core");
            if (ghost != null)
            {
                Check(ghost, "OnUpdate", nameof(AllowLegacyFrame));
                Check(ghost, "OnLateUpdate", nameof(AllowLegacyFrame));
            }
            var stairs = AccessTools.TypeByName("BoxroomGhostRoom.StairRuntime");
            if (stairs != null)
                Check(stairs, "WrapPrefab", nameof(ResidentStairCatalogue.AllowLegacyWrapper), typeof(ResidentStairCatalogue));
            enabled = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchSelf();
            MelonLogger.Warning("[MultiRoom] Could not enable continuous floors; using normal rooms: " + ex.Message);
        }
    }

    private static void Check(Type type, string method, string prefix, Type patch = null)
    {
        var target = AccessTools.DeclaredMethod(type, method);
        if (target == null) throw new MissingMethodException(type.FullName, method);
        harmony.Patch(target, prefix: new HarmonyMethod(patch ?? typeof(ResidentBuilding), prefix) { priority = Priority.First });
    }

    private static bool AllowLegacyFrame() => !buildingUp && building == null && !MultiRoomStairs.IsDraft;
    private static bool BeforeSave() => !leaving && (!buildingUp || building?.Bound==true) && (building?.Bound!=true || building.CanSaveNative);
    private static bool Gather() => building == null || !building.Bound || !building.GatherNative();

    private static IEnumerable<CodeInstruction> DeferNewRoom(IEnumerable<CodeInstruction> instructions)
    {
        var setter=AccessTools.DeclaredMethod(typeof(SaveManager),nameof(SaveManager.SetSlot));
        var stage=AccessTools.DeclaredMethod(typeof(ResidentBuilding),nameof(StageNewRoom));
        var code=instructions.ToList();
        var sites=code.Where(i=>i.Calls(setter)).ToArray();
        if(sites.Length!=1)throw new InvalidOperationException("The native New Room entry point changed.");
        sites[0].opcode=OpCodes.Call;
        sites[0].operand=stage;
        return code;
    }

    private static void StageNewRoom(SaveManager manager,int slot)
    {
        if(building?.Bound!=true)
        {
            pendingNewSlot=-1;
            manager.SetSlot(slot);
            return;
        }
        pendingSource=manager.CurrentSlot;
        pendingNewSlot=slot;
        pendingNewScene=SceneManager.GetActiveScene().handle;
    }

    private static bool CommitNewRoom()
    {
        if(pendingNewSlot<0)return true;
        int slot=pendingNewSlot;
        pendingNewSlot=-1;
        if(!SaveManager.HasInstance() || pendingNewScene!=SceneManager.GetActiveScene().handle ||
            pendingSource!=SaveManager.Instance.CurrentSlot)return true;
        var manager=SaveManager.Instance;
        if(manager.GetAvailableSlots().Contains(slot))slot=manager.GetNextAvailableSlot();
        manager.SetSlot(slot);
        return manager.CurrentSlot==slot;
    }

    // Keep the native name prompt and scene creation. The staged menu only
    // changes slots after Create, so Back doesn't strand a half-created room.
    // Before releasing the current root, save the departing owner's real slot.
    // The normal game then loads the new slot, without running fixture code.
    private static bool BeforeSlot(SaveManager __instance, int slotIndex)
    {
        pendingNewSlot=-1;
        if (leaving) return true;
        if (buildingUp && building?.Bound != true)
        {
            // No detached objects can be collected after disposal. Let stock
            // SetSlot save the original room before it loads the next one.
            var previous=building;
            building=null; buildingUp=false;
            previous?.Dispose();
            return true;
        }
        if (building == null) return true;
        if (!building.PrepareNativeExit()) return false;
        Leave();
        return true;
    }

    private static void AfterSlot(int slotIndex)
    {
        var scene=SceneManager.GetActiveScene();
        if(scene.name=="Main" && SaveManager.Instance.CurrentSlot==slotIndex && building==null)
        {
            leaving=true;
            leavingScene=scene.handle;
        }
    }

    private static bool BeforeQuit()
    {
        if (building == null) return true;
        if (!building.PrepareNativeExit()) return false;
        Leave();
        return true;
    }

    private static void Leave()
    {
        leaving = true;
        leavingScene = SceneManager.GetActiveScene().handle;
        var previous = building;
        building = null;
        previous?.Dispose();
    }

    internal static void SceneLeft()
    {
        var previous = building;
        building = null;
        previous?.Dispose();
        attemptedScene=-1;
        attemptedSlot=-1;
        leaving = false;
        pendingNewSlot=-1;
    }

    internal static Vector3 ToLocal(Vector3 p)=>building?.ToLocal(p)??p;
    internal static bool SharedDoorSurface(Transform t)=>building?.SharedDoorSurface(t)==true;
    internal static bool SharedDoor(Interactable_door obj,out DoorEndpoint endpoint)
    {
        endpoint=null;
        return building?.TrySharedDoor(obj,out endpoint)==true;
    }
    internal static bool SyncingDoors=>building?.SyncingDoors==true;
    internal static bool OpenSharedDoor(Interactable_door door,DoorEndpoint from,DoorEndpoint to)=>
        building?.OpenSharedDoor(door,from,to)==true;

    internal static void CheckElevatorRoute(IEnumerable<int> slots)
    {
        if(building==null || slots.Any(slot=>!building.HasRoom(slot)))ReloadForNewConnection();
    }

    internal static bool ReloadForNewConnection()
    {
        if(building==null)
        {
            attemptedScene=-1; attemptedSlot=-1;
            return true;
        }
        if(!building.PrepareNativeExit())return false;
        int slot=SaveManager.Instance.CurrentSlot;
        Leave();
        SaveManager.Instance.SetSlot(slot);
        SteamShelf.SceneLoader.LoadMainScene();
        return true;
    }

    internal static async void Tick()
    {
        if (!enabled) return;
        var scene = SceneManager.GetActiveScene();
        if (leaving && scene.handle != leavingScene) leaving = false;
        if (buildingUp || leaving || scene.name != "Main") return;
        if (building != null)
        {
            if (building.Bound){MultiRoomStairs.Observe(SaveManager.Instance.CurrentSlot);building.Tick();}
            else { building.Dispose(); building=null; }
            return;
        }
        if (!SaveManager.HasInstance() || !RoomDataManager.HasInstance() ||
            RoomDataManager.Instance.IsSpawningRoom || !PlaceableManager.HasInstance() ||
            !PlaceableManager.Instance.HasLoadedData || !ItemManager.HasInstance() ||
            !ItemManager.Instance.HasLoadedData || ElevatorRuntime.HasPendingArrival) return;
        int slot = SaveManager.Instance.CurrentSlot;
        if(slot<0)return;
        if(attemptedScene==scene.handle && attemptedSlot==slot)
        {
            MultiRoomStairs.Observe(slot);
            return;
        }
        attemptedScene = scene.handle;
        attemptedSlot = slot;
        ResidentSession next = null;
        var candidate=MultiRoomStairs.Candidate(slot);
        try
        {
            var index=new BuildingIndex();
            var plan=index.Plan(slot,candidate);
            if(plan.Rooms.Count<=1)
            {
                if(candidate!=null)throw new InvalidOperationException("The stair rooms no longer align.");
                return;
            }
            buildingUp = true;
            building = next = new ResidentSession(index,plan,slot);
            await next.Build(candidate?.Lower.Token);
            if(candidate!=null)MultiRoomStairs.FinishValidation(candidate,true);
        }
        catch (Exception ex)
        {
            if (building == next) building = null;
            next?.Dispose();
            if(candidate!=null)
            {
                MultiRoomStairs.FinishValidation(candidate,false);
                attemptedScene=-1; attemptedSlot=-1;
                LinkMenu.ShowMessage("Stairs not saved: "+ex.GetBaseException().Message);
            }
            MelonLogger.Warning("[MultiRoom] Continuous stairs unavailable; keeping normal room travel: " + ex.GetBaseException().Message);
        }
        finally { buildingUp = false; }
    }
}
#endif
