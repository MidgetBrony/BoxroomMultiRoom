using GLTFast;
using HarmonyLib;
using MelonLoader;
using ModsPanel;
using SteamShelf;
using SteamShelf.Rooms;
using SteamShelf.Placeables;
using SteamShelf.PlayerTools;
using SteamShelf.Save;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Networking;

namespace BoxroomMultiRoom;

public sealed class ElevatorLandingControl : MonoBehaviour, IInteractable
{
    internal ElevatorStop Stop;
    internal AnimationClip Clip;
    internal GameObject ClipRoot;
    internal float Door, Target;
    internal string RecessKey;

    private void OnDestroy()
    {
        if (RecessKey != null) ElevatorRecess.Detach(RecessKey);
    }

    public void OnInteract() => ElevatorRuntime.Open(this);
    public void OnAlternateInteract() => ElevatorRuntime.Edit(this);

    internal void Tick()
    {
        if (Clip == null || ClipRoot == null || Door == Target) return;
        Door = Mathf.MoveTowards(Door, Target, Time.unscaledDeltaTime / .75f);
        Sample();
    }

    internal void Sample() => Clip?.SampleAnimation(ClipRoot, Mathf.Lerp(.0416667f, 2.9f, Door));
}

public sealed class ElevatorCallControl : MonoBehaviour, IInteractable
{
    internal ElevatorLandingControl Landing;
    public void OnInteract() => ElevatorRuntime.Open(Landing);
    public void OnAlternateInteract() => ElevatorRuntime.Edit(Landing);
}

public static class ElevatorRuntime
{
    private const string Owner = "Rusty.BoxroomMultiRoom.Elevator";
    private static readonly Dictionary<string, ElevatorLandingControl> Active = new();
    private static readonly System.Reflection.FieldInfo Yaw = AccessTools.Field(typeof(FirstPersonController), "yaw");
    private static readonly System.Reflection.FieldInfo Pitch = AccessTools.Field(typeof(FirstPersonController), "pitch");
    private static ElevatorStore store;
    private static GltfImport asset;
    private static bool assetFailed;
    private static int sceneHandle = int.MinValue, roomSlot = -1, generation;
    private static ModMenu menu;
    private static ElevatorLandingControl departing;
    private static ElevatorStop arrival;
    private static float departTime, timeout, closeArrival;
    private static int departureScene;
    private static ElevatorLandingControl arriving;
    private static AudioClip cue;
    private static GameObject cueHost;
    private static bool audioLoading;
    private const float WallStandOff = .08f;
    private const string ModelResource = "MultiRoom.ElevatorLanding.glb";

    // Resident rooms use real route slot keys while the scoped gameplay
    // adapter can bind a separate save context. Null means ordinary MultiRoom.
    internal sealed class ResidentDeck
    {
        internal int Slot;
        internal RoomDataManager Grid;
        internal Transform Root;
    }
    private static ResidentDeck[] residentDecks;
    private static Func<int> occupiedSlot;
    private static Func<int,bool> activateDeck;
    private static ElevatorStore EditingStore=>store;
    internal static bool HasPendingArrival=>arrival!=null;
    internal static IEnumerable<(int From,int To)> ResidentRouteLinks()
    {
        if(store==null)yield break;
        foreach(var route in store.Data.Stops.Where(s=>s.RoomStamp==RoomStamp(s.Slot)).GroupBy(s=>s.Route))
        {
            var slots=route.Select(s=>s.Slot).Distinct().ToArray();
            for(int i=1;i<slots.Length;i++)yield return (slots[0],slots[i]);
        }
    }

    internal static void AttachResidentDecks(ResidentDeck[] decks,Func<int> occupied,Func<int,bool> activate)
    {
        ClearVisuals();
        CloseMenu();
        departing=null; arrival=null; lateOpen=null;

        residentDecks=decks; occupiedSlot=occupied; activateDeck=activate;
        roomSlot=occupied();
        sceneHandle=SceneManager.GetActiveScene().handle;
        RefreshResident();
    }
    internal static void DetachResidentDecks()
    {
        if(residentDecks==null)return;
        ClearVisuals();
        CloseMenu();
        departing=null; arrival=null; lateOpen=null;
        residentDecks=null; occupiedSlot=null; activateDeck=null; roomSlot=-1;
    }
    private static ResidentDeck Deck(int slot)=>residentDecks?.FirstOrDefault(d=>d.Slot==slot);

    private static string Folder => Path.Combine(Application.persistentDataPath, "MultiRoom");
    private static ElevatorData Data => EditingStore.Data;

    internal static void Init()
    {
        store = new ElevatorStore(Path.Combine(Folder, "ElevatorRoutes.json"));
        try { store.Load(); }
        catch (Exception ex) { MelonLogger.Error("[MultiRoom] Elevator routes were not loaded: " + ex.Message); }
    }

