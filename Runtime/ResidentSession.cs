#if MULTIROOM_V2
using System.IO;
using HarmonyLib;
using MelonLoader;
using Newtonsoft.Json;
using SteamShelf.Items;
using SteamShelf.Rooms;
using SteamShelf.Save;
using SteamShelf.Materials;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;
using static BoxroomMultiRoom.NativeBuildingGeometry;

namespace BoxroomMultiRoom;

// One native manager and independent native save context per real slot.
internal sealed class ResidentSession : IDisposable
{
    private sealed class Room
    {
        internal int Slot;
        internal long Stamp;
        internal RoomOffset Offset;
        internal RoomStateSave Save;
        internal SlotPreviewData Preview;
        internal RoomDataManager Manager;
        internal Transform Shell;
        internal ResidentFurniture Furniture;
    }

    private sealed class Seam
    {
        internal Room From,To;
        internal Vector3 Center,Axis;
        internal Transform Stair;
        internal ResidentStairConnection Flight;
        internal DoorLink Door;
        internal Interactable_door DoorA,DoorB;
        internal readonly LandingCrossing Forward=new(),Back=new();
    }

    private static readonly System.Reflection.FieldInfo SlotField=AccessTools.Field(typeof(SaveManager),"<CurrentSlot>k__BackingField"),
        StateField=AccessTools.Field(typeof(SaveManager),"<RoomState>k__BackingField"),
        PreviewField=AccessTools.Field(typeof(SaveManager),"<PreviewData>k__BackingField"),
        ListField=AccessTools.Field(typeof(SaveManager),"m_AllSaveFiles"),
        YawField=AccessTools.Field(typeof(FirstPersonController),"yaw");

    private readonly SaveManager saver=SaveManager.Instance;
    private readonly RoomDataManager originalManager=RoomDataManager.Instance;
    private readonly RoomStateSave originalSave;
    private readonly SlotPreviewData originalPreview;
    private readonly int originalSlot,originalSetting,scene;
    private readonly List<ISaveData> registered;
    private readonly int stateIndex,previewIndex;
    private readonly BuildingIndex index;
    private readonly RoomGraphPlan plan;
    private readonly ResidentRoomOwnership ownership;
    private readonly Dictionary<int,Room> rooms=new();
    private readonly List<Seam> seams=new();
    private readonly HashSet<Collider> stairWeatherClearance=new();
    private readonly List<GameObject> suspended=new();
    private GameObject root;
    private ResidentSeamFinishes seamFinishes;
    private float pitch=Pitch;
    private bool geometryDirty;
    private readonly Dictionary<string,string> failedFlights=new();
    private readonly List<Mesh> flightMeshes=new();
    private readonly Dictionary<GameObject,(Transform Roof,Collider[] Weather)> tileSurfaces=new();
    private readonly Dictionary<Renderer,bool> maskedExtensions=new();
    internal bool HasFlight(string token)=>seams.Any(s=>s.Flight?.Key==token);
    private FirstPersonController player;
    private Vector3 originalPosition,safePosition;
    private Quaternion originalRotation;
    private object originalYaw;
    private Room active;
    private ResidentNativeTools tools;
    private ResidentStructureTools structure;
    private bool disposed,failed, syncingDoors;
    internal bool Bound=>active!=null && Alive;
    private bool Alive=>!disposed && SceneManager.GetActiveScene().handle==scene && SaveManager.Instance==saver;
    internal Vector3 ToLocal(Vector3 point)=>Bound ? active.Shell.InverseTransformPoint(point) : point;
    internal bool HasRoom(int slot)=>Bound && rooms.ContainsKey(slot);
    internal bool CanSaveNative=>Bound && !failed && tools?.IsHolding()!=true &&
        saver.CurrentSlot==active.Slot && active.Stamp==ResidentStairConnection.RoomStamp(active.Slot) &&
        registered[stateIndex]==active.Save && registered[previewIndex]==active.Preview;

