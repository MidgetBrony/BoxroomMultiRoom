using UnityEngine;
using SteamShelf.Placeables;
using UnityEngine.Rendering;

namespace BoxroomMultiRoom;

// Owns visual-only MeshFilter replacements. Native wall GameObjects, renderers,
// materials and colliders are never destroyed or reconfigured.
internal static class ElevatorRecess
{
    internal const float HalfWidth = .682f, Bottom = .008f, Top = 2.264f;
    internal const float Back = -.255f, Front = .09f;
    private static readonly Dictionary<MeshFilter, WallMesh> walls = new();

    private sealed class WallMesh
    {
        internal Mesh Original, Replacement;
        internal readonly Dictionary<string, Matrix4x4> Cuts = new();
    }

    private struct Vertex
    {
        internal Vector3 P, W;
        internal Vertex(Vector3 p, Vector3 weights) { P = p; W = weights; }
        internal static Vertex Lerp(Vertex a, Vertex b, float t) =>
            new(Vector3.LerpUnclamped(a.P,b.P,t), Vector3.LerpUnclamped(a.W,b.W,t));
    }

    internal static bool TryAttach(string id, Transform opening, IEnumerable<GameObject> edges)
    {
        var candidates = edges.Where(e => e != null).Distinct().SelectMany(edge =>
            edge.GetComponentsInChildren<MeshFilter>().Where(f => f != null &&
                !f.transform.IsChildOf(opening) && f.GetComponentInParent<ElevatorLandingControl>() == null &&
                f.TryGetComponent<MeshRenderer>(out var r) && r.enabled &&
                (!f.TryGetComponent<PlacementTag>(out var tag) || !tag.IsPreview))).Distinct().ToArray();
        var pending = new List<(MeshFilter Filter, WallMesh State, Mesh Piece, Matrix4x4 Box)>();
        try
        {
            foreach (var filter in candidates)
            {
                bool known = walls.TryGetValue(filter, out var state);
                if (known && filter.sharedMesh != state.Replacement) { Discard(pending); return false; }
                var source = known ? state.Original : filter.sharedMesh;
                if (source == null) continue;
                Matrix4x4 box = opening.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                if (!Intersects(source.bounds, box)) continue;
                // Fail closed on unsupported meshes: keep the working surface mount.
                if (source.vertexCount > 12000 || filter.GetComponent<MeshRenderer>().isPartOfStaticBatch)
                {
                    Discard(pending); return false;
                }
                state ??= new WallMesh { Original = source };
                // First prove that this particular cut changes this mesh.
                var piece = Build(ElevatorWallReadback.Readable(source), state.Cuts.Values.Append(box).ToArray(), out bool removed);
                if (!removed) { UnityEngine.Object.Destroy(piece); continue; }
                pending.Add((filter, state, piece, box));
            }
            if (pending.Count == 0) return false;
        }
        catch (Exception)
        {
            Discard(pending);
            return false;
        }

        foreach (var entry in pending)
        {
            if (entry.State.Replacement != null) UnityEngine.Object.Destroy(entry.State.Replacement);
            entry.Filter.sharedMesh = entry.Piece;
            entry.State.Replacement = entry.Piece;
            entry.State.Cuts.Add(id, entry.Box);
            walls[entry.Filter] = entry.State;
        }
        return true;
    }

    internal static bool CutPortalWalls(Transform opening, IEnumerable<MeshFilter> filters, Action<Mesh> ownMesh)
    {
        var pending=new List<(MeshFilter Filter,Mesh Piece)>();
        try
        {
            foreach(var filter in filters.Distinct())
            {
                if(filter==null || filter.sharedMesh==null) continue;
                var source=filter.sharedMesh;
                Matrix4x4 box=opening.worldToLocalMatrix*filter.transform.localToWorldMatrix;
                if (!Intersects(source.bounds,box)) continue;
                if (source.vertexCount>12000) throw new InvalidOperationException("Portal wall mesh is too large.");
                var piece=Build(ElevatorWallReadback.Readable(source),new[]{box},out bool removed);
                if (removed) pending.Add((filter,piece));
                else UnityEngine.Object.Destroy(piece);
            }
        }
        catch
        {
            foreach(var entry in pending) UnityEngine.Object.Destroy(entry.Piece);
            return false;
        }
        foreach(var entry in pending)
        {
            ownMesh(entry.Piece);
            entry.Filter.sharedMesh=entry.Piece;
        }
        return pending.Count>0;
    }