    private static long RoomStamp(int slot)
    {
        if (slot < 0 || !SaveManager.HasInstance()) return 0;
        try
        {
            string path = SaveManager.Instance.GetSlotDirectory(slot);
            if (string.IsNullOrEmpty(path)) return 0;
            var dir = new DirectoryInfo(path);
            return dir.Exists && File.Exists(Path.Combine(dir.FullName, "RoomState.json"))
                ? dir.CreationTimeUtc.Ticks : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    internal static void Update()
    {
        if (store == null) return;
        if(residentDecks!=null){UpdateResident();return;}
        var scene = SceneManager.GetActiveScene();
        var room = RoomDataManager.HasInstance() ? RoomDataManager.Instance : null;
        int slot = SaveManager.HasInstance() ? SaveManager.Instance.CurrentSlot : -1;
        if (scene.name != "Main" || slot < 0 || room == null || room.IsSpawningRoom)
        {
            if (roomSlot >= 0)
            {
                ClearVisuals();
                CloseMenu();
                roomSlot = -1;
            }
            CheckArrivalTimeout();
            return;
        }

        if (slot != roomSlot || scene.handle != sceneHandle)
        {
            ClearVisuals();
            CloseMenu();
            roomSlot = slot;
            sceneHandle = scene.handle;
            Refresh();
        }

        foreach (var stop in Active.Values) if (stop != null) stop.Tick();
        if (arriving != null && Time.realtimeSinceStartup >= closeArrival)
        {
            arriving.Target = 0;
            arriving = null;
        }

        if (departing != null && Time.realtimeSinceStartup >= departTime)
        {
            var source = departing;
            departing = null;
            if (arrival == null || !Wall(room, source.Stop, out _) || !ValidDestination(source.Stop, arrival.Id, out var target)
                || !Core.LoadSlot(target.Slot))
            {
                arrival = null;
                LinkMenu.ShowMessage("The elevator could not reach that floor.");
            }
            return;
        }
        if (arrival != null)
        {
            if (scene.handle != departureScene && slot == arrival.Slot)
            {
                var player = UnityEngine.Object.FindAnyObjectByType<FirstPersonController>();
                if (player != null)
                {
                    var target = arrival;
                    arrival = null;
                    if (target.RoomStamp == RoomStamp(slot) && Wall(room, target, out _)
                        && TrySpawn(room, target, player, out var spawn))
                    {
                        player.Teleport(spawn);
                        // The controller writes its cached yaw back every look update.
                        // Use the destination wall's heading, not a relative camera flip.
                        float heading = ElevatorStop.ExitYaw(target.Facing);
                        Yaw?.SetValue(player, heading);
                        player.transform.rotation = Quaternion.Euler(0f, heading, 0f);
                        if (player.playerCamera != null)
                        {
                            player.playerCamera.transform.localRotation = Quaternion.identity;
                            Pitch?.SetValue(player, 0f);
                        }
                        lateOpen = target.Id;
                        lateOpenUntil = Time.realtimeSinceStartup + 4f;
                        if (Active.TryGetValue(target.Id, out arriving) && arriving != null)
                        {
                            lateOpen = null;
                            arriving.Target = 1;
                            closeArrival = Time.realtimeSinceStartup + 2.3f;
                        }
                    }
                    else LinkMenu.ShowMessage("Elevator landing blocked or removed. Arrived at the room's normal spawn.");
                }
            }
            CheckArrivalTimeout();
            return;
        }

    }

    private static async void RefreshResident()
    {
        int token=generation;
        var decks=residentDecks;
        try
        {
            if(!HasAsset() || !await PrepareModel() || token!=generation || residentDecks!=decks)return;
            foreach(var deck in decks)
                foreach(var stop in Data.Stops.Where(s=>s.Slot==deck.Slot && s.RoomStamp==RoomStamp(deck.Slot)))
                {
                    if(token!=generation || residentDecks!=decks)return;
                    if(deck.Root!=null && Wall(deck.Grid,stop,out var edge))
                        await CreateVisual(stop,token,edge,deck.Grid,deck.Root);
                }
        }
        catch(Exception ex){MelonLogger.Error("[MultiRoom] Could not build resident elevator landing: "+ex.Message);}
    }

    private static void UpdateResident()
    {
        if(SceneManager.GetActiveScene().handle!=sceneHandle){DetachResidentDecks();return;}
        int occupied=occupiedSlot();
        if(roomSlot!=occupied)
        {
            CloseMenu();
            if(departing!=null){departing.Target=0;departing=null;arrival=null;}
            roomSlot=occupied;
        }
        foreach(var stop in Active.Values)if(stop!=null)stop.Tick();
        if(arriving!=null && Time.realtimeSinceStartup>=closeArrival){arriving.Target=0;arriving=null;}
        if(departing==null || Time.realtimeSinceStartup<departTime)return;
        var source=departing;
        var planned=arrival;
        departing=null; arrival=null;
        if(planned==null || !ValidDestination(source.Stop,planned.Id,out var target))return;
        var from=Deck(source.Stop.Slot);
        var to=Deck(target.Slot);
        if(to==null)
        {
            if(from!=null && Wall(from.Grid,source.Stop,out _) && Core.LoadSlot(target.Slot))
                arrival=target; // The resident teardown releases the old landing.
            else LinkMenu.ShowMessage("The elevator could not reach that floor.");
            return;
        }
        var player=UnityEngine.Object.FindAnyObjectByType<FirstPersonController>();
        if(from==null || to==null || player==null || !Wall(from.Grid,source.Stop,out _) ||
            !Wall(to.Grid,target,out _) || !TrySpawn(to.Grid,target,player,out var at,to.Root) ||
            !activateDeck(target.Slot))
        {
            LinkMenu.ShowMessage("The elevator could not reach that floor.");
            return;
        }
        roomSlot=target.Slot;
        player.Teleport(at);
        float heading=ElevatorStop.ExitYaw(target.Facing);
        Yaw?.SetValue(player,heading);
        player.transform.rotation=Quaternion.Euler(0,heading,0);
        if(player.playerCamera!=null)player.playerCamera.transform.localRotation=Quaternion.identity;
        Pitch?.SetValue(player,0f);
        if(Active.TryGetValue(target.Id,out arriving) && arriving!=null)
        {
            arriving.Target=1;
            closeArrival=Time.realtimeSinceStartup+2.3f;
        }
    }

    private static void CheckArrivalTimeout()
    {
        if (arrival == null || Time.realtimeSinceStartup < timeout) return;
        arrival = null;
        departing = null;
    }

    private static void ClearVisuals()
    {
        generation++;
        ElevatorRecess.RestoreAll();
        foreach (var landing in Active.Values)
            if (landing != null) UnityEngine.Object.Destroy(landing.gameObject);
        Active.Clear();
        arriving = null;
    }

    private static Vector3 Inward(ElevatorStop stop) => -GridUtility.GetEdgeOffset((Facing)stop.Facing) * 2f;
    // Along is in world X for north/south walls, world Z for east/west.
    private static Vector3 Lateral(ElevatorStop stop) => stop.Facing % 2 == 0 ? Vector3.right : Vector3.forward;
    private static Vector3 Anchor(ElevatorStop stop) =>
        new Vector3(stop.X, 0, stop.Z) + GridUtility.GetEdgeOffset((Facing)stop.Facing)
        + Lateral(stop) * stop.Along + Inward(stop) * stop.Depth;

    private static bool Wall(RoomDataManager room, ElevatorStop stop, out GameObject edge)
    {
        edge = null;
        var tile = new Vector2Int(stop.X, stop.Z);
        if (!room.InBounds(tile) || room.GetRoomID(tile) <= 0 || !room.TryGetBlock(tile, out var block)) return false;
        var type = block.EdgeTypes[stop.Facing];
        if (type != EdgeType.Wall && type != EdgeType.ExteriorWall) return false;
        edge = block.EdgeObjects[stop.Facing];
        return edge != null;
    }

    private static bool TrySpawn(RoomDataManager room, ElevatorStop stop, FirstPersonController player, out Vector3 result, Transform residentRoot=null)
    {
        var inward = Inward(stop);
        var lateral = Lateral(stop);
        var start = Anchor(stop);
        var cc = player.GetComponent<CharacterController>();
        float radius = Mathf.Clamp(cc != null ? cc.radius : .3f, .2f, .45f);
        foreach (float distance in new[] { .85f, 1.3f, 1.75f })
        foreach (float side in new[] { 0f, -.35f, .35f })
        {
            var point = start + inward * distance + lateral * side;
            var tile = new Vector2Int(Mathf.RoundToInt(point.x), Mathf.RoundToInt(point.z));
            if (!room.InBounds(tile) || room.GetRoomID(tile) != room.GetRoomID(new Vector2Int(stop.X, stop.Z))) continue;
            if (!room.TryGetBlock(tile, out var block) || block.FloorObject == null) continue;
            if(residentRoot!=null) point=residentRoot.TransformPoint(point);
            // A floor object can remain in the native grid when Ghost Room hid its collider.
            if (!Physics.Raycast(point + Vector3.up * .5f, Vector3.down, out var floor, .75f, ~0, QueryTriggerInteraction.Ignore)
                || !floor.transform.IsChildOf(block.FloorObject.transform)) continue;
            Vector3 basePoint = new Vector3(point.x, floor.point.y, point.z);
            var colliders = Physics.OverlapCapsule(basePoint + Vector3.up * (radius + .08f),
                basePoint + Vector3.up * (1.92f - radius), radius, ~0, QueryTriggerInteraction.Ignore);
            if (colliders.Any(c => !c.transform.IsChildOf(player.transform))) continue;
            result = basePoint + Vector3.up * 1.1f;
            return true;
        }
        result = default;
        return false;
    }

    internal static bool HasAsset() => !assetFailed &&
        typeof(Core).Assembly.GetManifestResourceInfo(ModelResource) != null;

    private static async void Refresh()
    {
        if(residentDecks!=null){RefreshResident();return;}
        int token = generation;
        var room = RoomDataManager.HasInstance() ? RoomDataManager.Instance : null;
        if (!HasAsset() || room == null) return;
        long stamp = RoomStamp(roomSlot);
        var stops = Data.Stops.Where(s => s.Slot == roomSlot && s.RoomStamp == stamp && Wall(room, s, out _)).ToArray();
        if (stops.Length == 0) return;
        try
        {
            if (!await PrepareModel() || token != generation || room == null) return;
            foreach (var stop in stops)
            {
                if (token != generation || room == null) return;
                if (!Wall(room, stop, out var edge)) continue;
                await CreateVisual(stop, token, edge, room);
            }
        }
        catch (Exception ex) { MelonLogger.Error("[MultiRoom] Could not build elevator landing: " + ex.Message); }
    }

    private static Task<bool> loadingModel;
    private static Task<bool> PrepareModel() => loadingModel ??= LoadModel();
    private static async Task<bool> LoadModel()
    {
        var candidate = new GltfImport();
        try
        {
            using var input = typeof(Core).Assembly.GetManifestResourceStream(ModelResource);
            using var bytes = new MemoryStream();
            input.CopyTo(bytes);
            if (!await candidate.Load(bytes.ToArray(), importSettings: new ImportSettings { AnimationMethod = AnimationMethod.Legacy }))
                throw new InvalidDataException("GLB import failed.");
            if (candidate.GetAnimationClips()?.Any(c => c.legacy && c.length >= 2.9f) != true)
                throw new InvalidDataException("Sliding door animation is missing.");
            asset = candidate;
            return true;
        }
        catch (Exception ex)
        {
            assetFailed = true;
            candidate.Dispose();
            MelonLogger.Error("[MultiRoom] Elevator model: " + ex.Message);
            return false;
        }
    }

    // Read-only bridge for Ghost Room and other offscreen previews. The caller
    // provides only its own cloned walls, not native room objects or colliders.
    public static async Task<int> AddPortalElevators(int slot, Transform parent,
        Func<Vector2Int,Facing,MeshFilter[]> visibleWalls, Action<Mesh> ownMesh, Func<bool> alive, int layer)
    {
        if (store == null || store.ReadOnly || parent == null || !alive() || !HasAsset()) return 0;
        long stamp=RoomStamp(slot);
        if(stamp==0) return 0;
        var stops=Data.Stops.Where(s=>s.Slot==slot && s.RoomStamp==stamp).Take(24).ToArray();
        if(stops.Length==0 || !await PrepareModel() || parent==null || !alive()) return 0;
        int count=0;
        foreach(var stop in stops)
        {
            var face=(Facing)stop.Facing;
            var til=new Vector2Int(stop.X,stop.Z);
            if(visibleWalls(til,face).Length==0) continue;
            var edgeDir=GridUtility.FacingToDirection(face);
            var side=stop.Facing%2==0 ? new Vector2Int(1,0) : new Vector2Int(0,1);
            var filters=new List<MeshFilter>();
            for(int d=-1; d<=1; d++)
            {
                var tile=til+side*d;
                filters.AddRange(visibleWalls(tile,face));
                filters.AddRange(visibleWalls(tile+edgeDir,GridUtility.Opposite(face)));
            }
            var landing=new GameObject("Portal elevator") { layer=layer };
            landing.transform.SetParent(parent,false);
            landing.transform.SetLocalPositionAndRotation(Anchor(stop)+Inward(stop)*WallStandOff,Quaternion.LookRotation(Inward(stop)));
            bool keep=false;
            try
            {
                var skin=new GameObject("Elevator visual").transform;
                skin.SetParent(landing.transform,false);
                var facade=await AddFacade(skin, animate:false);
                if(facade==null || landing==null || !alive()) return count;
                var closed=asset.GetAnimationClips()?.FirstOrDefault(c=>c.legacy && c.length>=2.9f);
                closed?.SampleAnimation(facade,.0416667f);
                var opening=new GameObject("Elevator wall plane").transform;
                opening.SetParent(landing.transform,false);
                opening.localPosition=Vector3.back*WallStandOff;
                MountCallPanel(facade.transform,landing.transform,null);
                if(ElevatorRecess.CutPortalWalls(opening,filters,ownMesh))
                {
                    skin.localPosition=Vector3.back*(WallStandOff+.175f);
                    AddRecessLiner(opening);
                }
                else AddBacking(landing.transform);
                foreach(var child in landing.GetComponentsInChildren<Transform>(true)) child.gameObject.layer=layer;
                keep=true;
                count++;
            }
            finally { if(!keep && landing!=null) UnityEngine.Object.Destroy(landing); }
        }
        return count;
    }

    private static async Task CreateVisual(ElevatorStop stop, int token, GameObject edge, RoomDataManager room, Transform residentRoot=null)
    {
        var landing = new GameObject("MultiRoom Elevator " + stop.Label);
        // Anchor it to the native edge lifecycle: removing that wall also removes the visual.
        landing.transform.SetParent(edge.transform, true);
        var at=Anchor(stop)+Inward(stop)*WallStandOff;
        landing.transform.SetPositionAndRotation(residentRoot==null ? at : residentRoot.TransformPoint(at), Quaternion.LookRotation(Inward(stop)));
        bool claimed = false;
        try
        {
            var skin = new GameObject("Elevator visual").transform;
            skin.SetParent(landing.transform, false);
            var clipRoot = await AddFacade(skin, animate: true);
            if (clipRoot == null || landing == null || token != generation) return;
            int propLayer = LayerMask.NameToLayer("Prop");
            if (propLayer >= 0) landing.layer = propLayer;
            var nativeDoor = UnityEngine.Object.FindAnyObjectByType<Interactable_door>();
            if (nativeDoor != null)
            {
                var doorCollider = nativeDoor.GetComponentInChildren<Collider>();
                landing.layer = doorCollider != null ? doorCollider.gameObject.layer : nativeDoor.gameObject.layer;
            }
            var control = landing.AddComponent<ElevatorLandingControl>();
            control.Stop = stop;
            control.ClipRoot = clipRoot;
            // We sample the original opening segment, not the model's autoplay loop.
            if (control.ClipRoot.TryGetComponent<UnityEngine.Animation>(out var player))
            {
                player.playAutomatically = false;
                player.Stop();
                player.enabled = false;
            }
            control.Clip = asset.GetAnimationClips().First(c => c.legacy && c.length >= 2.9f);
            control.Sample();
            var opening = new GameObject("Elevator wall plane").transform;
            opening.SetParent(landing.transform, false);
            opening.localPosition = Vector3.back * WallStandOff;
            MountCallPanel(clipRoot.transform, landing.transform, control);
            string recessKey = stop.Id + ":" + landing.GetInstanceID();
            if (ElevatorRecess.TryAttach(recessKey, opening, AdjacentWalls(room, stop)))
            {
                control.RecessKey = recessKey;
                // The original trim reaches 0.18 m in front of the asset origin.
                // Put the front lip at the wall and leave the animated leaves behind it.
                skin.localPosition = Vector3.back * (WallStandOff + .175f);
                AddRecessLiner(opening);
            }
            else AddBacking(landing.transform);

            var box = landing.AddComponent<BoxCollider>();
            box.size = new Vector3(1.64f, 2.28f, .20f);
            box.center = new Vector3(0, 1.12f, .035f);
            Active[stop.Id] = control;
            claimed = true;
            // Handles the first trip, when the GLB might still be instantiating at arrival.
            if (lateOpen == stop.Id && Time.realtimeSinceStartup < lateOpenUntil)
            {
                arriving = control;
                arriving.Target = 1;
                closeArrival = Time.realtimeSinceStartup + 2.3f;
                lateOpen = null;
            }
        }
        finally { if (!claimed && landing != null) UnityEngine.Object.Destroy(landing); }
    }

    private static void MountCallPanel(Transform facade, Transform landing, ElevatorLandingControl control)
    {
        var button = facade.GetComponentsInChildren<Transform>(true)
            .FirstOrDefault(node => node.name == "ElevatorCallingButtons");
        if (button == null) return;

        // Detach the original, non-animated panel before moving the door skin
        // into the recess. Keep its height and side, and attach to the wall face.
        Vector3 original = landing.InverseTransformPoint(button.position);
        var mount = new GameObject("Elevator call panel");
        mount.layer = landing.gameObject.layer;
        mount.transform.SetParent(landing, false);
        mount.transform.localPosition = new Vector3(ElevatorStop.CallPanelSide(original.x),
            original.y, ElevatorStop.CallPanelStandOff - WallStandOff);
        button.SetParent(mount.transform, true);
        button.localPosition = Vector3.zero;
        if (control == null) return; // Portal call panel is visual only.
        var hitbox = mount.AddComponent<BoxCollider>();
        hitbox.center = new Vector3(0, 0, .014f);
        hitbox.size = new Vector3(.17f, .31f, .035f);
        mount.AddComponent<ElevatorCallControl>().Landing = control;
    }

    private static async Task<GameObject> AddFacade(Transform parent, bool animate)
    {
        if (parent == null) return null;
        var mesh = new GameObject("Elevator facade");
        mesh.transform.SetParent(parent, false);
        // glTFast flips glTF X; the source doorway faces +X in glTF coordinates.
        mesh.transform.localRotation = Quaternion.Euler(0, 90f, 0);
        mesh.transform.localScale = new Vector3(.70f, .77f, .70f);
        var instance = new GameObjectInstantiator(asset, mesh.transform, settings: new InstantiationSettings
        {
            Mask = animate ? ComponentType.Mesh | ComponentType.Animation : ComponentType.Mesh
        });
        if (!await asset.InstantiateMainSceneAsync(instance) || parent == null) return null;
        return instance.SceneTransform.gameObject;
    }

    internal static async Task<GameObject> PreviewModel(PlaceableData data)
    {
        var preview = new GameObject("Elevator placement");
        preview.SetActive(false);
        preview.AddComponent<PlacementTag>().PlaceableData = data;
        try
        {
            if (await PrepareModel() && preview != null)
            {
                await AddFacade(preview.transform, animate: false);
                if (preview != null) AddBacking(preview.transform);
            }
        }
        catch (Exception ex)
        {
            assetFailed = true;
            MelonLogger.Error("[MultiRoom] Elevator preview failed: " + ex.Message);
        }
        return preview;
    }

    private static IEnumerable<GameObject> AdjacentWalls(RoomDataManager room, ElevatorStop stop)
    {
        var anchor = Anchor(stop) + Inward(stop) * .23f;
        foreach(float offset in new[] { -.681f, -.4f, -.2f, 0f, .2f, .4f, .681f })
        {
            Vector3 p = anchor + Lateral(stop)*offset;
            var probe = new ElevatorStop { X = Mathf.RoundToInt(p.x), Z = Mathf.RoundToInt(p.z), Facing = stop.Facing };
            if (Wall(room, probe, out var wall)) yield return wall;
        }
    }

    private static Mesh recessLiner;
    private static Material recessMaterial;
    private static void AddRecessLiner(Transform opening)
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
        if (shader == null) return;
        if (recessMaterial == null)
            recessMaterial = new Material(shader) { color = new Color(.115f, .126f, .134f) };
        if (recessLiner == null)
        {
            const float w = ElevatorRecess.HalfWidth + .002f, bot = ElevatorRecess.Bottom - .002f,
                top = ElevatorRecess.Top + .002f, z = ElevatorRecess.Back + .005f, near = .002f;
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            void Panel(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                int i = vertices.Count;
                vertices.AddRange(new[] { a,b,c,d });
                indices.AddRange(new[] { i,i+1,i+2,i,i+2,i+3,i+2,i+1,i,i+3,i+2,i });
            }
            Panel(new(-w,bot,z),new(w,bot,z),new(w,top,z),new(-w,top,z));
            foreach(float x in new[] { -w,w })
                Panel(new(x,bot,z),new(x,bot,near),new(x,top,near),new(x,top,z));
            foreach(float y in new[] { bot,top })
                Panel(new(-w,y,z),new(w,y,z),new(w,y,near),new(-w,y,near));
            recessLiner = new Mesh { name = "Sealed elevator recess" };
            recessLiner.SetVertices(vertices);
            recessLiner.SetTriangles(indices,0);
            recessLiner.RecalculateBounds();
        }
        var liner = new GameObject("Elevator recess lining");
        liner.transform.SetParent(opening,false);
        liner.AddComponent<MeshFilter>().sharedMesh = recessLiner;
        liner.AddComponent<MeshRenderer>().sharedMaterial = recessMaterial;
    }

    private static Mesh backingMesh;
    private static Material backingMaterial;

    // A shallow dark recess behind the animated doors, not a second room or a shaft.
    private static void AddBacking(Transform parent)
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
        if (shader == null) return;
        if (backingMaterial == null)
        {
            backingMaterial = new Material(shader);
            backingMaterial.color = new Color(.10f, .113f, .118f);
        }
        if (backingMesh == null)
        {
            backingMesh = new Mesh { name = "Elevator recess" };
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            void Panel(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                int i = vertices.Count;
                vertices.AddRange(new[] { a, b, c, d });
                triangles.AddRange(new[] { i, i+1, i+2, i, i+2, i+3,
                    i+2, i+1, i, i+3, i+2, i });
            }
            const float width = .747f, top = 2.305f, rear = -WallStandOff + .002f, front = .014f;
            Panel(new(-width, .005f, rear), new(width, .005f, rear),
                new(width, top, rear), new(-width, top, rear));
            foreach (float side in new[] { -width, width })
                Panel(new(side, .005f, rear), new(side, .005f, front),
                    new(side, top, front), new(side, top, rear));
            Panel(new(-width, top, rear), new(width, top, rear),
                new(width, top, front), new(-width, top, front));
            backingMesh.SetVertices(vertices);
            backingMesh.SetTriangles(triangles, 0);
            backingMesh.RecalculateBounds();
            backingMesh.RecalculateNormals();
        }
        var panel = new GameObject("Elevator recess");
        panel.transform.SetParent(parent, false);
        panel.AddComponent<MeshFilter>().sharedMesh = backingMesh;
        panel.AddComponent<MeshRenderer>().sharedMaterial = backingMaterial;
    }