    internal ResidentSession(BuildingIndex index, RoomGraphPlan plan, int slot)
    {
        this.index=index; this.plan=plan; originalSlot=slot;
        originalSave=saver.RoomState; originalPreview=saver.PreviewData; originalSetting=saver.Settings.LastUsedSaveSlot;
        scene=SceneManager.GetActiveScene().handle;
        registered=ListField?.GetValue(saver) as List<ISaveData>;
        stateIndex=registered?.IndexOf(originalSave)??-1;
        previewIndex=registered?.IndexOf(originalPreview)??-1;
        if(stateIndex<0 || previewIndex<0 || SlotField==null || StateField==null || PreviewField==null || originalManager==null)
            throw new InvalidOperationException("Native room save bindings changed.");
        ownership=new(slot,ResidentStairConnection.RoomStamp(slot));
    }

    internal async Task Build(string requiredFlight=null)
    {
        root=new GameObject("MultiRoom connected building"){hideFlags=HideFlags.DontSave};
        root.SetActive(false);
        int minX=plan.Rooms.Values.Min(o=>o.X), minLevel=plan.Rooms.Values.Min(o=>o.Level);
        pitch=MeasurePitch(originalManager.Floor);
        var buildingPosition=new Vector3(originalManager.Size+32-minX,-minLevel*pitch,0);
        foreach(var (slot,offset) in plan.Rooms)
        {
            if(!Alive)throw new OperationCanceledException();
            var room=new Room{Slot=slot,Stamp=ResidentStairConnection.RoomStamp(slot),Offset=offset,
                Save=index.Get(slot),Preview=ReadPreview(slot)};
            rooms.Add(slot,room);
            await NativeRoomFactory.BuildShell(room.Save,()=>Alive,manager=>room.Manager=manager);
            room.Shell=TransferNativeShell(room.Manager,root.transform,new Vector3(offset.X,offset.Level*pitch,offset.Z)).transform;
        }

        // Native children were reparented with worldPositionStays=true. Move
        // the building only afterwards, so that the native collider positions
        // and the room-local to world mapping share the same origin.
        root.transform.position=buildingPosition;
        foreach(var room in rooms.Values)
            foreach(var (x,z,tile) in Tiles(room))
            {
                if(tile.FloorObject==null)throw new InvalidOperationException($"Missing native floor in room {room.Slot}.");
                var local=room.Shell.InverseTransformPoint(tile.FloorObject.transform.position);
                if(Mathf.Abs(x-local.x)>.08f || Mathf.Abs(z-local.z)>.08f)
                    throw new InvalidOperationException($"Room {room.Slot} floor is not aligned with its native tiles.");
            }

        player=Object.FindAnyObjectByType<FirstPersonController>();
        if(player==null || !player.TryGetComponent<CharacterController>(out var capsule))
            throw new InvalidOperationException("Could not find the BOXROOM player.");
        var originalObjects=originalManager.transform.Cast<Transform>().Select(t=>t.gameObject)
            .Concat(Object.FindObjectsByType<SteamShelf.Placeables.PlacementTag>(FindObjectsSortMode.None)
                .Where(t=>t!=null && !t.IsPreview && t.PlaceableData!=null).Select(t=>t.gameObject))
            .Where(go=>go!=null && go.activeSelf && !go.transform.IsChildOf(root.transform)).Distinct().ToArray();

        root.SetActive(true);
        foreach(var room in rooms.Values)
        {
            if(!Alive)throw new OperationCanceledException();
            room.Furniture=new ResidentFurniture(room.Save,room.Shell,room.Slot,room.Stamp);
            await room.Furniture.Load(room.Manager);
            if(!Alive)throw new OperationCanceledException();
        }
        seamFinishes=new ResidentSeamFinishes(root.transform);
        RefreshSeamFinishes();
        RefreshRoofs();
        Physics.SyncTransforms();
        foreach(var edge in plan.Physical)
        {
            var a=rooms[edge.From]; var b=rooms[edge.To];
            if(edge.Data is ResidentStairConnection stair)
                await AddStair(a,b,stair,capsule);
            else if(edge.Data is DoorLink link)
                AddDoor(a,b,link);
        }
        if(requiredFlight!=null && !HasFlight(requiredFlight))
            throw new InvalidOperationException(failedFlights.TryGetValue(requiredFlight,out var reason)
                ? reason : "The two landings did not pass the walk-through clearance check.");
        if(seams.Count==0 && !ElevatorRuntime.ResidentRouteLinks().Any(e=>rooms.ContainsKey(e.From) && rooms.ContainsKey(e.To)))
            throw new InvalidOperationException("No safe connection was built. Kept the original room.");
        var start=rooms[originalSlot];
        if(!Alive || saver.CurrentSlot!=originalSlot || RoomDataManager.Instance!=originalManager ||
           rooms.Values.Any(r=>r.Stamp!=ResidentStairConnection.RoomStamp(r.Slot) || !index.StillCurrent(r.Slot)))
            throw new InvalidOperationException("A room changed while the building was loading.");

        originalPosition=player.transform.position; originalRotation=player.transform.rotation; originalYaw=YawField?.GetValue(player);
        var pos=start.Shell.TransformPoint(originalPosition);
        if(!Supported(start,pos))
        {
            var local=start.Manager.FindValidPlayerResetPosition();
            pos=start.Shell.TransformPoint(local);
            if(!Supported(start,pos))
            {
                var candidates=Tiles(start).Where(t=>t.Block.FloorObject!=null && t.Block.FloorObject.activeInHierarchy);
                pos=candidates.Select(t=>start.Shell.TransformPoint(new Vector3(t.X,1.1f,t.Z)))
                    .FirstOrDefault(p=>Supported(start,p));
                if(pos==Vector3.zero)throw new InvalidOperationException("No walkable arrival floor.");
            }
        }
        RefreshSeamFinishes();
        structure=new ResidentStructureTools(rooms.Values.Select(r=>(r.Manager,r.Shell)),()=>geometryDirty=true);
        foreach(var seam in seams)
        {
            if(seam.Stair!=null)
            {
                var a=seam.From.Shell.InverseTransformPoint(seam.Center);
                var b=seam.To.Shell.InverseTransformPoint(seam.Center);
                var axis=new Vector2Int(Mathf.RoundToInt(seam.Axis.x),Mathf.RoundToInt(seam.Axis.z));
                structure.Protect(seam.From.Manager,new(Mathf.RoundToInt(a.x),Mathf.RoundToInt(a.z)),-2*axis);
                structure.Protect(seam.To.Manager,new(Mathf.RoundToInt(b.x),Mathf.RoundToInt(b.z)),2*axis);
            }
            else if(seam.Door!=null)
            {
                structure.Protect(seam.From.Manager,new(seam.Door.Source.X,seam.Door.Source.Y),Vector2Int.zero);
                structure.Protect(seam.To.Manager,new(seam.Door.Target.X,seam.Door.Target.Y),Vector2Int.zero);
            }
        }
        tools=new ResidentNativeTools(()=>active?.Furniture,()=>active?.Manager);
        if(!Bind(start))throw new InvalidOperationException("Could not bind the active BOXROOM room.");
        tools.ToolsReady=true;
        foreach(var go in originalObjects)
        {
            if(go==null)continue;
            suspended.Add(go);
            go.SetActive(false);
        }
        foreach(var r in rooms.Values.Where(r=>r!=start))
        {
            ownership.BeginConstruction(r.Slot,r.Stamp);
            ownership.EndConstruction(r.Slot,r.Stamp,true);
        }
        player.Teleport(pos);
        Physics.SyncTransforms();
        if(!Supported(start,player.transform.position))
            throw new InvalidOperationException("The player has no native floor after spawning.");
        safePosition=pos;
        ElevatorRuntime.AttachResidentDecks(rooms.Values.Select(r=>new ElevatorRuntime.ResidentDeck
            {Slot=r.Slot,Grid=r.Manager,Root=r.Shell}).ToArray(),()=>active?.Slot??-1,
            slot=>Activate(slot,ResidentTravel.Elevator));
        MelonLogger.Msg($"[MultiRoom] {rooms.Count} real rooms resident, {seams.Count} walk-through connections, active slot {active.Slot}.");
    }

