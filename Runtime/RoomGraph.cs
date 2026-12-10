using System;
using System.Collections.Generic;
using System.Linq;

namespace BoxroomMultiRoom;

internal readonly struct RoomOffset : IEquatable<RoomOffset>
{
    internal readonly int X,Z,Level;
    internal RoomOffset(int x,int z,int level=0) {X=x;Z=z;Level=level;}
    public bool Equals(RoomOffset b)=>X==b.X && Z==b.Z && Level==b.Level;
    public override bool Equals(object o)=>o is RoomOffset b && Equals(b);
    public override int GetHashCode()=>HashCode.Combine(X,Z,Level);
    public static RoomOffset operator +(RoomOffset a,RoomOffset b)=>new(a.X+b.X,a.Z+b.Z,a.Level+b.Level);
    public static RoomOffset operator -(RoomOffset a)=>new(-a.X,-a.Z,-a.Level);
}

// A null alignment means a logical link such as an elevator. Its room can
// still be resident; the logical link doesn't constrain physical footprints.
internal sealed class RoomGraphEdge
{
    internal int From,To;
    internal RoomOffset? Alignment;
    internal object Data;
}

internal sealed class RoomGraphPlan
{
    internal readonly Dictionary<int,RoomOffset> Rooms=new();
    internal readonly List<RoomGraphEdge> Physical=new();
    internal readonly List<RoomGraphEdge> Fallback=new();

    internal static RoomGraphPlan Make(int start,Func<int,IEnumerable<(int X,int Z)>> footprint,
        IEnumerable<RoomGraphEdge> links)
    {
        var result=new RoomGraphPlan();
        var edges=links.Where(e=>e.From>=0 && e.To>=0 && e.From!=e.To).ToArray();
        var adjacency=edges.SelectMany(e=>new[]{(Slot:e.From,Edge:e),(Slot:e.To,Edge:e)})
            .GroupBy(x=>x.Slot).ToDictionary(g=>g.Key,g=>g.Select(x=>x.Edge).ToArray());
        var occupied=new HashSet<RoomOffset>();
        var examined=new HashSet<RoomGraphEdge>();
        var shapes=new Dictionary<int,(int X,int Z)[]>();
        var deferred=new Queue<int>();
        var physical=new Queue<int>();
        int maxX=0;
        (int X,int Z)[] Shape(int slot)
        {
            if(!shapes.TryGetValue(slot,out var shape))
                shapes[slot]=shape=footprint(slot)?.Distinct().ToArray() ?? Array.Empty<(int,int)>();
            return shape;
        }
        bool Place(int slot,RoomOffset at)
        {
            var shape=Shape(slot);
            if(shape.Length==0)return false;
            var cells=shape.Select(p=>at+new RoomOffset(p.X,p.Z)).ToArray();
            if(cells.Any(occupied.Contains))return false;
            foreach(var cell in cells)occupied.Add(cell);
            maxX=Math.Max(maxX,cells.Max(c=>c.X));
            result.Rooms.Add(slot,at);
            physical.Enqueue(slot);
            return true;
        }
        if(!Place(start,default))return result;
        while(physical.Count>0 || deferred.Count>0)
        {
            if(physical.Count==0)
            {
                int slot=deferred.Dequeue();
                if(result.Rooms.ContainsKey(slot) || Shape(slot).Length==0)continue;
                Place(slot,new RoomOffset(maxX+16-Shape(slot).Min(p=>p.X),0));
                continue;
            }
            int from=physical.Dequeue();
            if(!adjacency.TryGetValue(from,out var candidates))continue;
            foreach(var edge in candidates)
            {
                if(!examined.Add(edge))continue;
                int to=from==edge.From ? edge.To : edge.From;
                if(edge.Alignment is not { } delta)
                {
                    deferred.Enqueue(to);
                    continue;
                }
                var at=result.Rooms[from]+(from==edge.From ? delta : -delta);
                bool matches=result.Rooms.TryGetValue(to,out var old) ? old.Equals(at) : Place(to,at);
                if(matches)result.Physical.Add(edge);
                else result.Fallback.Add(edge);
            }
        }
        return result;
    }
}
