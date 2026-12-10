#if MULTIROOM_V2
using HarmonyLib;
using SteamShelf.Items;
using SteamShelf.Save;
using SteamShelf.Placeables;
using SteamShelf.PlayerTools;
using UnityEngine;

namespace BoxroomMultiRoom;

// Preserve the legacy IDs without requiring a second catalogue or model loader.
internal static class ResidentStairCatalogue
{
    internal const string UpId = "GhostRoom_StairsUp_v1", DownId = "GhostRoom_StairsDown_v1";
    private static PlaceableData suppliedUp, suppliedDown;
    private static Sprite upIcon, downIcon;
    internal static bool IsStair(string id) => id == UpId || id == DownId;
    private static bool IsSupplied(PlaceableData data) =>
        data != null && (ReferenceEquals(data, suppliedUp) || ReferenceEquals(data, suppliedDown));
    internal static bool AllowLegacyWrapper(PlaceableData __0) => !OwnsModel(__0);
    private static bool OwnsModel(PlaceableData data) =>
        data != null && IsStair(data.ID) && (IsSupplied(data) ||
            PlayerToolController.HasInstance() && PlayerToolController.Instance.CurrentItem==data &&
            PlayerToolController.Instance.TryGetCurrentToolAsType<ObjectPlacementTool>(out _));

    [HarmonyPatch(typeof(ModsPlaceableLoader), nameof(ModsPlaceableLoader.LoadPlaceableData))]
    private static class Items
    {
        private static void Postfix(ref Task<List<PlaceableData>> __result)
        {
            __result = Register(__result);
        }

        private static async Task<List<PlaceableData>> Register(Task<List<PlaceableData>> pending)
        {
            var items = await pending ?? new List<PlaceableData>();
            Add(items, UpId, "Stairs Up", ref suppliedUp);
            Add(items, DownId, "Stairs Down", ref suppliedDown);
            return items;
        }

        private static void Add(List<PlaceableData> items, string id, string name, ref PlaceableData supplied)
        {
            var existing = items.Find(x => x != null && x.ID == id);
            if (existing != null) { existing.DisplayName = name; return; }
            if (supplied == null)
            {
                supplied = ScriptableObject.CreateInstance<PlaceableData>();
                supplied.ID = id;
                supplied.DisplayName = name;
                supplied.IsLoadedFromMod = true;
                supplied.ModScale = 1f;
                supplied.PlacementType = PlacementType.Furniture;
                supplied.SetToolType(EToolType.Placeable);
            }
            items.Add(supplied);
        }
    }