    private static SlotPreviewData ReadPreview(int slot)
    {
        var file=new FileInfo(Path.Combine(Path.GetDirectoryName(ResidentStairConnection.SavePath(slot)),"Preview.json"));
        if(!file.Exists)return new SlotPreviewData{SlotName=""};

        return JsonConvert.DeserializeObject<SlotPreviewData>(File.ReadAllText(file.FullName),
            new JsonSerializerSettings{TypeNameHandling=TypeNameHandling.None,MaxDepth=8})
            ?? throw new IOException("Invalid room preview.");
    }

    private static IEnumerable<(int X,int Z,RoomBlock Block)> Tiles(Room r)
    {
        var g=r.Manager.Grid;
        for(int x=0;x<g.GetLength(0);x++)for(int z=0;z<g.GetLength(1);z++)
            if(g[x,z] is {RoomID:>0} block)yield return (x,z,block);
    }

    private void RefreshSeamFinishes()
    {
        try
        {
            RestoreExtensionMasks();
            var extended=new HashSet<RoomOffset>();
            foreach(var seam in seams)
            {
                var link=seam.Flight;
                if(link==null)continue;
                RoomBlock At(Room room,Vector2Int cell)=>room.Manager.TryGetBlock(cell,out var tile) &&
                    tile?.RoomID>0 ? tile : null;
                var baseTiles=new HashSet<Vector2Int>();
                for(int x=-1;x<=1;x++)for(int z=-1;z<=1;z++)baseTiles.Add(new(x,z));
                var extension=ExtendOpening(baseTiles,d=>{
                    var lower=At(seam.From,link.Lower+d);
                    var upper=At(seam.To,link.Upper+d);
                    return lower!=null && upper!=null && (lower.CeilingMaterialID==OpeningPaint ||
                        upper.FloorMaterialID==OpeningPaint);
                });
                foreach(var d in extension)
                {
                    var a=At(seam.From,link.Lower+d)?.FloorObject;
                    var b=At(seam.To,link.Upper+d)?.FloorObject;
                    if(a==null || b==null)continue;
                    var roof=Surfaces(a).Roof;
                    if(roof==null)continue;
                    foreach(var panel in roof.GetComponentsInChildren<Renderer>(true))Mask(panel);
                    if(b.TryGetComponent<MeshRenderer>(out var slab))Mask(slab);
                    var u=link.Upper+d;
                    extended.Add(seam.To.Offset+new RoomOffset(u.x,u.y));
                }
            }
            seamFinishes?.Rebuild(rooms.Values.SelectMany(room=>Tiles(room).Select(t=>
                (room.Offset+new RoomOffset(t.X,t.Z),t.Block,room.Manager,new Vector2Int(t.X,t.Z)))),extended);
        }
        catch(Exception ex)
        {
            // Cosmetic failures must not strand the player or close a link.
            seamFinishes?.Dispose(); RestoreExtensionMasks();
            MelonLogger.Warning("[MultiRoom] Could not finish the floor seam: "+ex.Message);
        }
    }