    private static void Discard(IEnumerable<(MeshFilter Filter, WallMesh State, Mesh Piece, Matrix4x4 Box)> pending)
    {
        foreach (var item in pending)
            if (item.Piece != null) UnityEngine.Object.Destroy(item.Piece);
    }

    internal static void Detach(string id)
    {
        foreach (var pair in walls.ToArray())
        {
            var filter = pair.Key;
            var state = pair.Value;
            if (!state.Cuts.Remove(id)) continue;
            var prior = state.Replacement;
            if (filter != null && filter.sharedMesh == prior)
            {
                if (state.Cuts.Count > 0)
                {
                    state.Replacement = Build(ElevatorWallReadback.Readable(state.Original), state.Cuts.Values.ToArray(), out _);
                    filter.sharedMesh = state.Replacement;
                }
                else filter.sharedMesh = state.Original;
            }
            if (prior != null) UnityEngine.Object.Destroy(prior);
            if (state.Cuts.Count == 0 || filter == null) walls.Remove(filter);
        }
    }

    internal static void RestoreAll()
    {
        foreach (var pair in walls)
        {
            if (pair.Key != null && pair.Key.sharedMesh == pair.Value.Replacement)
                pair.Key.sharedMesh = pair.Value.Original;
            if (pair.Value.Replacement != null) UnityEngine.Object.Destroy(pair.Value.Replacement);
        }
        walls.Clear();
        ElevatorWallReadback.Clear();
    }

    private static bool Intersects(Bounds bounds, Matrix4x4 box)
    {
        var p = box.MultiplyPoint3x4(bounds.center);
        var e = bounds.extents;
        float x = Math.Abs(box.m00)*e.x + Math.Abs(box.m01)*e.y + Math.Abs(box.m02)*e.z;
        float y = Math.Abs(box.m10)*e.x + Math.Abs(box.m11)*e.y + Math.Abs(box.m12)*e.z;
        float z = Math.Abs(box.m20)*e.x + Math.Abs(box.m21)*e.y + Math.Abs(box.m22)*e.z;
        return p.x+x > -HalfWidth && p.x-x < HalfWidth &&
            p.y+y > Bottom && p.y-y < Top && p.z+z > Back && p.z-z < Front;
    }

    private static float Distance(Vector3 p, int i) => i switch
    {
        0 => p.x + HalfWidth, 1 => HalfWidth - p.x,
        2 => p.y - Bottom, 3 => Top - p.y,
        4 => p.z - Back, _ => Front - p.z
    };

    private static bool HasArea(IReadOnlyList<Vertex> poly)
    {
        if (poly.Count < 3) return false;
        for (int i = 1; i < poly.Count - 1; i++)
            if (Vector3.Cross(poly[i].P-poly[0].P, poly[i+1].P-poly[0].P).sqrMagnitude > 1e-14f) return true;
        return false;
    }

