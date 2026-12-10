#if MULTIROOM_V2
using System.Reflection;
using SteamShelf.Placeables;
using SteamShelf.Rooms;
using UnityEngine;
using UnityEngine.Rendering;
using Object=UnityEngine.Object;

namespace BoxroomMultiRoom;

// Finish the exposed slab edges using the materials already applied by
// BOXROOM. No render camera, cloned room, collider or save mutation.
internal sealed class ResidentSeamFinishes : IDisposable
{
    private readonly Transform root;
    private GameObject lining;
    private readonly List<Mesh> meshes=new();
    private readonly List<Action> restoreWalls=new();
    private readonly List<(MeshRenderer Fitted,MeshRenderer Original)> fittedWallPaint=new();
    private readonly List<(MeshRenderer Panel,Renderer Source,int Slot)> bindings=new();
    private float nextPaintCheck;
    private static readonly FieldInfo PaintSections=typeof(PlaceablePainter)
        .GetField("allPaintSections",BindingFlags.Instance|BindingFlags.NonPublic);
    private static readonly RoomOffset Below=new(0,0,-1), Above=new(0,0,1);
    internal ResidentSeamFinishes(Transform root)=>this.root=root;
    private static bool HasSlab(RoomBlock tile)=>tile?.FloorObject!=null && tile.FloorObject.activeSelf;
    private static MeshRenderer Ceiling(RoomBlock tile)=>tile?.FloorObject==null ? null :
        tile.FloorObject.transform.Find("Ceiling")?.GetComponent<MeshRenderer>();

    private static (Renderer Renderer,int Slot) WallFinish(RoomBlock tile,int side)
    {
        var edges=tile?.EdgeObjects;
        if(edges==null || side>=edges.Length || edges[side]==null)return default;
        foreach(var painter in edges[side].GetComponentsInChildren<PlaceablePainter>(true))
        {
            if(painter.UsesOppositeRoomEdge ||
               PaintSections?.GetValue(painter) is not PlaceablePainter.PaintSection[] sections)continue;
            foreach(var section in sections)
                if(section?.Renderer!=null)
                    foreach(var slot in section.MaterialIndexes??Array.Empty<int>())
                        if(slot>=0 && slot<section.Renderer.sharedMaterials.Length)
                            return (section.Renderer,slot);
        }
        return default;
    }

    internal void Rebuild(IEnumerable<(RoomOffset At,RoomBlock Tile,RoomDataManager Grid,Vector2Int Local)> rooms,
        HashSet<RoomOffset> expanded)
    {
        Dispose();
        var owned=rooms.ToArray();
        var cells=owned.ToDictionary(x=>x.At,x=>x.Tile);
        FitSharedWalls(cells,owned);
        lining=new GameObject("Continuous floor edge finishes");
        lining.transform.SetParent(root,false);
        foreach(var (at,upper) in cells)
        {
            if(!HasSlab(upper) || expanded.Contains(at))continue;
            cells.TryGetValue(at+Below,out var lower);
            var slab=upper.FloorObject.GetComponent<MeshRenderer>();
            if(slab==null || !slab.enabled)continue;
            for(int side=0;side<4;side++)
            {
                var d=GridUtility.FacingToDirection((Facing)side);
                var step=new RoomOffset(d.x,d.y);
                cells.TryGetValue(at+step,out var upperNext);
                if(HasSlab(upperNext) && !expanded.Contains(at+step))continue;
                cells.TryGetValue(at+step+Below,out var lowerNext);
                // A roof bordering the outdoors is not an interior join.
                if(lower==null && lowerNext==null)continue;
                var ceilingHere=Ceiling(lower);
                var ceilingThere=Ceiling(lowerNext);
                // Where both sides already have the same ceiling plane, the
                // upper slab boundary is not exposed from below. The extra
                // edge and return sit just below the stock ceiling and can
                // produce extreme bloom once the upper wall base is fitted.
                // Leave the native roof continuous; line only exposed edges.
                if(IsVisibleCeiling(ceilingHere) && IsVisibleCeiling(ceilingThere) &&
                    ArchitectureRules.ContinuousCeiling(
                        NativeBuildingGeometry.SurfaceInterval(ceilingHere.transform).Low,
                        NativeBuildingGeometry.SurfaceInterval(ceilingThere.transform).Low))continue;
                var ceiling=ceilingHere??ceilingThere;
                if(ceiling==null)continue;
                var finish=WallFinish(lower,side);
                if(finish.Renderer==null)finish=WallFinish(lowerNext,(side+2)%4);
                if(finish.Renderer==null)finish=WallFinish(upper,side);
                if(finish.Renderer==null)finish=(ceiling,0);

                var slabRange=NativeBuildingGeometry.SurfaceInterval(upper.FloorObject.transform);
                var ceilingRange=NativeBuildingGeometry.SurfaceInterval(ceiling.transform);
                float top=slabRange.High;
                // Align to the underside that BOXROOM actually painted.
                float bottom=Mathf.Min(slabRange.Low,ceilingRange.Low)-.002f;
                if(!(top-bottom>=.008f && top-bottom<=.35f))continue;
                var normal=new Vector3(d.x,0,d.y);
                var tangent=new Vector3(-d.y,0,d.x)*.501f;
                var edge=upper.FloorObject.transform.position+normal*.503f;
                edge.y=bottom;
                var height=Vector3.up*(top-bottom);
                Panel(edge-tangent,edge-tangent+height,edge+tangent+height,edge+tangent,
                    top-bottom,finish);
                // Cover the exposed underside just behind the cut, without
                // hiding the actual floor finish when viewed from above.
                var back=-normal*.064f;
                Panel(edge-tangent,edge+tangent,edge+tangent+back,edge-tangent+back,
                    .064f,(ceiling,0));
            }
        }
    }