    private void Mask(Renderer renderer)
    {
        if(renderer==null || maskedExtensions.ContainsKey(renderer))return;
        maskedExtensions[renderer]=renderer.forceRenderingOff;
        renderer.forceRenderingOff=true;
    }

    private void RestoreExtensionMasks()
    {
        foreach(var (renderer,wasOff) in maskedExtensions)
            if(renderer!=null)renderer.forceRenderingOff=wasOff;
        maskedExtensions.Clear();
    }

    private (Transform Roof,Collider[] Weather) Surfaces(GameObject floor)
    {
        if(tileSurfaces.TryGetValue(floor,out var surfaces))return surfaces;
        surfaces=(floor.transform.Find("Ceiling"),
            WeatherNodes(floor).SelectMany(x=>x.GetComponentsInChildren<Collider>(true)).Distinct().ToArray());
        tileSurfaces[floor]=surfaces;
        return surfaces;
    }

    private void RefreshRoofs()
    {
        var occupied=rooms.Values.SelectMany(room=>Tiles(room)
            .Select(t=>room.Offset+new RoomOffset(t.X,t.Z))).ToHashSet();
        foreach(var room in rooms.Values)
            foreach(var (x,z,tile) in Tiles(room))
                if(tile.FloorObject!=null)
                {
                    bool above=occupied.Contains(room.Offset+new RoomOffset(x,z,1));
                    foreach(var collider in Surfaces(tile.FloorObject).Weather)
                        if(collider!=null && !collider.isTrigger)
                            collider.enabled=!above && !stairWeatherClearance.Contains(collider);
                }
    }

