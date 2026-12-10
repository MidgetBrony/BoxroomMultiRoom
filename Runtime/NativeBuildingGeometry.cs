#if MULTIROOM_V2
using UnityEngine;
using SteamShelf.Placeables;
using MelonLoader;
using Object=UnityEngine.Object;

namespace BoxroomMultiRoom;

internal static class NativeBuildingGeometry
{
    internal const float Pitch=2.656f, RampStart=-2.05f, RampEnd=1.08f, UpperLip=1.50f, LandingBoundary=1.62f;
    private static Material defaultStairFinish,defaultStairRail;
    internal const string OpeningPaint="GhostRoom_BalconyOpening";

    internal static (float Low,float High) SurfaceInterval(Transform surface)
    {
        var filter=surface!=null ? surface.GetComponent<MeshFilter>() : null;
        if(filter==null || filter.sharedMesh==null)return (float.NaN,float.NaN);
        var box=filter.sharedMesh.bounds;
        var matrix=surface.localToWorldMatrix;
        var y=matrix.MultiplyPoint3x4(box.center).y;
        var e=Mathf.Abs(matrix.m10)*box.extents.x+Mathf.Abs(matrix.m11)*box.extents.y+
            Mathf.Abs(matrix.m12)*box.extents.z;
        return (y-e,y+e);
    }

    internal static float MeasurePitch(GameObject prefab)
    {
        if(prefab==null)return Pitch;
        var floor=SurfaceInterval(prefab.transform);
        var ceiling=SurfaceInterval(prefab.transform.Find("Ceiling"));
        return ArchitectureRules.StoryPitch(floor.Low,ceiling.High,Pitch);
    }

