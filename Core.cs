using MelonLoader;
using SteamShelf;
using SteamShelf.Save;
using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: MelonInfo(typeof(BoxroomMultiRoom.Core), "Boxroom MultiRoom", "2.0.0-beta.1", "MidgetBrony")]
[assembly: MelonGame(null, "BOXROOM")]

namespace BoxroomMultiRoom
{
    /// <summary>
    /// MelonLoader entry point. It owns the mod lifecycle and performs save-slot
    /// transitions requested by linked doors.
    /// </summary>
    public class Core : MelonMod
    {
        internal static Core Instance { get; private set; }

        /// <summary>
        /// Loads persisted links once MelonLoader has initialized the mod.
        /// </summary>
        public override void OnInitializeMelon()
        {
            Instance = this;
            DoorLinkManager.Initialize();
#if MULTIROOM_V2
            ResidentBuilding.Init();
#endif
            ElevatorRuntime.Init();
        }

        private static int departureScene=-1;
        private static float doorTimeout;
        public override void OnUpdate()
        {
            FinishDoorArrival();
#if MULTIROOM_V2
            ResidentBuilding.Tick();
            // ElevatorRuntime picks its active landing from the same resident
            // owner as the native build tools, or keeps ordinary slot travel.
#endif
            ElevatorRuntime.Update();
        }

#if MULTIROOM_V2
        public override void OnSceneWasUnloaded(int buildIndex,string sceneName) { if(sceneName=="Main") ResidentBuilding.SceneLeft(); }
#endif

        /// <summary>
        /// Changes BOXROOM's active save slot and reloads its main scene.
        /// Pending cross-scene state must be stored outside scene objects because
        /// Unity destroys those objects during the reload.
        /// </summary>
        internal static bool LoadSlot(int slot)
        {
            try
            {
                if (SaveManager.Instance == null)
                {
                    MelonLogger.Warning("[MultiRoom] SaveManager is not available.");
                    return false;
                }

                if (SaveManager.Instance.CurrentSlot == slot)
                {
                    MelonLogger.Warning($"[MultiRoom] Already in Slot_{slot}.");
                    return false;
                }


                // SetSlot saves the room being left before changing slots.
                SaveManager.Instance.SetSlot(slot);
                if(SaveManager.Instance.CurrentSlot!=slot)return false;
                if(PendingTeleport.HasDestination)
                {
                    departureScene=SceneManager.GetActiveScene().handle;
                    doorTimeout=Time.realtimeSinceStartup+180f;
                }
                SceneLoader.LoadMainScene();
                return true;
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[MultiRoom] Failed to load Slot_{slot}: {ex}");
                PendingTeleport.Clear();
                return false;
            }
        }

        /// <summary>
        /// Waits for BOXROOM to finish constructing the new room before moving the
        /// player. Checking IsSpawningRoom avoids racing the game's own spawn logic.
        /// </summary>
        private static void FinishDoorArrival()
        {
            if(!PendingTeleport.HasDestination)return;
            if(Time.realtimeSinceStartup>doorTimeout){PendingTeleport.Clear();return;}
            var target=PendingTeleport.Destination;
            var scene=SceneManager.GetActiveScene();
            if(scene.name!="Main" || scene.handle==departureScene || !SaveManager.HasInstance() ||
               SaveManager.Instance.CurrentSlot!=target.Slot || !RoomDataManager.HasInstance() ||
               RoomDataManager.Instance.IsSpawningRoom)return;
            var player=UnityEngine.Object.FindAnyObjectByType<FirstPersonController>();
            if(player==null)return;
            PendingTeleport.Clear();
            player.Teleport(DoorRuntime.GetSpawnPosition(RoomDataManager.Instance,target));
            float yaw=DoorRuntime.GetArrivalYaw(target.Facing);
            HarmonyLib.AccessTools.Field(typeof(FirstPersonController),"yaw")?.SetValue(player,yaw);
            player.transform.rotation=Quaternion.Euler(0,yaw,0);
        }
    }
}