    private async Task AddStair(Room a,Room b,ResidentStairConnection link,CharacterController cc)
    {
        var local=new Vector3(link.Lower.x,0,link.Lower.y);
        var center=a.Shell.TransformPoint(local);
        var axis=new Vector3(link.RisingDirection.x,0,link.RisingDirection.y);
        var undo=new List<Action>();
        Transform model=null;
        try
        {
            var tread=link.StairFinish==null ? null : await MaterialsManager.Instance.GetMaterialByID(link.StairFinish);
            var rail=link.RailFinish==null ? null : await MaterialsManager.Instance.GetMaterialByID(link.RailFinish);
            if(!Alive)throw new OperationCanceledException();
            CutSecondary(a.Manager,link.Lower,false,undo);
            CutSecondary(b.Manager,link.Upper,true,undo);
            Physics.SyncTransforms();
            float low=FloorAt(a,center-axis*2.45f);
            float high=FloorAt(b,center+axis*2.45f+Vector3.up*pitch);
            model=MakeStairs(root.transform,low-center.y,high-center.y,tread,rail,root.transform.InverseTransformPoint(center),axis,ownedMeshes:flightMeshes);
            Physics.SyncTransforms();
            float radius=cc.radius, height=cc.height;
            float r=Mathf.Max(.05f,radius-cc.skinWidth*.5f);
            float lane=Mathf.Max(0,.58f-radius-.035f);
            var sideways=new Vector3(-axis.z,0,axis.x);
            var lanes=lane>.01f ? new[]{0f,-lane,lane} : new[]{0f};
            Vector3 PathPoint(int i,float lateral)
            {
                float along=Mathf.Lerp(-2.45f,2.45f,i/40f);
                var point=center+axis*along+sideways*lateral;
                point.y=Mathf.Lerp(low,high,Mathf.InverseLerp(RampStart,RampEnd,along));
                return point;
            }
            Collider[] PathContacts(Vector3 p)=>Physics.OverlapCapsule(
                p+Vector3.up*(r+.04f),p+Vector3.up*(height-r),r,
                Physics.DefaultRaycastLayers,QueryTriggerInteraction.Ignore);

            // An exposed roof's weather barrier can extend into the flight
            // beyond the opening. Clear only colliders crossing the path.
            var weather=new HashSet<Collider>();
            for(int i=0;i<=40;i++)
                foreach(float lateral in lanes)
                foreach(var blocker in PathContacts(PathPoint(i,lateral)))
                {
                    var tr=blocker.transform;
                    var shell=tr.IsChildOf(a.Shell) ? a.Shell : tr.IsChildOf(b.Shell) ? b.Shell : null;
                    if(shell!=null && IsWeatherBlocker(tr,shell))weather.Add(blocker);
                }
            foreach(var blocker in weather)
            {
                undo.Add(()=>{ if(blocker!=null)blocker.enabled=true; });
                blocker.enabled=false;
            }
            if(weather.Count!=0)Physics.SyncTransforms();
            string LaneFailure(float lateral)
            {
                for(int i=0;i<=40;i++)
                {
                    var p=PathPoint(i,lateral);
                    if(!Physics.Raycast(p+Vector3.up*.12f,Vector3.down,out var hit,.26f,Physics.DefaultRaycastLayers,QueryTriggerInteraction.Ignore) ||
                        !hit.transform.IsChildOf(model) && !hit.transform.IsChildOf(a.Shell) && !hit.transform.IsChildOf(b.Shell))
                        return "No walking surface through the stairs.";
                    foreach(var blocker in PathContacts(p))
                        if(blocker!=cc && !blocker.transform.IsChildOf(model) && blocker.bounds.max.y>p.y+.045f &&
                            (blocker.transform.IsChildOf(a.Shell) || blocker.transform.IsChildOf(b.Shell)))
                            return "The stair path is blocked by "+blocker.name+".";
                }
                return null;
            }
            // A player-width capsule must clear the whole center route.
            // The optional side lanes test extra width, not whether the
            // flight exists. An edge railing or half wall stays solid.
            var centerFailure=LaneFailure(0f);
            if(centerFailure!=null)throw new InvalidOperationException(centerFailure);
            var sideFailure=lanes.Skip(1).Select(LaneFailure).FirstOrDefault(f=>f!=null);
            if(sideFailure!=null)
                MelonLogger.Msg($"[MultiRoom] Stairs {a.Slot} to {b.Slot}: center clear; reduced side clearance. {sideFailure}");
            stairWeatherClearance.UnionWith(weather);
            seams.Add(new Seam{From=a,To=b,Center=center,Axis=axis,Stair=model,Flight=link});
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex)
        {
            if(model!=null){model.gameObject.SetActive(false);Object.Destroy(model.gameObject);}
            for(int i=undo.Count-1;i>=0;i--)undo[i]();
            Physics.SyncTransforms();
            var reason=ex.GetBaseException().Message;
            failedFlights[link.Key]=reason;
            MelonLogger.Warning($"[MultiRoom] Stairs {a.Slot} to {b.Slot}: {reason}");
        }
    }