    private static bool IsVisibleCeiling(MeshRenderer renderer)=>
        renderer!=null && renderer.enabled && renderer.gameObject.activeInHierarchy && !renderer.forceRenderingOff;

    private static float FloorPlane(RoomBlock tile)
    {
        return NativeBuildingGeometry.SurfaceInterval(tile.FloorObject?.transform).Low;
    }

    private void FitSharedWalls(Dictionary<RoomOffset,RoomBlock> cells,
        IEnumerable<(RoomOffset At,RoomBlock Tile,RoomDataManager Grid,Vector2Int Local)> owned)
    {
        var limits=new Dictionary<GameObject,(float Bottom,float Top)>();
        RoomBlock Cell(RoomOffset p)=>cells.TryGetValue(p,out var v) ? v : null;
        void Register(GameObject wall,float bottom,float top)
        {
            if(wall==null)return;
            if(limits.TryGetValue(wall,out var prior))
                limits[wall]=(Mathf.Max(bottom,prior.Bottom),Mathf.Min(top,prior.Top));
            else limits.Add(wall,(bottom,top));
        }
        foreach(var (at,tile,grid,local) in owned)
        {
            var floor=FloorPlane(tile);
            // Only use an actual adjacent storey's floor datum, including
            // opening tiles, whose original native floors are still retained.
            float Bottom(RoomOffset neighbor)=>Cell(at+Below)!=null || Cell(neighbor+Below)!=null
                ? (float.IsNaN(floor) ? float.NegativeInfinity : floor-.008f) : float.NegativeInfinity;
            float Top(RoomOffset neighbor)
            {
                var above=Cell(at+Above)??Cell(neighbor+Above);
                if(above==null)return float.PositiveInfinity;
                var y=FloorPlane(above);
                return float.IsNaN(y) ? float.PositiveInfinity : y-.004f;
            }
            for(int side=0;side<4;side++)
            {
                var d=GridUtility.FacingToDirection((Facing)side);
                var neighbor=at+new RoomOffset(d.x,d.y);
                var bottom=Bottom(neighbor);
                var top=Top(neighbor);
                if(tile.EdgeTypes[side]==EdgeType.Wall || tile.EdgeTypes[side]==EdgeType.Door || tile.EdgeTypes[side]==EdgeType.Window)
                    Register(tile.EdgeObjects[side],bottom,top);
                // BOXROOM spawns the outside face on the empty neighbor,
                // not on the interior tile. Fit both sides of the same edge.
                if(grid.TryGetBlock(local+d,out var outside) && outside?.RoomID==0)
                {
                    int opposite=(int)GridUtility.Opposite((Facing)side);
                    if(outside.EdgeTypes[opposite]==EdgeType.ExteriorWall || outside.EdgeTypes[opposite]==EdgeType.Door)
                        Register(outside.EdgeObjects[opposite],bottom,top);
                }
                else if(!grid.InBounds(local+d))
                    Register(tile.MapEdgeExteriorWalls[side],bottom,top);
            }
            Register(tile.InteriorCornerObject,Bottom(at),Top(at));
            Register(tile.ExteriorCornerObject,Bottom(at),Top(at));
        }
        var fitted=new HashSet<MeshFilter>();
        var fittedBoxes=new HashSet<BoxCollider>();
        foreach(var (wall,limit) in limits)
        {
            if(float.IsNegativeInfinity(limit.Bottom) && float.IsPositiveInfinity(limit.Top))continue;
            foreach(var filter in wall.GetComponentsInChildren<MeshFilter>(true))
                if(fitted.Add(filter) &&
                   !filter.GetComponentInParent<Interactable_door>() &&
                   !filter.GetComponentInParent<Interactable_window>())
                    FitWallSurface(filter,limit.Bottom,limit.Top);
            foreach(var collider in wall.GetComponentsInChildren<BoxCollider>(true))
                if(fittedBoxes.Add(collider))FitWallCollider(collider,limit.Bottom,limit.Top);
        }
    }

