using System;
using System.Collections.Generic;
using System.Linq;
using SteamShelf.Placeables;
using SteamShelf.Save;
using UnityEngine;

namespace BoxroomMultiRoom;

// Native record shape and custom data, without global SaveManager or file IO.
// Candidates may include the mover's held tags, so use explicit ownership.
internal sealed class NativeOwnedPropCapture
{
    private readonly OwnedSaveSet<PlacementTag> owners=new();
    internal void Own(PlacementTag tag,int slot,long stamp)=>owners.Own(tag,slot,stamp);
    internal bool Release(PlacementTag tag,int slot,long stamp)=>owners.Release(tag,slot,stamp);

    internal List<PlaceableSaveState> Capture(IEnumerable<PlacementTag> candidates,int slot,long stamp,Transform roomRoot)
    {
        if (roomRoot==null) throw new ArgumentNullException(nameof(roomRoot));
        var rootScale=roomRoot.lossyScale;
        if (Mathf.Abs(rootScale.x-1f)>.001f || Mathf.Abs(rootScale.y-1f)>.001f || Mathf.Abs(rootScale.z-1f)>.001f)
            throw new InvalidOperationException("Room roots must not scale native tile coordinates.");
        return owners.Gather(candidates.Where(t=>t!=null && !t.IsPreview && t.PlaceableData!=null),slot,stamp,tag=>{
            var t=tag.transform;
            var placeable=tag.GetComponentInParent<IPlaceable>(true);
            var painter=tag.GetComponentInParent<PlaceablePainter>(true);
            return new PlaceableSaveState(tag.PlaceableData.ID,roomRoot.InverseTransformPoint(t.position),
                Quaternion.Inverse(roomRoot.rotation)*t.rotation,t.localScale,placeable?.SaveState?.CustomData??"",
                painter!=null && !painter.IsRoomSurface ? painter.CurrentMaterialID : null);
        }).ToList();
    }
}