    private static float FloorAt(Room r,Vector3 point)
    {
        var local=r.Shell.InverseTransformPoint(point);
        var cell=new Vector2Int(Mathf.RoundToInt(local.x),Mathf.RoundToInt(local.z));
        if(r.Manager.TryGetBlock(cell,out var floor) && floor.FloorObject!=null)
            foreach(var hit in Physics.RaycastAll(point+Vector3.up*.40f,Vector3.down,.8f,
                Physics.DefaultRaycastLayers,QueryTriggerInteraction.Ignore).OrderBy(h=>h.distance))
                if(hit.transform.IsChildOf(floor.FloorObject.transform) && hit.normal.y>.7f)return hit.point.y;
        throw new InvalidOperationException($"Room {r.Slot} has no stair landing floor at {cell}.");
    }

    private static Interactable_door DoorAt(Room r,DoorEndpoint end)=>
        r.Manager.TryGetBlock(new Vector2Int(end.X,end.Y),out var tile) ?
        tile.EdgeObjects[(int)end.Facing]?.GetComponentInChildren<Interactable_door>(true) : null;

    private void AddDoor(Room a,Room b,DoorLink link)
    {
        var doorA=DoorAt(a,link.Source); var doorB=DoorAt(b,link.Target);
        if(doorA==null || doorB==null)return;
        var d=GridUtility.FacingToDirection(link.Source.Facing);
        Vector3 axis=new(d.x,0,d.y);
        var center=a.Shell.TransformPoint(new Vector3(link.Source.X,0,link.Source.Y)+axis*.5f);
        seams.Add(new Seam{From=a,To=b,Center=center,Axis=axis,Door=link,DoorA=doorA,DoorB=doorB});
    }

    internal bool TrySharedDoor(Interactable_door obj,out DoorEndpoint endpoint)
    {
        endpoint=null;
        if(!Bound)return false;
        foreach(var seam in seams)
            if(seam.Door!=null && (seam.DoorA==obj || seam.DoorB==obj))
            {
                endpoint=active==seam.From ? seam.Door.Source : active==seam.To ? seam.Door.Target : null;
                return endpoint!=null;
            }
        return false;
    }

    internal bool SharedDoorSurface(Transform tr)=>
        Bound && seams.Any(s=>s.Door!=null && (active==s.From || active==s.To) &&
            (s.DoorA!=null && tr.IsChildOf(s.DoorA.transform) || s.DoorB!=null && tr.IsChildOf(s.DoorB.transform)));