    private static string lateOpen;
    private static float lateOpenUntil;

    private static string Clean(string input, string fallback, int limit)
    {
        var clean = new string((input ?? "").Where(c => !char.IsControl(c) && c != '<' && c != '>').Take(limit).ToArray()).Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    private static string RoomName(int slot) =>
        Clean(SaveManager.Instance.GetPreviewData(slot)?.SlotName, "Room " + slot, 55);

    internal static bool TryCataloguePose(FirstPersonController player, out ElevatorStop stop,
        out Vector3 position, out Quaternion rotation)
    {
        stop = null;
        position = default;
        rotation = Quaternion.identity;
        if (!HasAsset() || roomSlot < 0 || menu != null || arrival != null || player == null ||
            !RoomDataManager.HasInstance() || !SaveManager.HasInstance() ||
            (residentDecks==null && SaveManager.Instance.CurrentSlot != roomSlot)) return false;
        var deck=Deck(roomSlot);
        var room=deck?.Grid??RoomDataManager.Instance;
        var camera = player.playerCamera;
        if (room.IsSpawningRoom || camera == null ||
            !Physics.Raycast(camera.transform.position, camera.transform.forward, out var hit, 4f, ~0, QueryTriggerInteraction.Ignore)
            || Mathf.Abs(hit.normal.y) > .2f) return false;
        Facing facing = GridUtility.Opposite(GridUtility.NormalToFacing(hit.normal));
        Vector3 point=deck==null ? hit.point : deck.Root.InverseTransformPoint(hit.point);
        Vector3 surface = point + hit.normal * .23f;
        var tile = new Vector2Int(Mathf.RoundToInt(surface.x), Mathf.RoundToInt(surface.z));
        Vector3 origin = new Vector3(tile.x, 0, tile.y);
        stop = new ElevatorStop { Slot = roomSlot, X = tile.x, Z = tile.y, Facing = (int)facing };
        stop.Along = Vector3.Dot(point - origin, Lateral(stop));
        stop.Depth = Vector3.Dot(point - origin - GridUtility.GetEdgeOffset(facing), Inward(stop));
        position = Anchor(stop) + Inward(stop) * WallStandOff;
        if(deck!=null)position=deck.Root.TransformPoint(position);
        rotation = Quaternion.LookRotation(Inward(stop));
        return !EditingStore.ReadOnly && Wall(room, stop, out var edge) && hit.transform.IsChildOf(edge.transform)
            && Math.Abs(stop.Along) <= .5f && stop.Depth >= -.15f && stop.Depth <= .22f
            && ClearWallSpan(room, stop,deck?.Root) && TrySpawn(room, stop, player, out _,deck?.Root);
    }

    internal static void PlaceCatalogueElevator(ElevatorStop stop, PlayerToolController controller)
    {
        if (stop.Slot != roomSlot || !HasAsset() || EditingStore.ReadOnly || menu != null || arrival != null) return;
        stop.RoomStamp = RoomStamp(stop.Slot);
        if (stop.RoomStamp == 0) { LinkMenu.ShowMessage("Save this room before adding an elevator."); return; }
        if (Data.Overlaps(stop)) { LinkMenu.ShowMessage("There is already an elevator here."); return; }
        controller.SetCurrentItem(null);
        SelectRoute(stop);
    }

    private static bool ClearWallSpan(RoomDataManager room, ElevatorStop stop,Transform residentRoot=null)
    {
        var anchor = Anchor(stop);
        var normal = Inward(stop);
        var side = Lateral(stop);
        foreach (float x in new[] { -.82f, 0, .82f })
        foreach (float y in new[] { .25f, 1.2f, 2.24f })
        {
            var sample = anchor + side * x + Vector3.up * y;
            if(residentRoot!=null)sample=residentRoot.TransformPoint(sample);
            if (!Physics.Raycast(sample + normal * .46f, -normal, out var hit, .56f, ~0, QueryTriggerInteraction.Ignore)
                || Vector3.Dot(hit.normal, normal) < .85f) return false;
            var tilePoint = hit.point + normal * .23f;
            if(residentRoot!=null)tilePoint=residentRoot.InverseTransformPoint(tilePoint);
            var xTile = new ElevatorStop { X = Mathf.RoundToInt(tilePoint.x), Z = Mathf.RoundToInt(tilePoint.z), Facing = stop.Facing };
            if (!Wall(room, xTile, out var wall) || !hit.transform.IsChildOf(wall.transform)) return false;
        }
        return true;
    }

    private static void SelectRoute(ElevatorStop stop)
    {
        var picker = NewMenu("Set Up Elevator", "Start a new route or join an elevator already placed in another room.");
        picker.AddButton("Create elevator route", () => { CloseMenu(); Configure(stop, null); });
        foreach (var route in Data.Routes.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            stop.Route = route.Id;
            if (!Data.CanAdd(stop, RoomStamp)) continue;
            var chosen = route;
            int count = Data.Stops.Count(s => s.Route == route.Id && s.RoomStamp == RoomStamp(s.Slot));
            if (count == 0) continue;
            picker.AddButton(chosen.Name, () => { CloseMenu(); Configure(stop, chosen); }, count + " linked stop(s)");
        }
        picker.Show();
    }

    private static void Configure(ElevatorStop stop, ElevatorRoute route)
    {
        int next = route == null ? 1 : Math.Min(999, 1 + Data.Stops.Where(s => s.Route == route.Id).Select(s => s.Order).DefaultIfEmpty(0).Max());
        string floor = next.ToString();
        string name = "Elevator from " + RoomName(stop.Slot);
        string label = "";
        var form = NewMenu("Set Up Elevator", route?.Name ?? "New elevator route");
        if (route == null) form.AddTextInput("Route name", () => name, v => name = v);
        form.AddTextInput("Floor number / sort order", () => floor, v => floor = v)
            .AddTextInput("Floor label (optional)", () => label, v => label = v, "Use the room name")
            .AddButton("Save elevator stop", () =>
            {
                if (!ParseOrder(floor, out int order)) return;
                var newRoute = route ?? new ElevatorRoute { Name = Clean(name, "Elevator", 48) };
                stop.Route = newRoute.Id;
                stop.Label = Clean(label, "@room", 40);
                stop.Order = order;
                if (Save(d =>
                {
                    if (route == null) d.Routes.Add(newRoute);
                    if (stop.Slot != roomSlot || !RoomDataManager.HasInstance() || !Wall(RoomDataManager.Instance, stop, out _))
                        throw new InvalidOperationException("That wall is no longer available.");
                    if (!d.CanAdd(stop, RoomStamp)) throw new InvalidOperationException("A landing already exists here or in this room on this route.");
                    d.Stops.Add(stop);
                }))
                {
                    CloseMenu();
                    ClearVisuals();
                    Refresh();
                    LinkMenu.ShowMessage("Elevator placed. Add an elevator on this route in another room.");
#if MULTIROOM_V2
                    if(route!=null)ResidentBuilding.CheckElevatorRoute(Data.Stops
                        .Where(s=>s.Route==route.Id && s.RoomStamp==RoomStamp(s.Slot)).Select(s=>s.Slot));
#endif
                }
            });
        form.Show();
    }

    private static bool ParseOrder(string value, out int order)
    {
        if (int.TryParse(value, out order) && order is >= -99 and <= 999) return true;
        LinkMenu.ShowMessage("Enter a floor number from -99 to 999.");
        return false;
    }

    private static bool Ready(ElevatorLandingControl control) => control != null &&
        menu == null && arrival == null && control.Stop.Slot == roomSlot &&
        SceneManager.GetActiveScene().name == "Main" && control.Stop.RoomStamp == RoomStamp(roomSlot);

    internal static void Open(ElevatorLandingControl control)
    {
        if (!Ready(control)) return;
        var current = Data.Stops.FirstOrDefault(s => s.Id == control.Stop.Id);
        if (current == null) return;
        var route = Data.Routes.First(r => r.Id == current.Route);
        var picker = NewMenu(route.Name, "Choose a floor");
        picker.AddLabel("You're on " + Display(current));
        var choices = Data.Destinations(current, RoomStamp).ToArray();
        if (choices.Length == 0) picker.AddLabel("No other stops yet. Place an elevator in another room and join this route.");
        foreach (var stop in choices)
        {
            string id = stop.Id;
            picker.AddButton(Display(stop), () => Depart(control, id));
        }
        picker.Closed = () => { if (menu == picker) menu = null; if (control != null) control.Target = 0; };
        control.Target = 1;
        StartAudioLoad();
        picker.Show();
    }

    private static string Display(ElevatorStop stop) => stop.Order + "  ·  " +
        (stop.Label == "@room" ? RoomName(stop.Slot) : stop.Label);

    internal static void Edit(ElevatorLandingControl control)
    {
        if (!Ready(control)) return;
        var stop = Data.Stops.FirstOrDefault(s => s.Id == control.Stop.Id);
        if (stop == null) return;
        var route = Data.Routes.First(r => r.Id == stop.Route);
        string name = route.Name, floor = stop.Order.ToString(), label = stop.Label == "@room" ? "" : stop.Label;
        var form = NewMenu("Edit Elevator", Display(stop));
        form.AddTextInput("Route name (all stops)", () => name, v => name = v)
            .AddTextInput("Floor number / sort order", () => floor, v => floor = v)
            .AddTextInput("Floor label (optional)", () => label, v => label = v, "Use the room name")
            .AddButton("Save changes", () =>
            {
                if (!ParseOrder(floor, out int order)) return;
                if (Save(d =>
                {
                    d.Routes.First(r => r.Id == route.Id).Name = Clean(name, "Elevator", 48);
                    var edited = d.Stops.First(s => s.Id == stop.Id);
                    edited.Order = order;
                    edited.Label = Clean(label, "@room", 40);
                })) CloseMenu();
            })
            .AddButton("Remove elevator…", () =>
            {
                CloseMenu();
                var confirm = NewMenu("Remove Elevator?", "Only this elevator is removed. Your room and other stops are kept.");
                confirm.AddButton("Remove this elevator", () =>
                {
                    if (Save(d =>
                    {
                        d.Stops.RemoveAll(s => s.Id == stop.Id);
                        if (!d.Stops.Any(s => s.Route == route.Id)) d.Routes.RemoveAll(r => r.Id == route.Id);
                    }))
                    {
                        CloseMenu();
                        if (Active.Remove(stop.Id, out var go) && go != null) UnityEngine.Object.Destroy(go.gameObject);
                    }
                });
                confirm.Show();
            });
        form.Show();
    }

    private static bool Save(Action<ElevatorData> edit)
    {
        try { EditingStore.Change(edit); return true; }
        catch (InvalidOperationException ex) { LinkMenu.ShowMessage(ex.Message); }
        catch (Exception ex)
        {
            MelonLogger.Error("[MultiRoom] Elevator route save failed: " + ex.Message);
            LinkMenu.ShowMessage("Elevator changes could not be saved.");
        }
        return false;
    }

    private static ModMenu NewMenu(string title, string subtitle)
    {
        var newMenu = ModsUi.CreateMenu(Owner, title, subtitle);
        newMenu.Eyebrow = "MULTIROOM ELEVATOR";
        newMenu.Closed = () => { if (menu == newMenu) menu = null; };
        menu = newMenu;
        return newMenu;
    }

    private static void CloseMenu()
    {
        var previous = menu;
        menu = null;
        previous?.Close();
    }

    private static bool ValidDestination(ElevatorStop from, string id, out ElevatorStop target)
    {
        target = Data.Destinations(from, RoomStamp).FirstOrDefault(s => s.Id == id);
        return target != null && from.Slot == roomSlot && from.RoomStamp == RoomStamp(roomSlot)
            && Data.Stops.Any(s => s.Id == from.Id);
    }

    private static void Depart(ElevatorLandingControl source, string id)
    {
        if (arrival != null || source == null) return;
        if (!ValidDestination(source.Stop, id, out var stop))
        {
            CloseMenu();
            LinkMenu.ShowMessage("That stop is no longer available.");
            return;
        }
        CloseMenu();
        source.Target = 0;
        departing = source;
        arrival = stop;
        departureScene = sceneHandle;
        departTime = Time.realtimeSinceStartup + .18f + .75f * source.Door;
        timeout = departTime + 180f;
        PlayAudio();
    }

    private static async void StartAudioLoad()
    {
        if (audioLoading || cue != null) return;
        audioLoading = true;
        try
        {
            string path = Path.Combine(Folder, "Elevator.wav");
            if (File.Exists(path) && new FileInfo(path).Length <= 8 * 1024 * 1024)
            {
                using var request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.WAV);
                var op = request.SendWebRequest();
                while (!op.isDone) await Awaitable.NextFrameAsync();
                if (request.result == UnityWebRequest.Result.Success)
                {
                    cue = DownloadHandlerAudioClip.GetContent(request);
                    if (cue != null) return;
                }
                MelonLogger.Warning("[MultiRoom] Elevator.wav could not be read, using the built-in sound.");
            }
            cue = ElevatorCue.Load();
        }
        catch (Exception ex) { MelonLogger.Error("[MultiRoom] Elevator audio: " + ex.Message); }
    }