    private void FitWallCollider(BoxCollider collider,float minY,float maxY)
    {
        var t=collider.transform;
        if(collider.isTrigger || Vector3.Dot(t.up,Vector3.up)<.9999f ||
           collider.GetComponentInParent<Interactable_door>() || collider.GetComponentInParent<Interactable_window>())return;
        var center=collider.center;
        var size=collider.size;
        var a=t.TransformPoint(center-Vector3.up*size.y*.5f).y;
        var b=t.TransformPoint(center+Vector3.up*size.y*.5f).y;
        var low=Mathf.Max(a,minY);
        var high=Mathf.Min(b,maxY);
        if(b-a<.4f || low>=high || low-a>.48f || b-high>.48f || (low-a<.001f && b-high<.001f))return;
        var w=t.TransformPoint(center);
        w.y=(low+high)*.5f;
        collider.center=t.InverseTransformPoint(w);
        collider.size=new Vector3(size.x,size.y*(high-low)/(b-a),size.z);
        restoreWalls.Add(()=>{if(collider!=null){collider.center=center;collider.size=size;}});
    }

    private void FitWallSurface(MeshFilter filter,float minY,float maxY)
    {
        var original=filter.sharedMesh;
        if(original==null || !filter.TryGetComponent<MeshRenderer>(out var renderer) || renderer.forceRenderingOff)return;
        var t=filter.transform;
        if(Vector3.Dot(t.up,Vector3.up)<.9999f)return;
        var bounds=original.bounds;
        float bottom=t.TransformPoint(bounds.center-Vector3.up*bounds.extents.y).y;
        float top=t.TransformPoint(bounds.center+Vector3.up*bounds.extents.y).y;
        // Thin native caps/coving on a fitted wall may stand entirely above
        // its intended slab. Remove only those close to this particular seam.
        if(top-bottom<.4f && (bottom>=maxY && top-maxY<=.48f ||
                              top<=minY && minY-bottom<=.48f))
        {
            renderer.forceRenderingOff=true;
            restoreWalls.Add(()=>{if(renderer!=null)renderer.forceRenderingOff=false;});
            return;
        }
        float low=Mathf.Max(minY,bottom), high=Mathf.Min(maxY,top);
        // Refuse to shorten a legitimate wall by more than the slab overlap.
        if(low-bottom>.48f || top-high>.48f || low>=high ||
           (low-bottom<.001f && top-high<.001f))return;

        if(original.isReadable)
        {
            var copy=Object.Instantiate(original);
            copy.name="Native wall, fitted to shared floor";
            meshes.Add(copy);
            var verts=copy.vertices;
            float localLow=t.InverseTransformPoint(new Vector3(t.position.x,low,t.position.z)).y;
            float localHigh=t.InverseTransformPoint(new Vector3(t.position.x,high,t.position.z)).y;
            for(int i=0;i<verts.Length;i++)verts[i].y=Mathf.Clamp(verts[i].y,localLow,localHigh);
            copy.vertices=verts;
            copy.RecalculateBounds();
            filter.sharedMesh=copy;
            foreach(var collider in t.GetComponents<MeshCollider>())
            {
                if(collider.isTrigger || collider.sharedMesh!=original)continue;
                collider.sharedMesh=copy;
                restoreWalls.Add(()=>{if(collider!=null && collider.sharedMesh==copy)collider.sharedMesh=original;});
            }
            restoreWalls.Add(()=>{if(filter!=null && filter.sharedMesh==copy)filter.sharedMesh=original;});
        }
        else
        {
            // Some stock meshes cannot be edited at runtime. Fit a single
            // render-only panel and leave the native transform/collider alone.
            var panel=new GameObject("Fitted native wall panel"){layer=t.gameObject.layer};
            panel.transform.SetParent(t.parent,false);
            var world=t.position;
            float factor=(high-low)/(top-bottom);
            panel.transform.SetPositionAndRotation(new Vector3(world.x,low+(world.y-bottom)*factor,world.z),t.rotation);
            var scale=t.localScale;
            panel.transform.localScale=new Vector3(scale.x,scale.y*factor,scale.z);
            panel.AddComponent<MeshFilter>().sharedMesh=original;
            var fitted=panel.AddComponent<MeshRenderer>();
            fitted.sharedMaterials=renderer.sharedMaterials;
            fitted.shadowCastingMode=renderer.shadowCastingMode;
            fitted.receiveShadows=renderer.receiveShadows;
            fitted.enabled=renderer.enabled;
            renderer.forceRenderingOff=true;
            fittedWallPaint.Add((fitted,renderer));
            restoreWalls.Add(()=>{
                if(renderer!=null)renderer.forceRenderingOff=false;
                if(panel!=null){panel.SetActive(false);Object.Destroy(panel);}
            });
        }
    }