    internal bool OpenSharedDoor(Interactable_door obj,DoorEndpoint source,DoorEndpoint target)
    {
        if(!Bound || syncingDoors)return false;
        var seam=seams.FirstOrDefault(s=>s.Door!=null && (s.DoorA==obj || s.DoorB==obj) &&
            ((s.Door.Source.Key==source.Key && s.Door.Target.Key==target.Key) ||
                (s.Door.Source.Key==target.Key && s.Door.Target.Key==source.Key)));
        if(seam==null)return false;
        syncingDoors=true;
        try
        {
            if(seam.DoorA!=null)seam.DoorA.OnInteract();
            if(seam.DoorB!=null)seam.DoorB.OnInteract();
        }
        finally{syncingDoors=false;}
        return true;
    }
    internal bool SyncingDoors=>syncingDoors;

    private static bool Supported(Room room, Vector3 point,float distance=2f)=>
        Physics.Raycast(point+Vector3.up*.15f,Vector3.down,out var hit,distance,
            Physics.DefaultRaycastLayers,QueryTriggerInteraction.Ignore) && hit.transform.IsChildOf(room.Shell) && hit.normal.y>.7f;

    internal void Tick()
    {
        if(!Bound || player==null || !player.TryGetComponent<CharacterController>(out var cc))return;
        if(geometryDirty)
        {
            geometryDirty=false;
            RefreshRoofs();
            RefreshSeamFinishes();
            Physics.SyncTransforms();
        }
        seamFinishes?.RefreshPaint();
        Vector3 feet=cc.bounds.center-Vector3.up*cc.bounds.extents.y;
        if(cc.isGrounded && Supported(active,feet,.45f))
            safePosition=player.transform.position;
        else if(feet.y < rooms.Values.Min(r=>r.Shell.position.y)-1f)
        {
            if(!Supported(active,safePosition))
            {
                safePosition=Tiles(active).Where(t=>t.Block.FloorObject!=null && t.Block.FloorObject.activeInHierarchy)
                    .Select(t=>active.Shell.TransformPoint(new Vector3(t.X,1.1f,t.Z))).FirstOrDefault(p=>Supported(active,p));
            }
            if(safePosition!=Vector3.zero)player.Teleport(safePosition);
            return;
        }
        foreach(var seam in seams)
        {
            bool forward=active==seam.From;
            if(!forward && active!=seam.To)continue;
            var floor=forward ? seam.To : seam.From;
            var delta=feet-seam.Center;
            float along=Vector3.Dot(delta,seam.Axis)*(forward ? 1f : -1f);
            float lateral=Mathf.Abs(Vector3.Dot(delta,Vector3.Cross(Vector3.up,seam.Axis)));
            bool stairs=seam.Stair!=null;
            float boundary=stairs ? LandingBoundary : .08f;
            bool within=Mathf.Abs(along)<(stairs?3f:1.45f) && lateral<(stairs?.88f:.64f) &&
                Mathf.Abs(delta.y)<(stairs?pitch+.3f:1f);
            var gate=forward ? seam.Forward : seam.Back;
            if(!gate.Sample(along-boundary,within,along>boundary,Supported(floor,feet,.4f)))continue;
            if(!Activate(floor.Slot,stairs ? ResidentTravel.Stairs : ResidentTravel.PhysicalOpening))
            {
                var back=seam.Center+seam.Axis*((forward?-1f:1f)*(stairs?2.45f:.8f));
                back.y=active.Shell.position.y+1.1f;
                if(Supported(active,back))player.Teleport(back);
            }
            break;
        }
    }

    private bool Activate(int slot,ResidentTravel kind)=>
        Bound && rooms.TryGetValue(slot,out var to) &&
        ownership.Activate(active.Slot,active.Stamp,to.Slot,to.Stamp,kind,true,()=>Bind(to));