    // Imported from the experimental opening rule: only aligned, edge-
    // connected painted tiles can extend the aperture. The base remains solid
    // or open according to the stair cut; extension tiles are sight-only.
    internal static HashSet<Vector2Int> ExtendOpening(HashSet<Vector2Int> baseTiles,Func<Vector2Int,bool> admits)
    {
        var steps=new[]{Vector2Int.left,Vector2Int.right,Vector2Int.up,Vector2Int.down};
        return ArchitectureRules.Extend(baseTiles,p=>steps.Select(d=>p+d),admits);
    }
    internal static GameObject TransferNativeShell(RoomDataManager grid,Transform parent,Vector3 localPosition)
    {
        var root=new GameObject("Native resident structure");
        root.transform.SetParent(parent,false);
        var children=grid.transform.Cast<Transform>().ToArray();
        foreach(var child in children) child.SetParent(root.transform,true);
        // Keep the native manager on its never-activated host. Geometry remains
        // as built by BOXROOM. Original gameplay components never receive Awake.
        foreach(var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
            if(behaviour!=null && behaviour is not PlaceablePainter && behaviour is not SkirtingAndCoving && behaviour is not Interactable_door && behaviour is not Interactable_window)
                Object.DestroyImmediate(behaviour);
        foreach(var rb in root.GetComponentsInChildren<Rigidbody>(true)) rb.isKinematic=true;
        // Detached shells are indoor resident views, not weather owners.
        // Weather Blocker is separate from Ceiling and has solid physics.
        // Leave the active scene's weather colliders alone.
        foreach(var collider in root.GetComponentsInChildren<Collider>(true))
        {
            if(collider.isTrigger) { collider.enabled=false; continue; }
            if(IsWeatherBlocker(collider.transform,root.transform))
                collider.enabled=false;
        }

        root.transform.localPosition=localPosition;
        return root;
    }

    internal static bool IsWeatherBlocker(Transform node,Transform shell)
    {
        for(;node!=null && node!=shell;node=node.parent)
            if(string.Equals(node.name,"Weather Blocker",StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static System.Collections.Generic.IEnumerable<Transform> WeatherNodes(GameObject tile)=>
        tile.GetComponentsInChildren<Transform>(true).Where(t=>t!=tile.transform &&
            string.Equals(t.name,"Weather Blocker",StringComparison.OrdinalIgnoreCase));

    internal static Transform MakeStairs(Transform parent,float low,float high,Material savedFinish,Material savedRail,Vector3 center,Vector3 uphill,bool solid=true,List<Mesh> ownedMeshes=null)
    {
        var stair=new GameObject(solid ? "MultiRoom physical stair" : "MultiRoom stair preview");
        stair.transform.SetParent(parent,false);
        stair.transform.SetLocalPositionAndRotation(center,Quaternion.LookRotation(uphill));
        var shader=Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        var stock=defaultStairFinish ??= new Material(shader){color=new Color(.47f,.31f,.19f),hideFlags=HideFlags.DontSave};
        var finish=savedFinish??stock;
        void Map(GameObject piece,Material paint,bool rail=false)
        {
            var renderer=piece.GetComponent<MeshRenderer>();
            renderer.sharedMaterial=paint;
            if(ownedMeshes==null)return;
            var filter=piece.GetComponent<MeshFilter>();
            var source=filter.sharedMesh;
            if(source==null || !source.isReadable)return;
            var mesh=Object.Instantiate(source);
            ownedMeshes.Add(mesh);
            var vertices=mesh.vertices;
            var normals=mesh.normals;
            if(normals.Length!=vertices.Length)return;
            var uv=mesh.uv;
            if(uv.Length!=vertices.Length)uv=new Vector2[vertices.Length];
            var toStair=stair.transform.worldToLocalMatrix*piece.transform.localToWorldMatrix;
            for(int i=0;i<uv.Length;i++)
            {
                var n=normals[i];
                if(!rail && Mathf.Abs(n.x)>.5f)continue;
                var p=toStair.MultiplyPoint3x4(vertices[i]);
                if(rail)
                {
                    var v=Vector3.Scale(vertices[i],piece.transform.localScale);
                    uv[i]=new Vector2(Mathf.Abs(n.x)>.5f ? v.y : v.x,
                        Mathf.Abs(n.z)>.5f ? v.y : v.z);
                }
                else uv[i]=new Vector2(p.x,p.z-p.y);
            }
            mesh.uv=uv;
            if(!rail)
            {
                var painted=new List<int>();var sides=new List<int>();
                var indices=source.triangles;
                for(int i=0;i+2<indices.Length;i+=3)
                {
                    var fill=Mathf.Abs(normals[indices[i]].x)>.5f ? sides : painted;
                    fill.Add(indices[i]);fill.Add(indices[i+1]);fill.Add(indices[i+2]);
                }
                mesh.subMeshCount=2;
                mesh.SetTriangles(painted,0);mesh.SetTriangles(sides,1);
                renderer.sharedMaterials=new[]{paint,stock};
            }
            filter.sharedMesh=mesh;
        }
        for(int i=0;i<13;i++)
        {
            float height=(high-low)*(i+1)/13f;
            var tread=GameObject.CreatePrimitive(PrimitiveType.Cube);
            tread.transform.SetParent(stair.transform,false);
            float run=(RampEnd-RampStart)/13f;
            tread.transform.localPosition=new Vector3(0,low+height*.5f,RampStart+(i+.5f)*run);
            tread.transform.localScale=new Vector3(1.16f,height,run+.001f);
            Map(tread,finish);
            tread.GetComponent<BoxCollider>().enabled=false;
        }
        // Same solid travel slope on both floors; visible treads don't depend
        // on the controller's runtime step offset.
        var surface=new GameObject("Stair traversal surface");
        surface.transform.SetParent(stair.transform,false);
        float rise=high-low, runLength=RampEnd-RampStart;
        var slope=Quaternion.Euler(-Mathf.Atan2(rise,runLength)*Mathf.Rad2Deg,0,0);
        surface.transform.localRotation=slope;
        surface.transform.localPosition=new Vector3(0,(low+high)*.5f,(RampStart+RampEnd)*.5f)-slope*Vector3.up*.024f;
        if(solid)surface.AddComponent<BoxCollider>().size=new Vector3(1.16f,.048f,Mathf.Sqrt(rise*rise+runLength*runLength));
        var lip=GameObject.CreatePrimitive(PrimitiveType.Cube);
        lip.name="Stair top landing";
        lip.transform.SetParent(stair.transform,false);
        lip.transform.localPosition=new Vector3(0,high-.025f,(RampEnd+UpperLip)*.5f);
        lip.transform.localScale=new Vector3(1.16f,.05f,UpperLip-RampEnd+.012f);
        Map(lip,finish);
        lip.GetComponent<BoxCollider>().enabled=solid;
        var rail=savedRail??(defaultStairRail ??= new Material(shader){color=new Color(.27f,.17f,.09f),hideFlags=HideFlags.DontSave});
        void Bar(string name,Vector3 from,Vector3 to,float thickness)
        {
            var piece=GameObject.CreatePrimitive(PrimitiveType.Cube);
            piece.name=name;
            piece.transform.SetParent(stair.transform,false);
            piece.transform.SetLocalPositionAndRotation((from+to)*.5f,Quaternion.FromToRotation(Vector3.forward,to-from));
            piece.transform.localScale=new Vector3(thickness,thickness,Vector3.Distance(from,to));
            Map(piece,rail,true);
            piece.GetComponent<BoxCollider>().enabled=false;
        }
        foreach(float side in new[]{-.61f,.61f})
        {
            for(int i=0;i<=4;i++)
            {
                float t=i/4f;
                var foot=new Vector3(side,Mathf.Lerp(low,high,t),Mathf.Lerp(RampStart,RampEnd,t));
                Bar("Shared stair rail post",foot,foot+Vector3.up*.82f,.065f);
            }
            Bar("Shared stair rail",new Vector3(side,low+.82f,RampStart),new Vector3(side,high+.82f,RampEnd),.075f);
        }
        return stair.transform;
    }

    internal static void CutSecondary(RoomDataManager grid,Vector2Int center,bool upperFloor,List<Action> undo)
    {
        for(int x=-1;x<=1;x++) for(int z=-1;z<=1;z++)
        {
            var floor=grid.Grid[center.x+x,center.y+z].FloorObject;
            var roof=floor.transform.Find("Ceiling");
            if(roof==null)throw new InvalidOperationException("The selected ceiling already has an opening.");
            if(!upperFloor)
            {
                bool visible=roof.gameObject.activeSelf;
                undo.Add(()=>roof.gameObject.SetActive(visible));
                roof.gameObject.SetActive(false);
                continue;
            }
            var moved=WeatherNodes(floor).Where(node=>!node.IsChildOf(roof)).Prepend(roof)
                .Select(node=>(node,parent:node.parent)).ToArray();
            bool active=floor.activeSelf;
            undo.Add(()=>{
                floor.SetActive(active);
                foreach(var (node,parent) in moved)node.SetParent(parent,true);
            });
            foreach(var (node,_) in moved)node.SetParent(floor.transform.parent,true);
            floor.SetActive(false);
        }
    }

}
#endif