    [HarmonyPatch(typeof(PlaceableManager), nameof(PlaceableManager.InstantiatePlaceableAsync), typeof(PlaceableData))]
    private static class Model
    {
        private static bool Prefix(PlaceableData data, ref Task<GameObject> __result)
        {
            if (!OwnsModel(data)) return true;

            bool down = data.ID == DownId;
            float rise = NativeBuildingGeometry.MeasurePitch(RoomDataManager.HasInstance() ? RoomDataManager.Instance.Floor : null);
            var root = new GameObject(data.DisplayName + " placement");
            root.AddComponent<PlacementTag>().PlaceableData = data;
            var flight=NativeBuildingGeometry.MakeStairs(root.transform, down ? -rise : 0f, down ? 0f : rise,
                null, null, Vector3.zero, Vector3.left, solid: false);
            // The real floor remains solid until both ends are committed. A
            // descending model sits below it, so mark the opening on top.
            if(down)
            {
                void Mark(Vector3 pos,Vector3 size)
                {
                    var line=GameObject.CreatePrimitive(PrimitiveType.Cube);
                    line.name="Stairs Down opening outline";
                    line.transform.SetParent(flight,false);
                    line.transform.localPosition=pos;
                    line.transform.localScale=size;
                    line.GetComponent<BoxCollider>().enabled=false;
                }
                foreach(float side in new[]{-.68f,.68f})
                    Mark(new Vector3(side,.07f,0),new Vector3(.05f,.04f,2.96f));
                foreach(float end in new[]{-1.46f,1.46f})
                    Mark(new Vector3(0,.07f,end),new Vector3(1.38f,.04f,.05f));
            }
            __result = Task.FromResult(root);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlaceableManager), nameof(PlaceableManager.GetSpriteAsync), typeof(PlaceableData))]
    private static class Card
    {
        private static bool Prefix(PlaceableData data, ref Task<Sprite> __result)
        {
            if (!IsSupplied(data)) return true;
            __result = Task.FromResult(data.ID == UpId ? upIcon ??= Icon(true) : downIcon ??= Icon(false));
            return false;
        }
    }

    [HarmonyPatch(typeof(ObjectPlacer), nameof(ObjectPlacer.UpdatePlacement))]
    private static class Preview
    {
        private static void Postfix(ObjectPlacer __instance, GameObject ___preview, ref bool ___valid)
        {
            if (!PlayerToolController.HasInstance() || !SaveManager.HasInstance() ||
                PlayerToolController.Instance.ObjectPlacer != __instance ||
                PlayerToolController.Instance.CurrentItem is not PlaceableData item ||
                !IsStair(item.ID) || ___preview == null || !___preview.activeSelf) return;
            var pos = ___preview.transform.position;
            pos.x = Mathf.Round(pos.x);
            pos.z = Mathf.Round(pos.z);
            float yaw = Mathf.Round(___preview.transform.eulerAngles.y / 90f) * 90f;
            ___preview.transform.localScale = Vector3.one;
            ___preview.transform.SetPositionAndRotation(pos, Quaternion.Euler(0, yaw, 0));
            bool valid=___valid && MultiRoomStairs.ColourValid(MultiRoomStairs.GetPose(item,__instance));
            __instance.ShowPreviewAtPosition(pos,Quaternion.Euler(0,yaw,0),valid);
            ___valid=valid;
        }
    }

    [HarmonyPatch(typeof(ObjectPlacer), nameof(ObjectPlacer.Begin))]
    private static class SeedYaw
    {
        private static void Postfix(ObjectPlacer __instance,ref float ___currentRotationY,ref float ___targetRotationY)
        {
            if(PlayerToolController.HasInstance() && PlayerToolController.Instance.ObjectPlacer==__instance &&
                MultiRoomStairs.TryGetDraftYaw(PlayerToolController.Instance.CurrentItem as PlaceableData,out float yaw))
                ___currentRotationY=___targetRotationY=yaw;
        }
    }

    [HarmonyPatch(typeof(ObjectPlacementTool), "Place")]
    private static class Place
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix()
        {
            if(!PlayerToolController.HasInstance() || !SaveManager.HasInstance() ||
               PlayerToolController.Instance.CurrentItem is not PlaceableData item || !IsStair(item.ID))return true;
            var placer=PlayerToolController.Instance.ObjectPlacer;
            if(placer.IsValid)MultiRoomStairs.Place(MultiRoomStairs.GetPose(item,placer,commit:true));
            return false;
        }
    }

    private static Sprite Icon(bool up)
    {
        const int size = 64;
        var pixels = new Color32[size * size];
        for (int i=0; i<5; i++)
        {
            int x = 7 + 10*i, y = 11 + 7*(up ? i : 4-i);
            for (int row=9; row<y+3; row++)
                for (int col=x; col<x+10; col++)
                    pixels[row*size+col] = row>=y ? new Color32(201,161,105,255) : new Color32(123,82,52,255);
        }
        var image = new Texture2D(size,size,TextureFormat.RGBA32,false);
        image.SetPixels32(pixels);
        image.Apply(false,true);
        return Sprite.Create(image,new Rect(0,0,size,size),new Vector2(.5f,.5f));
    }
}
#endif