    private bool Bind(Room target)
    {
        if(!Alive || target.Stamp!=ResidentStairConnection.RoomStamp(target.Slot))return false;
        var previous=active;
        if(previous!=null && !PrepareNativeExit())return false;
        var oldState=saver.RoomState; var oldPreview=saver.PreviewData; int oldSlot=saver.CurrentSlot;
        if(registered[stateIndex]!=oldState || registered[previewIndex]!=oldPreview)return false;
        try
        {
            registered[stateIndex]=target.Save; registered[previewIndex]=target.Preview;
            StateField.SetValue(saver,target.Save); PreviewField.SetValue(saver,target.Preview); SlotField.SetValue(saver,target.Slot);
            RoomDataManager.Instance=target.Manager;
            active=target;
            tools.ReadToolbar(target.Save);
            saver.ApplyLoadedRoomTime();
            saver.Settings.LastUsedSaveSlot=target.Slot;
            return true;
        }
        catch
        {
            active=previous;
            registered[stateIndex]=oldState; registered[previewIndex]=oldPreview;
            StateField.SetValue(saver,oldState); PreviewField.SetValue(saver,oldPreview); SlotField.SetValue(saver,oldSlot);
            RoomDataManager.Instance=previous?.Manager??originalManager;
            tools.ReadToolbar(oldState);
            return false;
        }
    }

    internal bool GatherNative()
    {
        if(!CanSaveNative)throw new InvalidOperationException("Room ownership changed before saving.");
        var state=active.Save;
        state.PlacedObjects=active.Furniture.CaptureOwned();
        state.RoomLayout=active.Manager.Grid; state.Doors=active.Manager.Doors; state.Windows=active.Manager.Windows;
        tools.CaptureToolbar(state);
        if(player!=null && Supported(active,player.transform.position))
        {
            state.PlayerPosition=new Vec3Serializable(active.Shell.InverseTransformPoint(player.transform.position));
            state.PlayerRotation=new Vec3Serializable(player.transform.eulerAngles);
        }
        if(Object.FindAnyObjectByType<DayNightCycle>() is { } day)state.TimeOfDay=Mathf.Clamp(day.timeOfDay,0,24);
        if(SteamShelf.Environments.EnvironmentManager.HasInstance())
        {
            var env=SteamShelf.Environments.EnvironmentManager.Instance;
            state.WeatherPresetID=env.CurrentWeatherID; state.BackgroundPresetID=env.CurrentBackgroundID;
        }
        return true;
    }

    internal bool PrepareNativeExit()
    {
        if(!Bound)return true;
        Room r=active;
        try
        {
            tools.FinishOutgoing(r.Save);
            if(!CanSaveNative)return false;
            saver.SaveAllData();
            if(File.ReadAllText(ResidentStairConnection.SavePath(r.Slot))!=JsonConvert.SerializeObject(r.Save))
                throw new IOException("BOXROOM didn't write the active room.");
            return true;
        }
        catch(Exception ex)
        {
            failed=true;
            MelonLogger.Error("[MultiRoom] Room save did not complete: "+ex.GetBaseException().Message);
            LinkMenu.ShowMessage("Could not save this room. Travel stopped.");
            return false;
        }
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        if(active!=null && SaveManager.Instance==saver)
        {
            registered[stateIndex]=originalSave; registered[previewIndex]=originalPreview;
            StateField.SetValue(saver,originalSave); PreviewField.SetValue(saver,originalPreview);
            SlotField.SetValue(saver,originalSlot);
            RoomDataManager.Instance=originalManager;
            if(player!=null && SceneManager.GetActiveScene().handle==scene)
            {
                saver.Settings.LastUsedSaveSlot=originalSetting;
                player.Teleport(originalPosition); player.transform.rotation=originalRotation;
                if(originalYaw!=null)YawField?.SetValue(player,originalYaw);
            }
        }
        active=null;
        ElevatorRuntime.DetachResidentDecks();
        tools?.Dispose(); structure?.Dispose(); seamFinishes?.Dispose(); RestoreExtensionMasks();
        foreach(var mesh in flightMeshes)if(mesh!=null)Object.Destroy(mesh);
        flightMeshes.Clear();
        if(root!=null){root.SetActive(false);Object.Destroy(root);}
        foreach(var room in rooms.Values)if(room.Manager!=null)Object.Destroy(room.Manager.gameObject);
        foreach(var go in suspended)if(go!=null)go.SetActive(true);
    }
}
#endif
