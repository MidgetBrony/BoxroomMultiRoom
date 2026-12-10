using System;
using System.Collections.Generic;
namespace BoxroomMultiRoom;

// The experimental visual rules are independent of Unity and save-slot IDs.
internal static class ArchitectureRules
{
    internal static float StoryPitch(float underside,float ceilingTop,float fallback)
    {
        float measured=ceilingTop-underside;
        return measured>=2f && measured<=4f ? measured : fallback;
    }

    // Two active native ceiling pieces at the same elevation form a
    // concealed slab edge. Missing/invalid geometry never qualifies.
    internal static bool ContinuousCeiling(float undersideA,float undersideB)
        => Math.Abs(undersideA-undersideB)<=.001f;

    internal static HashSet<T> Extend<T>(IEnumerable<T> opening,Func<T,IEnumerable<T>> next,Func<T,bool> matches)
    {
        var seen=new HashSet<T>(opening);
        var pending=new Queue<T>(seen);
        var result=new HashSet<T>();
        while(pending.Count>0)
            foreach(var cell in next(pending.Dequeue()))
            {
                if(!seen.Add(cell) || !matches(cell))continue;
                result.Add(cell);
                pending.Enqueue(cell);
            }
        return result;
    }
}