    private void Panel(Vector3 a,Vector3 b,Vector3 c,Vector3 d,float depth,(Renderer Renderer,int Slot) finish)
    {
        if(finish.Renderer==null || finish.Renderer.sharedMaterials.Length<=finish.Slot)return;
        var piece=new GameObject("Finished slab edge");
        piece.transform.SetParent(lining.transform,false);
        var space=lining.transform;
        var mesh=new Mesh{name="Resident slab edge"};
        mesh.vertices=new[]{space.InverseTransformPoint(a),space.InverseTransformPoint(b),
            space.InverseTransformPoint(c),space.InverseTransformPoint(d)};
        mesh.uv=new[]{new Vector2(0,0),new Vector2(0,depth),new Vector2(1,depth),new Vector2(1,0)};
        mesh.triangles=new[]{0,1,2,0,2,3};
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        meshes.Add(mesh);
        piece.AddComponent<MeshFilter>().sharedMesh=mesh;
        var panel=piece.AddComponent<MeshRenderer>();
        panel.shadowCastingMode=ShadowCastingMode.Off;
        panel.sharedMaterial=finish.Renderer.sharedMaterials[finish.Slot];
        bindings.Add((panel,finish.Renderer,finish.Slot));
    }

    internal void RefreshPaint()
    {
        if(Time.unscaledTime<nextPaintCheck)return;
        nextPaintCheck=Time.unscaledTime+.4f;
        foreach(var (fitted,original) in fittedWallPaint)
        {
            if(fitted==null)continue;
            if(original==null){fitted.enabled=false;continue;}
            fitted.enabled=original.enabled && original.gameObject.activeInHierarchy;
            var materials=original.sharedMaterials;
            if(!fitted.sharedMaterials.SequenceEqual(materials))fitted.sharedMaterials=materials;
        }
        foreach(var (panel,source,slot) in bindings)
        {
            if(panel==null || source==null)continue;
            var current=source.sharedMaterials;
            if(slot<current.Length && panel.sharedMaterial!=current[slot])panel.sharedMaterial=current[slot];
        }
    }

    public void Dispose()
    {
        if(lining!=null){lining.SetActive(false);Object.Destroy(lining);lining=null;}
        foreach(var restore in restoreWalls)restore();
        restoreWalls.Clear();
        fittedWallPaint.Clear();
        foreach(var mesh in meshes)if(mesh!=null)Object.Destroy(mesh);
        meshes.Clear();
        bindings.Clear();
    }
}
#endif