    private static async void PlayAudio()
    {
        if (cue == null) StartAudioLoad();
        var expected = arrival;
        // Do not delay travel for audio decoding or replay a stale ride.
        float until = Time.realtimeSinceStartup + .2f;
        while (cue == null && Time.realtimeSinceStartup < until) await Awaitable.NextFrameAsync();
        if (cue == null || expected == null || arrival != expected || !SaveManager.HasInstance()) return;
        var settings = SaveManager.Instance.Settings;
        float volume = Mathf.Clamp01(settings?.GetValue("MasterVol", 1f) ?? 1f) *
                       Mathf.Clamp01(settings?.GetValue("SfxVol", 1f) ?? 1f);
        if (volume <= .001f) return;
        if (cueHost != null) UnityEngine.Object.Destroy(cueHost);
        cueHost = new GameObject("MultiRoom Elevator Foley");
        UnityEngine.Object.DontDestroyOnLoad(cueHost);
        var source = cueHost.AddComponent<AudioSource>();
        source.spatialBlend = 0f;
        source.PlayOneShot(cue, volume);
        var host = cueHost;
        float end = Time.realtimeSinceStartup + Mathf.Min(cue.length + .1f, 12f);
        while (host != null && Time.realtimeSinceStartup < end) await Awaitable.NextFrameAsync();
        if (host != null) UnityEngine.Object.Destroy(host);
    }
}