    private static Mesh Build(Mesh mesh, Matrix4x4[] cuts, out bool removed)
    {
        var pos = new List<Vector3>(mesh.vertices);
        var normals = new List<Vector3>(mesh.normals);
        var tangents = new List<Vector4>(mesh.tangents);
        var colors = new List<Color>(mesh.colors);
        var uv = new List<Vector4>[8];
        for (int i=0;i<uv.Length;i++) { uv[i]=new List<Vector4>(); mesh.GetUVs(i,uv[i]); }
        var submeshes = new List<int>[mesh.subMeshCount];
        removed = false;
        for (int sub=0; sub<submeshes.Length; sub++)
        {
            if (mesh.GetTopology(sub) != MeshTopology.Triangles) throw new InvalidDataException("Non-triangle wall mesh");
            var output = submeshes[sub] = new List<int>();
            var indices = mesh.GetIndices(sub);
            for (int i=0;i<indices.Length;i+=3)
            {
                int a=indices[i], b=indices[i+1], c=indices[i+2];
                IReadOnlyList<Vertex> original = new[] { new Vertex(pos[a], Vector3.right),
                    new Vertex(pos[b], Vector3.up), new Vertex(pos[c], Vector3.forward) };
                var current = new List<IReadOnlyList<Vertex>> { original };
                bool changed = false;
                foreach (var cut in cuts)
                {
                    var x = cut.MultiplyPoint3x4(pos[a]);
                    var y = cut.MultiplyPoint3x4(pos[b]);
                    var z = cut.MultiplyPoint3x4(pos[c]);
                    // Only edit the room-facing surface and its jambs. Keep
                    // genuine back faces outside the room untouched.
                    var cross = Vector3.Cross(y-x,z-x).normalized;
                    if (cross.z < -.88f && Mathf.Max(x.z, Mathf.Max(y.z,z.z)) < -.016f) continue;
                    Vector3 lower = Vector3.Min(x,Vector3.Min(y,z));
                    Vector3 upper = Vector3.Max(x,Vector3.Max(y,z));
                    if (lower.x >= HalfWidth || upper.x <= -HalfWidth || lower.y >= Top || upper.y <= Bottom ||
                        lower.z > Front || upper.z < Back) continue;
                    var next = new List<IReadOnlyList<Vertex>>();
                    foreach (var poly in current)
                        changed |= ApertureClip.Subtract(poly, 6,
                            (v, plane) => Distance(cut.MultiplyPoint3x4(v.P), plane), Vertex.Lerp, HasArea, next);
                    current = next;
                    if (current.Count == 0) break;
                }
                if (!changed) { output.Add(a); output.Add(b); output.Add(c); continue; }
                removed = true;
                foreach (var poly in current)
                {
                    int begin = pos.Count;
                    foreach (var v in poly)
                    {
                        var w=v.W;
                        pos.Add(v.P);
                        if (normals.Count > 0) normals.Add((normals[a]*w.x+normals[b]*w.y+normals[c]*w.z).normalized);
                        if (tangents.Count > 0) tangents.Add(tangents[a]*w.x+tangents[b]*w.y+tangents[c]*w.z);
                        if (colors.Count > 0) colors.Add(colors[a]*w.x+colors[b]*w.y+colors[c]*w.z);
                        foreach (var channel in uv) if(channel.Count>0)
                            channel.Add(channel[a]*w.x+channel[b]*w.y+channel[c]*w.z);
                    }
                    for (int j=1;j<poly.Count-1;j++)
                    {
                        if (Vector3.Cross(poly[j].P-poly[0].P,poly[j+1].P-poly[0].P).sqrMagnitude < 1e-14f) continue;
                        output.Add(begin); output.Add(begin+j); output.Add(begin+j+1);
                    }
                }
            }
        }
        var result = new Mesh { name=mesh.name+" (visual elevator aperture)",
            indexFormat=pos.Count>65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
        result.SetVertices(pos);
        if(normals.Count>0) result.SetNormals(normals);
        if(tangents.Count>0) result.SetTangents(tangents);
        if(colors.Count>0) result.SetColors(colors);
        for(int i=0;i<uv.Length;i++) if(uv[i].Count>0) result.SetUVs(i,uv[i]);
        result.subMeshCount = submeshes.Length;
        for (int i=0;i<submeshes.Length;i++) result.SetTriangles(submeshes[i],i,false);
        result.bounds=mesh.bounds;
        return result;
    }
}
