using HarmonyLib;
using SteamShelf.Placeables;
using SteamShelf.Items;
using SteamShelf.PlayerTools;
using UnityEngine;

namespace BoxroomMultiRoom;

// Native Mods catalogue entry. The stock placement preview is disposable; the
// confirmed stop is persisted by MultiRoom, never as an extra BOXROOM prop.
internal static class ElevatorCatalogue
{
    internal const string Id = "MultiRoom_Elevator";
    private static Sprite icon;
    private static ObjectPlacer previewOwner;
    private static ElevatorStop candidate;
    private static int candidateFrame = -1;

    private static bool IsElevator(PlaceableData data) => data != null && data.ID == Id;
    private static bool Selected(ObjectPlacer placer) => PlayerToolController.HasInstance() &&
        PlayerToolController.Instance.ObjectPlacer == placer &&
        IsElevator(PlayerToolController.Instance.CurrentItem as PlaceableData) &&
        PlayerToolController.Instance.TryGetCurrentToolAsType<ObjectPlacementTool>(out _);

    [HarmonyPatch(typeof(ModsPlaceableLoader), nameof(ModsPlaceableLoader.LoadPlaceableData))]
    private static class Items
    {
        private static void Postfix(ref Task<List<PlaceableData>> __result)
        {
            if (ElevatorRuntime.HasAsset()) __result = Add(__result);
        }

        private static async Task<List<PlaceableData>> Add(Task<List<PlaceableData>> original)
        {
            var items = await original ?? new List<PlaceableData>();
            if (!items.Any(IsElevator))
            {
                var item = ScriptableObject.CreateInstance<PlaceableData>();
                item.ID = Id;
                item.DisplayName = "Elevator";
                item.IsLoadedFromMod = true;
                item.PlacementType = PlacementType.WallMounted;
                items.Add(item);
            }
            return items;
        }
    }

    [HarmonyPatch(typeof(PlaceableManager), nameof(PlaceableManager.InstantiatePlaceableAsync), typeof(PlaceableData))]
    private static class Model
    {
        private static bool Prefix(PlaceableData data, ref Task<GameObject> __result)
        {
            if (!IsElevator(data)) return true;
            __result = ElevatorRuntime.PreviewModel(data);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlaceableManager), nameof(PlaceableManager.GetSpriteAsync), typeof(PlaceableData))]
    private static class Card
    {
        private static bool Prefix(PlaceableData data, ref Task<Sprite> __result)
        {
            if (!IsElevator(data)) return true;
            if (icon == null) icon = MakeIcon();
            __result = Task.FromResult(icon);
            return false;
        }
    }

    private static Sprite MakeIcon()
    {
        const int size = 128;
        var pixels = new Color32[size * size];
        void Rect(int x, int y, int w, int h, byte r, byte g, byte b)
        {
            var color = new Color32(r, g, b, 255);
            for (int j = y; j < y + h; j++)
                for (int i = x; i < x + w; i++) pixels[j * size + i] = color;
        }
        Rect(22, 13, 80, 103, 56, 63, 65);
        Rect(28, 17, 68, 92, 157, 167, 166);
        Rect(34, 18, 56, 83, 74, 83, 83);
        Rect(36, 19, 25, 80, 173, 182, 180);
        Rect(63, 19, 25, 80, 147, 159, 157);
        Rect(63, 19, 2, 80, 198, 205, 202);
        Rect(101, 48, 12, 21, 87, 94, 93);
        Rect(105, 55, 4, 6, 245, 204, 96);
        Rect(25, 13, 74, 4, 114, 127, 126);
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        texture.SetPixels32(pixels);
        texture.Apply(false, true);
        return Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(.5f, .5f));
    }

    [HarmonyPatch(typeof(ObjectPlacer), nameof(ObjectPlacer.UpdatePlacement))]
    private static class Preview
    {
        private static void Postfix(ObjectPlacer __instance, GameObject ___preview, ref bool ___valid)
        {
            if (!Selected(__instance)) return;
            previewOwner = __instance;
            candidate = null;
            if (___preview == null || !___preview.activeSelf) return;
            var player = PlayerToolController.Instance.CharacterController;
            bool valid = ElevatorRuntime.TryCataloguePose(player, out var pose, out var pos, out var rot);
            ___preview.transform.localScale = Vector3.one;
            if (pose != null)
                __instance.ShowPreviewAtPosition(pos, rot, valid);
            else
                ___preview.SetActive(false);
            ___valid = valid;
            candidate = valid ? pose : null;
            candidateFrame = Time.frameCount;
        }
    }

    [HarmonyPatch(typeof(ObjectPlacementTool), "Place")]
    private static class Confirm
    {
        private static bool Prefix()
        {
            if (!PlayerToolController.HasInstance()) return true;
            var controller = PlayerToolController.Instance;
            if (!IsElevator(controller.CurrentItem as PlaceableData)) return true;
            // No stock Instantiate/SaveState; no extra prop is created or saved on cancel.
            if (previewOwner == controller.ObjectPlacer && candidateFrame == Time.frameCount && candidate != null)
            {
                var stop = candidate;
                candidate = null;
                previewOwner = null;
                ElevatorRuntime.PlaceCatalogueElevator(stop, controller);
            }
            return false;
        }
    }
}
