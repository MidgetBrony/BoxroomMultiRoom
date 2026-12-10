using System;
using System.Collections.Generic;

namespace BoxroomMultiRoom;

// Explicit ownership also covers held objects whose Unity parent is the player.
internal sealed class OwnedSaveSet<T> where T : class
{
    private readonly Dictionary<T,(int Slot,long Stamp)> owners=new(ReferenceEquality.Instance);

    internal void Own(T item,int slot,long stamp)
    {
        if(item==null || slot<0 || stamp<=0) throw new ArgumentException("Invalid save ownership.");
        if(owners.TryGetValue(item,out var prior) && prior!=(slot,stamp))
            throw new InvalidOperationException("Ownership must be transferred explicitly.");
        owners[item]=(slot,stamp);
    }

    internal bool Release(T item,int slot,long stamp)=>
        owners.TryGetValue(item,out var prior) && prior==(slot,stamp) && owners.Remove(item);

    internal IEnumerable<TResult> Gather<TResult>(IEnumerable<T> candidates,int slot,long stamp,Func<T,TResult> serialize)
    {
        if(slot<0 || stamp<=0) throw new ArgumentException("Invalid room identity.");
        var seen=new HashSet<T>(ReferenceEquality.Instance);
        foreach(var item in candidates)
            if(item!=null && seen.Add(item) && owners.TryGetValue(item,out var owner) && owner==(slot,stamp))
                yield return serialize(item);
    }

    private sealed class ReferenceEquality : IEqualityComparer<T>
    {
        internal static readonly ReferenceEquality Instance=new();
        public bool Equals(T a,T b)=>ReferenceEquals(a,b);
        public int GetHashCode(T value)=>System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
    }
}
